using TFM.Imaging.Transform;

namespace TFM.Imaging;

/// <summary>What <see cref="ImageRenderer.Render"/> produces.</summary>
public sealed record RenderOptions
{
    /// <summary>
    /// The box and fit, in upright (displayed) pixels: the box applies to the image as the viewer
    /// sees it, after its EXIF orientation. <see langword="null"/> (the default) keeps the size.
    /// </summary>
    public ResizeOptions? Resize { get; init; }

    /// <summary>The output format: <see cref="ImageFormat.Jpeg"/> (the default), <see cref="ImageFormat.Png"/> or <see cref="ImageFormat.WebP"/> (lossy, keeping any alpha).</summary>
    public ImageFormat Format { get; init; } = ImageFormat.Jpeg;

    /// <summary>1 to 100, for lossy formats. Defaults to 85.</summary>
    public int Quality { get; init; } = 85;

    /// <summary>
    /// For <see cref="ImageFormat.WebP"/> only: <see cref="WebPEncodeOptions.HigherEffort"/>, a
    /// slower encode for a smaller file. Defaults to <see langword="false"/>. JPEG and PNG ignore it.
    /// </summary>
    public bool WebPHigherEffort { get; init; }

    /// <summary>What transparency becomes in a format without alpha. Defaults to white.</summary>
    public RgbColour Background { get; init; } = RgbColour.White;

    /// <summary>Limits for reading the source. Defaults to <see cref="ImageDecodeOptions.Default"/>.</summary>
    public ImageDecodeOptions Decode { get; init; } = ImageDecodeOptions.Default;

    /// <summary>
    /// Which kinds of the source's metadata to carry into the result. Defaults to
    /// <see cref="MetadataKinds.None"/>: nothing about where or with what the image was taken
    /// leaves with it. <see cref="MetadataKinds.IccProfile"/> alone keeps colours meaning what
    /// they meant, which matters for a source in a space wider than sRGB.
    /// </summary>
    /// <remarks>
    /// What is carried is made to fit the result: the orientation is set to upright, since the
    /// pixels have been turned; recorded pixel sizes become the result's; the embedded thumbnail,
    /// a picture of the source, is dropped; a colour profile is dropped when it is not of the
    /// result's colour model (a CMYK source becomes RGB, a grey result has no use for an RGB
    /// profile). WebP has no place for IPTC, which is left out there.
    /// </remarks>
    public MetadataKinds Metadata { get; init; } = MetadataKinds.None;
}

/// <summary>The encoded result of <see cref="ImageRenderer.Render"/>.</summary>
/// <param name="Bytes">The encoded file.</param>
/// <param name="Width">Its width, upright.</param>
/// <param name="Height">Its height, upright.</param>
/// <param name="Format">Its format.</param>
public sealed record RenderedImage(byte[] Bytes, int Width, int Height, ImageFormat Format)
{
    public override string ToString() => $"{Format} {Width} x {Height}, {Bytes.Length:N0} bytes";
}

/// <summary>
/// The whole upload-to-thumbnail path in one call: read the headers, decode (a JPEG at a reduced
/// size when the result is much smaller), resize, turn upright, flatten transparency when the
/// format has none, and encode. A composition of <see cref="ImageDecoder"/>,
/// <see cref="PixelImage"/> and <see cref="ImageEncoder"/>; anything it does can be done with them.
/// </summary>
public static class ImageRenderer
{
    /// <summary>Renders <paramref name="source"/>, any format this library reads, as <paramref name="options"/> says.</summary>
    /// <exception cref="ImagingException">The source is not a supported image, is over a limit, or the format cannot be written.</exception>
    public static RenderedImage Render(ReadOnlyMemory<byte> source, RenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Decode);
        if (options.Quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(options), options.Quality, "Quality is 1 to 100.");
        if (options.Format is not (ImageFormat.Jpeg or ImageFormat.Png or ImageFormat.WebP))
            throw ImagingException.Unsupported(options.Format, $"{options.Format} encoding is not available; JPEG, PNG and WebP are.");
        options.Resize?.Validate();

        var info = ImageDecoder.Identify(source);

        // The resize applies to the upright image; in stored pixels its box is turned with it.
        var resize = options.Resize;
        var stored = resize is not null && info.SwapsAxes ? resize with { Width = resize.Height, Height = resize.Width } : resize;

        // A JPEG can decode at 1/2, 1/4 or 1/8 for a fraction of the work, never below what the
        // resize needs.
        var decode = options.Decode;
        (int Width, int Height)? final = null;
        if (stored is not null)
        {
            var size = Resampler.ResampledSize(info.Width, info.Height, stored);
            decode = decode with { TargetSize = new ImageSize(size.Width, size.Height) };
            if (stored.Fit is FitMode.Max or FitMode.Exact)
                final = size;
        }

        using var decoded = ImageDecoder.DecodePixels(source, decode);

        // Max and Exact sizes come from the full-size header, so a reduced decode cannot shift
        // them by a pixel; Crop and Pad always give their box.
        PixelImage? resized = null;
        try
        {
            if (stored is not null)
            {
                resized = final is { } f
                    ? f.Width == decoded.Width && f.Height == decoded.Height
                        ? null
                        : decoded.Resize(new ResizeOptions { Width = f.Width, Height = f.Height, Fit = FitMode.Exact, Filter = stored.Filter })
                    : decoded.Resize(stored);
            }

            using var upright = (resized ?? decoded).Orient();
            var metadata = options.Metadata == MetadataKinds.None ? null : MetadataFor(source, options.Metadata, upright);
            var bytes = options.Format switch
            {
                ImageFormat.Jpeg => ImageEncoder.EncodeJpeg(upright, new JpegEncodeOptions { Quality = options.Quality, Background = options.Background, Metadata = metadata }),
                ImageFormat.WebP => ImageEncoder.EncodeWebP(upright, new WebPEncodeOptions { Quality = options.Quality, HigherEffort = options.WebPHigherEffort, Metadata = metadata }),
                _ => ImageEncoder.EncodePng(upright, new PngEncodeOptions { Metadata = metadata })
            };
            return new RenderedImage(bytes, upright.Width, upright.Height, options.Format);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>
    /// The source's metadata of the kinds asked for, changed to describe <paramref name="output"/>
    /// rather than the source: see <see cref="RenderOptions.Metadata"/>. <see langword="null"/>
    /// when nothing is left to carry.
    /// </summary>
    private static ImageMetadata? MetadataFor(ReadOnlyMemory<byte> source, MetadataKinds kinds, PixelImage output)
    {
        var read = ImageDecoder.ReadMetadata(source, new MetadataReadOptions { Kinds = kinds });
        if (read.IsEmpty)
            return null;

        var exif = read.Exif;
        if (exif is not null)
        {
            var builder = ExifBuilder.From(exif)
                .RemoveDirectory(ExifDirectory.Thumbnail)
                .Remove(0x0100, ExifDirectory.Primary)
                .Remove(0x0101, ExifDirectory.Primary);

            // An Orientation is written only where there was a block to say it in: a block that
            // holds the GPS directory alone is left as that.
            if ((kinds & MetadataKinds.Exif) != 0)
                builder.SetOrientation(ImageOrientation.TopLeft);
            if (exif.Find(0xA002, ExifDirectory.Exif) is not null)
                builder.SetLong(0xA002, ExifDirectory.Exif, (uint)output.Width);
            if (exif.Find(0xA003, ExifDirectory.Exif) is not null)
                builder.SetLong(0xA003, ExifDirectory.Exif, (uint)output.Height);
            exif = builder.Build();
        }

        var xmp = read.Xmp;
        if (xmp is { IsReadable: true } && xmp.Properties.Any(IsAboutThePixels))
        {
            var builder = XmpBuilder.From(xmp);
            string width = output.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string height = output.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var property in xmp.Properties.Where(IsAboutThePixels))
            {
                switch (property.Name)
                {
                    case "Orientation": builder.Set(property.Namespace, property.Name, "1"); break;
                    case "ImageWidth" or "PixelXDimension": builder.Set(property.Namespace, property.Name, width); break;
                    case "ImageLength" or "PixelYDimension": builder.Set(property.Namespace, property.Name, height); break;
                    default: builder.Remove(property.Namespace, property.Name); break;
                }
            }

            xmp = builder.Build();
        }

        var profile = read.IccProfile;
        var model = output.Layout == PixelLayout.Grey8 ? IccColourSpace.Grey : IccColourSpace.Rgb;
        if (profile is not null && profile.ColourSpace != model)
            profile = null;

        var metadata = new ImageMetadata { Exif = exif, Xmp = xmp, IccProfile = profile, Iptc = read.Iptc };
        return metadata.IsEmpty ? null : metadata;

        // The properties XMP mirrors from TIFF and EXIF that describe the stored pixels, and the
        // thumbnails XMP can hold: all of them describe the source.
        static bool IsAboutThePixels(XmpProperty property) => property.Namespace switch
        {
            XmpNamespaces.Tiff => property.Name is "Orientation" or "ImageWidth" or "ImageLength",
            XmpNamespaces.Exif => property.Name is "PixelXDimension" or "PixelYDimension",
            XmpNamespaces.Xmp => property.Name is "Thumbnails",
            _ => false
        };
    }
}
