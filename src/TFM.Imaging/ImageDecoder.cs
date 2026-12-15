using TFM.Imaging.Bmp;
using TFM.Imaging.Jpeg;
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
    Bmp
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
        return ImageFormat.Unknown;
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
            ImageFormat.Gif => Gif.GifDecoder.Decode(data, options),
            ImageFormat.WebP => WebPDecoder.Decode(data, options),
            ImageFormat.Tiff => TiffDecoder.Decode(data, options),
            ImageFormat.Bmp => BmpDecoder.Decode(data, options),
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
