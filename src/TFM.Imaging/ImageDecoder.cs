using System.Diagnostics.CodeAnalysis;
using TFM.Imaging.Bmp;
using TFM.Imaging.Gif;
using TFM.Imaging.Heif;
using TFM.Imaging.Ico;
using TFM.Imaging.Jpeg;
using TFM.Imaging.Pixels;
using TFM.Imaging.Png;
using TFM.Imaging.WebP;
using TFM.Imaging.Tiff;

namespace TFM.Imaging;

/// <summary>The image formats this library recognises.</summary>
public enum ImageFormat
{
    /// <summary>Not a recognised format.</summary>
    Unknown,
    Jpeg,
    Png,
    Gif,
    Tiff,
    WebP,
    Bmp,
    Ico,

    /// <summary>
    /// HEIC and other HEVC-coded HEIF files. Recognised, identified and read for metadata; the
    /// pictures themselves are not decoded.
    /// </summary>
    Heif,

    /// <summary>AVIF. Recognised, identified and read for metadata; the pictures themselves are not decoded.</summary>
    Avif
}

/// <summary>
/// How the stored pixels must be turned to show the image upright: the EXIF and TIFF Orientation
/// tag, numbered as in the specification. Each name says where the stored first row and first
/// column belong when the image is shown: <see cref="RightTop"/> means the first row goes down the
/// right side and the first column along the top, which is a turn of 90 degrees clockwise.
/// </summary>
public enum ImageOrientation
{
    /// <summary>Stored upright: nothing to do.</summary>
    TopLeft = 1,

    /// <summary>Mirrored left to right.</summary>
    TopRight = 2,

    /// <summary>Turned 180 degrees.</summary>
    BottomRight = 3,

    /// <summary>Mirrored top to bottom.</summary>
    BottomLeft = 4,

    /// <summary>Mirrored across the top-left to bottom-right diagonal (transposed).</summary>
    LeftTop = 5,

    /// <summary>Turned 90 degrees clockwise to show. Phones store most portrait photos this way.</summary>
    RightTop = 6,

    /// <summary>Mirrored across the top-right to bottom-left diagonal (transversed).</summary>
    RightBottom = 7,

    /// <summary>Turned 90 degrees anticlockwise to show.</summary>
    LeftBottom = 8
}

/// <summary>What an image's headers say, read without decoding its pixels.</summary>
/// <param name="Format">The file format.</param>
/// <param name="Width">The stored width in pixels.</param>
/// <param name="Height">The stored height in pixels.</param>
/// <param name="Orientation">How the stored pixels must be turned to show upright; <see cref="ImageOrientation.TopLeft"/> when the file records none. From EXIF, or for HEIC and AVIF from the container.</param>
public sealed record ImageInfo(ImageFormat Format, int Width, int Height, ImageOrientation Orientation)
{
    /// <summary>Whether showing the image upright swaps its width and height (orientations 5 to 8).</summary>
    public bool SwapsAxes => Orientation >= ImageOrientation.LeftTop;

    /// <summary>The width once shown upright.</summary>
    public int DisplayWidth => SwapsAxes ? Height : Width;

    /// <summary>The height once shown upright.</summary>
    public int DisplayHeight => SwapsAxes ? Width : Height;

    /// <summary>Width times height.</summary>
    public long PixelCount => (long)Width * Height;

    public override string ToString() =>
        $"{Format} {Width} x {Height}" + (Orientation == ImageOrientation.TopLeft ? "" : $", {Orientation}");
}

/// <summary>
/// Decodes images. Pure managed code with no native dependencies, safe to call concurrently, and
/// suitable for untrusted input: every failure is an <see cref="ImagingException"/>.
/// </summary>
public static class ImageDecoder
{
    /// <summary>Identifies the format from the first bytes of the data.</summary>
    public static ImageFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ImageFormat.Jpeg;
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
            return ImageFormat.Png;
        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
            return ImageFormat.Gif;
        if (data.Length >= 4 && IsTiffSignature(data))
            return ImageFormat.Tiff;
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            return ImageFormat.WebP;
        if (BmpHeader.IsSignature(data))
            return ImageFormat.Bmp;
        if (IcoDecoder.IsSignature(data))
            return ImageFormat.Ico;
        return HeifReader.DetectFormat(data);
    }

    /// <summary>
    /// Reads the format, size and orientation from the headers, without decoding pixels. Cheap
    /// enough to call before deciding whether to decode at all, and the size it reports is the one
    /// <see cref="Decode"/> would check against <see cref="ImageDecodeOptions.MaxPixels"/>.
    /// </summary>
    /// <remarks>
    /// No limit is applied here, so a caller can report the size of an image it then refuses.
    /// Headers <see cref="Decode"/> would reject (corrupt, or a feature it does not decode) throw
    /// here too; damage past the headers is only found by decoding.
    /// </remarks>
    /// <exception cref="ImagingException">The headers are not a supported image.</exception>
    public static ImageInfo Identify(ReadOnlyMemory<byte> data)
    {
        var format = DetectFormat(data.Span);

        // A HEIF file's orientation is its own turn and mirror properties, not its EXIF's.
        if (format is ImageFormat.Heif or ImageFormat.Avif)
        {
            var heif = HeifReader.Read(data, format);
            return new ImageInfo(format, heif.Width, heif.Height, heif.Orientation);
        }

        var (width, height, exif) = format switch
        {
            ImageFormat.Jpeg => JpegReader.Identify(data),
            ImageFormat.Png => PngDecoder.Identify(data),
            ImageFormat.Gif => GifDecoder.Identify(data.Span),
            ImageFormat.Tiff => TiffDecoder.Identify(data),
            ImageFormat.WebP => WebPDecoder.Identify(data),
            ImageFormat.Bmp => BmpDecoder.Identify(data.Span),
            ImageFormat.Ico => IcoDecoder.Identify(data),
            _ => throw ImagingException.Unsupported(ImageFormat.Unknown, "The data is not a recognised image format.")
        };

        // Decode rejects an empty image from its header; so does this, whatever the format allows.
        if (width < 1 || height < 1)
            throw ImagingException.Corrupt(format, $"The image size {width} x {height} is not valid.");

        return new ImageInfo(format, width, height, exif?.Orientation ?? ImageOrientation.TopLeft);
    }

    /// <summary>As <see cref="Identify"/>, returning <see langword="false"/> instead of throwing.</summary>
    public static bool TryIdentify(ReadOnlyMemory<byte> data, [NotNullWhen(true)] out ImageInfo? info)
    {
        try
        {
            info = Identify(data);
            return true;
        }
        catch (ImagingException)
        {
            info = null;
            return false;
        }
    }

    /// <summary>
    /// Reads the metadata an image file carries, without decoding its pixels. Formats that carry
    /// none give <see cref="ImageMetadata.Empty"/>.
    /// </summary>
    /// <remarks>
    /// Metadata is secondary to the image, so a block too damaged to read is left out rather than
    /// failing the call. Only a container that cannot be walked to find the blocks throws. The
    /// result holds its own copy of everything; <paramref name="data"/> is not kept.
    /// </remarks>
    /// <param name="data">The whole image file.</param>
    /// <param name="options">Which kinds to read, and limits; <see cref="MetadataReadOptions.Default"/> if omitted.</param>
    /// <exception cref="ImagingException">The data is not a recognised image, or its container is damaged.</exception>
    public static ImageMetadata ReadMetadata(ReadOnlyMemory<byte> data, MetadataReadOptions? options = null)
    {
        options ??= MetadataReadOptions.Default;
        options.Validate();

        var format = DetectFormat(data.Span);
        var blocks = format switch
        {
            ImageFormat.Jpeg => JpegMetadata.Locate(data, options),
            ImageFormat.Png => PngMetadata.Locate(data, options),
            ImageFormat.WebP => WebPMetadata.Locate(data, options),
            ImageFormat.Tiff => TiffMetadata.Locate(data, options),
            ImageFormat.Gif => GifMetadata.Locate(data, options),
            ImageFormat.Heif or ImageFormat.Avif => HeifReader.Locate(data, format, options),
            ImageFormat.Bmp or ImageFormat.Ico => default,
            _ => throw ImagingException.Unsupported(ImageFormat.Unknown, "The data is not a recognised image format.")
        };

        return ImageMetadata.From(blocks, options);
    }

    /// <summary>As <see cref="ReadMetadata"/>, returning <see langword="false"/> instead of throwing.</summary>
    public static bool TryReadMetadata(ReadOnlyMemory<byte> data, [NotNullWhen(true)] out ImageMetadata? metadata, MetadataReadOptions? options = null)
    {
        try
        {
            metadata = ReadMetadata(data, options);
            return true;
        }
        catch (ImagingException)
        {
            metadata = null;
            return false;
        }
    }

    /// <summary>
    /// Decodes an image to working pixels whatever its format, JPEG included: 8 bits per sample,
    /// <see cref="PixelLayout.Grey8"/> for an opaque grey image, <see cref="PixelLayout.Rgb8"/> for
    /// any other opaque image, and <see cref="PixelLayout.Rgba8"/> when it has an alpha plane or a
    /// colour key. Nothing is handed back encoded. The result keeps the image's EXIF orientation
    /// in <see cref="PixelImage.Orientation"/>; call <see cref="PixelImage.Orient()"/> to apply it.
    /// </summary>
    /// <param name="data">The whole image file.</param>
    /// <param name="options">
    /// Limits; <see cref="ImageDecodeOptions.Default"/> if omitted. <see cref="ImageDecodeOptions.AllowEncoded"/>
    /// is ignored. <see cref="ImageDecodeOptions.MaxDecodedBytes"/> also bounds the working pixels.
    /// </param>
    /// <exception cref="ImagingException">The data is not a supported image, or is over a limit.</exception>
    public static PixelImage DecodePixels(ReadOnlyMemory<byte> data, ImageDecodeOptions? options = null)
    {
        options ??= ImageDecodeOptions.Default;
        var samplesOnly = options.AllowEncoded ? options with { AllowEncoded = false } : options;
        using var decoded = Decode(data, samplesOnly);
        return PixelConverter.ToPixels(decoded, samplesOnly.MaxDecodedBytes);
    }

    /// <summary>
    /// Decodes an image of any supported format. The format is detected from the data.
    /// </summary>
    /// <param name="data">
    /// The whole image file. Where <see cref="ImageDecodeOptions.AllowEncoded"/> lets the result
    /// keep the original encoding, <see cref="EncodedImage.Data"/> may be a slice of this memory,
    /// so it must stay unchanged while the result is in use.
    /// </param>
    /// <param name="options">Limits and choices; <see cref="ImageDecodeOptions.Default"/> if omitted.</param>
    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions? options = null)
    {
        options ??= ImageDecodeOptions.Default;
        options.Validate();

        var format = DetectFormat(data.Span);
        return format switch
        {
            ImageFormat.Jpeg => JpegReader.Read(data, options),
            ImageFormat.Png => PngDecoder.Decode(data, options),
            ImageFormat.Gif => GifDecoder.Decode(data, options),
            ImageFormat.WebP => WebPDecoder.Decode(data, options),
            ImageFormat.Tiff => TiffDecoder.Decode(data, options),
            ImageFormat.Bmp => BmpDecoder.Decode(data, options),
            ImageFormat.Ico => IcoDecoder.Decode(data, options),
            ImageFormat.Unknown => throw ImagingException.Unsupported(ImageFormat.Unknown, "The data is not a recognised image format."),
            _ => throw ImagingException.Unsupported(format, $"{format} decoding is not available in this version.")
        };
    }

    /// <summary>The eight bytes every PNG starts with.</summary>
    internal static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool IsTiffSignature(ReadOnlySpan<byte> data) =>
        (data[0] == (byte)'I' && data[1] == (byte)'I' && (data[2] == 42 || data[2] == 43) && data[3] == 0) ||
        (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0 && (data[3] == 42 || data[3] == 43));
}
