using BenchmarkDotNet.Attributes;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>
/// Decoding one corpus file into what a PDF writer needs, by each library.
/// </summary>
/// <remarks>
/// The ImageSharp side (3.1.12, the version TFM.Scryber.Core ships) decodes and then copies the pixels into RGB24 rows and an 8-bit alpha
/// plane, which is exactly the work TFM.Scryber.Core's ImageSharp classes do before writing an
/// image stream, so both sides end at the same point: samples ready for the PDF.
/// TFM.Imaging returns the PDF layout directly, or the data still encoded where a PDF can embed it
/// as is. The "Samples" variant forbids that, to show the decoder itself.
/// </remarks>
[MemoryDiagnoser]
public class DecodeBenchmarks
{
    private static readonly ImageDecodeOptions SamplesOnly = new() { AllowEncoded = false };

    private byte[] _data = [];
    private byte[] _rgbRow = [];
    private byte[] _alpha = [];

    [ParamsSource(nameof(Files))]
    public string File { get; set; } = string.Empty;

    /// <summary>
    /// Every generated file, and of the four real photographs the two furthest apart: the lake
    /// (smooth sky) and the foliage (detail everywhere). All four would add 60 rows for little news.
    /// </summary>
    public static IEnumerable<string> Files() => Corpus.Files().Where(f =>
    {
        string name = f[(f.IndexOf('/') + 1)..];
        return !name.StartsWith("real_", StringComparison.Ordinal)
            || name.StartsWith("real_lake", StringComparison.Ordinal)
            || name.StartsWith("real_foliage", StringComparison.Ordinal);
    });

    [GlobalSetup]
    public void Setup()
    {
        _data = Corpus.Load(File);
        var info = Image.Identify(_data);
        _rgbRow = new byte[info.Width * 3];
        _alpha = new byte[info.Width * info.Height];
    }

    [Benchmark(Baseline = true)]
    public long ImageSharp()
    {
        using var image = Image.Load<Rgba32>(_data);
        long checksum = 0;
        var rgb = _rgbRow;
        var alpha = _alpha;
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                PixelOperations<Rgba32>.Instance.ToRgb24Bytes(SixLabors.ImageSharp.Configuration.Default, row, rgb, row.Length);
                int o = y * row.Length;
                for (int x = 0; x < row.Length; x++)
                    alpha[o + x] = row[x].A;
                checksum += rgb[0];
            }
        });
        return checksum;
    }

    [Benchmark]
    public long ImageSharpIdentify() => Image.Identify(_data).Width;

    /// <summary>
    /// SkiaSharp decoding to its native 32-bit layout, as server-side pipelines do before resizing.
    /// -1 for a format SkiaSharp does not decode (TIFF).
    /// </summary>
    [Benchmark]
    public long Skia()
    {
        // SKBitmap.Decode throws rather than returning null for a format it has no codec for.
        using var codec = SKCodec.Create(SKData.CreateCopy(_data));
        if (codec is null)
            return -1;
        using var bitmap = SKBitmap.Decode(codec);
        return bitmap.ByteCount;
    }

    [Benchmark]
    public long TfmImaging()
    {
        using var image = ImageDecoder.Decode(_data);
        return image.Pixels.Length + image.Alpha.Length + (image.Encoded?.Data.Length ?? 0);
    }

    [Benchmark]
    public long TfmImagingSamples()
    {
        using var image = ImageDecoder.Decode(_data, SamplesOnly);
        return image.Pixels.Length + image.Alpha.Length;
    }
}
