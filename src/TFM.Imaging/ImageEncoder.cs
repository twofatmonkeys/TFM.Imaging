using TFM.Imaging.Internal;
using TFM.Imaging.Jpeg;
using TFM.Imaging.Png;
using TFM.Imaging.WebP;

namespace TFM.Imaging;

/// <summary>How JPEG stores colour.</summary>
public enum JpegSubsampling
{
    /// <summary>Colour at half resolution both ways: the usual choice for photographs, and the smallest.</summary>
    Chroma420,

    /// <summary>Colour at full resolution: larger, sharper colour edges (text, line art in colour).</summary>
    Chroma444
}

/// <summary>Choices for <see cref="ImageEncoder.EncodeJpeg(PixelImage, JpegEncodeOptions?)"/>.</summary>
public sealed record JpegEncodeOptions
{
    /// <summary>
    /// 1 to 100 on the IJG scale that libjpeg, Pillow and SkiaSharp use, so a number means the same
    /// file size and quality as there. Defaults to 85.
    /// </summary>
    public int Quality { get; init; } = 85;

    /// <summary>Defaults to <see cref="JpegSubsampling.Chroma420"/>. Ignored for grey images.</summary>
    public JpegSubsampling Subsampling { get; init; } = JpegSubsampling.Chroma420;

    /// <summary>JPEG has no alpha: an <see cref="PixelLayout.Rgba8"/> image is flattened onto this first. Defaults to white.</summary>
    public RgbColour Background { get; init; } = RgbColour.White;

    /// <summary>
    /// Metadata to write into the file: EXIF, XMP (split into Extended XMP when it is too large for one segment), the ICC profile and IPTC. <see langword="null"/> (the default) writes none,
    /// and the file is byte for byte what it is without this option. The metadata is written as
    /// given: it is for the caller to see that it suits the pixels (an orientation the pixels
    /// still need, a colour profile of the image's colour model). <see cref="ImageRenderer"/>
    /// does that when it carries metadata across.
    /// </summary>
    public ImageMetadata? Metadata { get; init; }

    internal void Validate()
    {
        if (Quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(Quality), Quality, "JPEG quality is 1 to 100.");
        if (!Enum.IsDefined(Subsampling))
            throw new ArgumentOutOfRangeException(nameof(Subsampling), Subsampling, "Not a JPEG subsampling.");
    }
}

/// <summary>
/// How hard PNG compression works. The image is lossless at every level. The levels trade time for
/// size on typical images, but file sizes are not guaranteed to be ordered: on some images Fastest
/// is smaller than Balanced, or Smallest larger. Fastest differs by the package's target framework:
/// in the net9.0 and later builds (apps on .NET 9 and later) it is zlib level 2; in the net8.0 build
/// (apps on .NET 8) it is the BCL's Fastest level.
/// </summary>
public enum PngCompression
{
    /// <summary>Least time; usually the largest file.</summary>
    Fastest,

    /// <summary>The default: close to the smallest, at a fraction of its time.</summary>
    Balanced,

    /// <summary>Most time; usually the smallest file.</summary>
    Smallest
}

/// <summary>Choices for <see cref="ImageEncoder.EncodePng(PixelImage, PngEncodeOptions?)"/>.</summary>
public sealed record PngEncodeOptions
{
    /// <summary>Defaults to <see cref="PngCompression.Balanced"/>.</summary>
    public PngCompression Compression { get; init; } = PngCompression.Balanced;

    /// <summary>
    /// Metadata to write into the file: the ICC profile (iCCP), EXIF (eXIf), XMP (iTXt) and IPTC (the "Raw profile type iptc" text chunk). <see langword="null"/> (the default) writes none,
    /// and the file is byte for byte what it is without this option. The metadata is written as
    /// given: it is for the caller to see that it suits the pixels (an orientation the pixels
    /// still need, a colour profile of the image's colour model). <see cref="ImageRenderer"/>
    /// does that when it carries metadata across.
    /// </summary>
    public ImageMetadata? Metadata { get; init; }

    internal void Validate()
    {
        if (!Enum.IsDefined(Compression))
            throw new ArgumentOutOfRangeException(nameof(Compression), Compression, "Not a PNG compression level.");
    }
}

/// <summary>Choices for <see cref="ImageEncoder.EncodeWebP(PixelImage, WebPEncodeOptions?)"/>.</summary>
public sealed record WebPEncodeOptions
{
    /// <summary>
    /// 1 to 100, as libwebp, Pillow and SkiaSharp take it. Lossless, it trades time for size:
    /// higher searches harder for a smaller file, and every value keeps the pixels exactly; it
    /// matters most with <see cref="HigherEffort"/>, since the default effort searches little at
    /// any quality. Defaults to 80.
    /// </summary>
    public int Quality { get; init; } = 80;

    /// <summary>
    /// Whether to encode losslessly (VP8L): the pixels, alpha included, come back exactly.
    /// Defaults to <see langword="false"/>: lossy (VP8), with any alpha kept losslessly; the
    /// colour of fully transparent pixels is not kept, as with libwebp unless it is told
    /// <c>exact</c>.
    /// </summary>
    public bool Lossless { get; init; }

    /// <summary>
    /// Whether to spend more time for a smaller file. Defaults to <see langword="false"/>: the
    /// effort SkiaSharp encodes at, libwebp's method 3 for lossy and its method 0 (low
    /// effort) for lossless. <see langword="true"/> is libwebp's own default, method 4, for both.
    /// Lossless, that takes several times as long for a file that is smaller by a sixth on a
    /// photograph and by much more on flat artwork; every pixel is kept exactly either way.
    /// Lossy, the two differ only in how texture is weighed when prediction modes are chosen: the
    /// time is the same and the size within a percent or two; an alpha plane may be coded twice,
    /// filtered and not, to keep the smaller.
    /// </summary>
    public bool HigherEffort { get; init; }

    /// <summary>
    /// Metadata to write into the file: the ICC profile, EXIF and XMP, in the extended file format. WebP has no place for IPTC, which is left out. <see langword="null"/> (the default) writes none,
    /// and the file is byte for byte what it is without this option. The metadata is written as
    /// given: it is for the caller to see that it suits the pixels (an orientation the pixels
    /// still need, a colour profile of the image's colour model). <see cref="ImageRenderer"/>
    /// does that when it carries metadata across.
    /// </summary>
    public ImageMetadata? Metadata { get; init; }

    internal void Validate()
    {
        if (Quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(Quality), Quality, "WebP quality is 1 to 100.");
    }
}

/// <summary>
/// Encodes working pixels to a file format. Pure managed code, safe to call concurrently. No
/// metadata is written unless the options are given some: by default there is no EXIF, GPS, XMP
/// or colour profile, so nothing about where or with what an image was taken leaks into the output.
/// </summary>
public static class ImageEncoder
{
    /// <summary>
    /// Baseline JPEG, the way libjpeg-turbo writes it with the same quality and subsampling:
    /// JFIF, the standard tables, byte for byte the same file as Pillow's.
    /// </summary>
    /// <exception cref="ImagingException"><see cref="ImagingErrorKind.LimitExceeded"/> for a side over 65,535 pixels.</exception>
    public static byte[] EncodeJpeg(PixelImage image, JpegEncodeOptions? options = null)
    {
        using var stream = NewStream(image);
        EncodeJpeg(image, stream, options);
        return stream.ToArray();
    }

    /// <inheritdoc cref="EncodeJpeg(PixelImage, JpegEncodeOptions?)"/>
    public static void EncodeJpeg(PixelImage image, Stream destination, JpegEncodeOptions? options = null)
    {
        Check(image, destination);
        options ??= new JpegEncodeOptions();
        options.Validate();
        JpegEncoder.Encode(image, options, destination);
    }

    /// <summary>PNG at 8 bits: grey, RGB or RGBA as the image holds it. Lossless.</summary>
    public static byte[] EncodePng(PixelImage image, PngEncodeOptions? options = null)
    {
        using var stream = NewStream(image);
        EncodePng(image, stream, options);
        return stream.ToArray();
    }

    /// <inheritdoc cref="EncodePng(PixelImage, PngEncodeOptions?)"/>
    public static void EncodePng(PixelImage image, Stream destination, PngEncodeOptions? options = null)
    {
        Check(image, destination);
        options ??= new PngEncodeOptions();
        options.Validate();
        PngEncoder.Encode(image, options, destination);
    }

    /// <summary>
    /// WebP following libwebp 1.6.0 at the effort SkiaSharp uses (its method 3 for lossy, method 0
    /// for lossless), or at libwebp's own default (method 4) with
    /// <see cref="WebPEncodeOptions.HigherEffort"/>. Lossy (the default) writes one VP8
    /// chunk at <see cref="WebPEncodeOptions.Quality"/>, with alpha in a losslessly compressed ALPH
    /// chunk under VP8X when the image has any; the frame is then made as libwebp makes it by
    /// default, chroma averaged weighted by alpha and fully transparent areas flattened, so
    /// the colour under alpha 0 does not survive. <see cref="WebPEncodeOptions.Lossless"/> writes a
    /// single VP8L chunk: grey, RGB or RGBA kept exactly, the colour of fully transparent pixels included.
    /// </summary>
    /// <exception cref="ImagingException">
    /// <see cref="ImagingErrorKind.LimitExceeded"/> for a side over 16,383 pixels.
    /// </exception>
    public static byte[] EncodeWebP(PixelImage image, WebPEncodeOptions? options = null)
    {
        using var stream = NewStream(image);
        EncodeWebP(image, stream, options);
        return stream.ToArray();
    }

    /// <inheritdoc cref="EncodeWebP(PixelImage, WebPEncodeOptions?)"/>
    public static void EncodeWebP(PixelImage image, Stream destination, WebPEncodeOptions? options = null)
    {
        Check(image, destination);
        options ??= new WebPEncodeOptions();
        options.Validate();
        WebPEncoder.Encode(image, options, destination);
    }

    /// <summary>
    /// Encodes in a format chosen at run time, with defaults apart from <paramref name="quality"/>
    /// (1 to 100), which lossy formats use and PNG ignores. WebP is lossy WebP.
    /// </summary>
    /// <exception cref="ImagingException"><see cref="ImagingErrorKind.Unsupported"/> for a format this library does not encode.</exception>
    public static byte[] Encode(PixelImage image, ImageFormat format, int quality) => format switch
    {
        ImageFormat.Jpeg => EncodeJpeg(image, new JpegEncodeOptions { Quality = quality }),
        ImageFormat.Png => EncodePng(image),
        ImageFormat.WebP => EncodeWebP(image, new WebPEncodeOptions { Quality = quality }),
        _ => throw ImagingException.Unsupported(format, $"{format} encoding is not available; JPEG, PNG and WebP are.")
    };

    private static void Check(PixelImage image, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(destination);
        _ = image.Pixels;
    }

    /// <summary>
    /// The stream behind the <c>byte[]</c> overloads: pooled, so the returned array is the only
    /// one allocated, and sized for a quarter of a byte per pixel to start with.
    /// </summary>
    private static PooledStream NewStream(PixelImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new PooledStream((int)Math.Min((long)image.Width * image.Height / 4, 1 << 24));
    }
}
