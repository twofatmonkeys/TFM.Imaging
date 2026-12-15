using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>
/// The SkiaSharp 3.119.2 calls server-side image pipelines make today: the "before" that the
/// resize, encode and thumbnail rows are measured against.
/// </summary>
internal static class SkiaBaseline
{
    /// <summary>Linear filtering with linear mipmaps, the sampling those pipelines resize with.</summary>
    public static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    public static SKBitmap Decode(byte[] data) =>
        SKBitmap.Decode(data) ?? throw new InvalidOperationException("SkiaSharp could not decode the image.");

    /// <summary>
    /// The size that fits inside a square box, keeping the aspect ratio, never enlarging, rounded
    /// to the nearest pixel and at least 1: the sizing rule the TFM.Imaging resize will follow too.
    /// </summary>
    public static SKImageInfo FitMax(SKImageInfo source, int box)
    {
        double scale = Math.Min((double)box / source.Width, (double)box / source.Height);
        if (scale >= 1.0)
            return source;
        return source.WithSize(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
    }

    public static SKBitmap Resize(SKBitmap source, int box) =>
        source.Resize(FitMax(source.Info, box), Sampling) ?? throw new InvalidOperationException("SkiaSharp could not resize the image.");

    public static SKData Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, quality) ?? throw new InvalidOperationException($"SkiaSharp could not encode {format}.");
    }

    public static SKData EncodeWebPLossless(SKBitmap bitmap)
    {
        using var pixmap = bitmap.PeekPixels();
        return pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75))
            ?? throw new InvalidOperationException("SkiaSharp could not encode lossless WebP.");
    }
}
