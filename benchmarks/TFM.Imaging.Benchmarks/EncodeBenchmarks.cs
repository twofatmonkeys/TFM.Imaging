using BenchmarkDotNet.Attributes;
using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>Encoding decoded pixels to a file format, without the decode.</summary>
[MemoryDiagnoser]
public class EncodeBenchmarks
{
    private SKBitmap _skiaSource = null!;
    private PixelImage _tfmSource = null!;

    /// <summary>The generated photo at both sizes, then two real photographs: smooth sky, and detail everywhere.</summary>
    [Params("M/photo_rgb.png", "L/photo_rgb.png", "L/real_lake.png", "L/real_foliage.png")]
    public string File { get; set; } = string.Empty;

    [Params("Jpeg q85", "Png", "WebP q80", "WebP lossless")]
    public string Format { get; set; } = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        var data = Corpus.Load(File);
        _skiaSource = SkiaBaseline.Decode(data);
        _tfmSource = ImageDecoder.DecodePixels(data);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _skiaSource.Dispose();
        _tfmSource.Dispose();
    }

    /// <summary>-1 for a format TFM.Imaging does not encode yet.</summary>
    [Benchmark]
    public long TfmImaging() => Format switch
    {
        "Jpeg q85" => ImageEncoder.EncodeJpeg(_tfmSource, new JpegEncodeOptions { Quality = 85 }).Length,
        "Png" => ImageEncoder.EncodePng(_tfmSource).Length,
        // Quality 75 as SkiaBaseline.EncodeWebPLossless asks libwebp for.
        "WebP lossless" => ImageEncoder.EncodeWebP(_tfmSource, new WebPEncodeOptions { Lossless = true, Quality = 75 }).Length,
        "WebP q80" => ImageEncoder.EncodeWebP(_tfmSource, new WebPEncodeOptions { Quality = 80 }).Length,
        _ => throw new ArgumentOutOfRangeException(nameof(Format), Format, "Unknown format case."),
    };

    [Benchmark(Baseline = true)]
    public long Skia()
    {
        using var data = Format switch
        {
            "Jpeg q85" => SkiaBaseline.Encode(_skiaSource, SKEncodedImageFormat.Jpeg, 85),
            "Png" => SkiaBaseline.Encode(_skiaSource, SKEncodedImageFormat.Png, 100),
            "WebP q80" => SkiaBaseline.Encode(_skiaSource, SKEncodedImageFormat.Webp, 80),
            "WebP lossless" => SkiaBaseline.EncodeWebPLossless(_skiaSource),
            _ => throw new ArgumentOutOfRangeException(nameof(Format), Format, "Unknown format case."),
        };
        return data.Size;
    }
}
