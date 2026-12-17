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

/// <summary>
/// PNG at each compression level, against Skia at the zlib level each maps to before .NET 10
/// (1, 6 and 9; Skia's default is 6). Returns the file length, so sizes show in the results.
/// </summary>
[MemoryDiagnoser]
public class PngCompressionBenchmarks
{
    private SKBitmap _skiaSource = null!;
    private PixelImage _tfmSource = null!;

    /// <summary>The generated photo, two real photographs and a flat diagram, the content PNG is mostly chosen for.</summary>
    [Params("L/photo_rgb.png", "L/real_lake.png", "L/real_foliage.png", "L/diagram_rgb.png")]
    public string File { get; set; } = string.Empty;

    [Params(PngCompression.Fastest, PngCompression.Balanced, PngCompression.Smallest)]
    public PngCompression Compression { get; set; }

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

    [Benchmark]
    public long TfmImaging() => ImageEncoder.EncodePng(_tfmSource, new PngEncodeOptions { Compression = Compression }).Length;

    [Benchmark(Baseline = true)]
    public long Skia()
    {
        int level = Compression switch { PngCompression.Fastest => 1, PngCompression.Smallest => 9, _ => 6 };
        using var pixmap = _skiaSource.PeekPixels();
        using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, level))
            ?? throw new InvalidOperationException("SkiaSharp could not encode PNG.");
        return data.Size;
    }
}
