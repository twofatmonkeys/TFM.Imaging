using BenchmarkDotNet.Attributes;
using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>Resizing decoded pixels to fit a square box, without the decode or the encode.</summary>
[MemoryDiagnoser]
public class ResizeBenchmarks
{
    private SKBitmap _skiaSource = null!;
    private PixelImage _tfmSource = null!;
    private int _box;

    /// <summary>"SIZE/name.ext to BOX".</summary>
    [ParamsSource(nameof(Cases))]
    public string Case { get; set; } = string.Empty;

    public static IEnumerable<string> Cases() =>
    [
        "L/photo_rgb.png to 1600", "L/photo_rgb.png to 400", "M/photo_rgb.png to 160",
        // Real photographs.
        "L/real_bridge.png to 1600", "L/real_foliage.png to 400",
    ];

    [GlobalSetup]
    public void Setup()
    {
        string[] parts = Case.Split(" to ");
        var data = Corpus.Load(parts[0]);
        _skiaSource = SkiaBaseline.Decode(data);
        _tfmSource = ImageDecoder.DecodePixels(data);
        _box = int.Parse(parts[1]);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _skiaSource.Dispose();
        _tfmSource.Dispose();
    }

    [Benchmark(Baseline = true)]
    public long Skia()
    {
        using var resized = SkiaBaseline.Resize(_skiaSource, _box);
        return resized.ByteCount;
    }

    /// <summary>The same fit, with the default filter (bicubic when reducing).</summary>
    [Benchmark]
    public long TfmImaging()
    {
        using var resized = _tfmSource.Resize(new ResizeOptions { Width = _box, Height = _box });
        return resized.Pixels.Length;
    }
}
