using BenchmarkDotNet.Attributes;
using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>Encoding decoded pixels to a file format, without the decode.</summary>
[MemoryDiagnoser]
public class EncodeBenchmarks
{
    private SKBitmap _skiaSource = null!;

    [Params("M/photo_rgb.png", "L/photo_rgb.png")]
    public string File { get; set; } = string.Empty;

    [Params("Jpeg q85", "Png", "WebP q80", "WebP lossless")]
    public string Format { get; set; } = string.Empty;

    [GlobalSetup]
    public void Setup() => _skiaSource = SkiaBaseline.Decode(Corpus.Load(File));

    [GlobalCleanup]
    public void Cleanup() => _skiaSource.Dispose();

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
