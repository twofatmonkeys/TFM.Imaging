using BenchmarkDotNet.Attributes;
using SkiaSharp;

namespace TFM.Imaging.Benchmarks;

/// <summary>
/// Whole server-side pipelines from uploaded bytes to stored bytes: decode, orient, resize or
/// flatten, encode. Each case is one shape of work a thumbnail worker or an image service does.
/// </summary>
[MemoryDiagnoser]
public class ThumbnailBenchmarks
{
    public const string Thumbnail = "L/photo_baseline.jpg to 400 JPEG q85";
    public const string PhoneThumbnail = "Phone/phone_orient6.jpg oriented to 600 JPEG q85";
    public const string Rendition = "L/photo_rgb.png to 1280 WebP q75";
    public const string Flatten = "M/photo_rgba.png flattened to JPEG q80";

    // The same shapes of work on real photographs.
    public const string RealThumbnail = "L/real_bridge.jpg to 400 JPEG q85";
    public const string RealPhoneThumbnail = "Phone/real_lake_orient6.jpg oriented to 600 JPEG q85";
    public const string RealRendition = "L/real_room.png to 1280 WebP q75";

    private byte[] _data = [];

    [Params(Thumbnail, PhoneThumbnail, Rendition, Flatten, RealThumbnail, RealPhoneThumbnail, RealRendition)]
    public string Case { get; set; } = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        _data = Corpus.Load(Case[..Case.IndexOf(' ')]);
        if (Case is PhoneThumbnail or RealPhoneThumbnail)
        {
            using var codec = SKCodec.Create(SKData.CreateCopy(_data));
            if (codec.EncodedOrigin != SKEncodedOrigin.RightTop)
                throw new InvalidOperationException($"The phone corpus file of '{Case}' has origin {codec.EncodedOrigin}, not RightTop (EXIF 6). Regenerate the corpus.");
        }
    }

    [Benchmark(Baseline = true)]
    public long Skia() => Case switch
    {
        Thumbnail or RealThumbnail => SkiaResizeEncode(_data, 400, SKEncodedImageFormat.Jpeg, 85),
        PhoneThumbnail or RealPhoneThumbnail => SkiaPhoneThumbnail(_data),
        Rendition or RealRendition => SkiaResizeEncode(_data, 1280, SKEncodedImageFormat.Webp, 75),
        Flatten => SkiaFlatten(_data),
        _ => throw new ArgumentOutOfRangeException(nameof(Case), Case, "Unknown case."),
    };

    /// <summary>The same work through <see cref="ImageRenderer"/>.</summary>
    [Benchmark]
    public long TfmImaging() => Case switch
    {
        Thumbnail or RealThumbnail => Render(400, ImageFormat.Jpeg, 85),
        PhoneThumbnail or RealPhoneThumbnail => Render(600, ImageFormat.Jpeg, 85),
        Rendition or RealRendition => Render(1280, ImageFormat.WebP, 75),
        Flatten => ImageRenderer.Render(_data, new RenderOptions { Quality = 80 }).Bytes.Length,
        _ => throw new ArgumentOutOfRangeException(nameof(Case), Case, "Unknown case."),
    };

    private long Render(int box, ImageFormat format, int quality) =>
        ImageRenderer.Render(_data, new RenderOptions { Resize = new ResizeOptions { Width = box, Height = box }, Format = format, Quality = quality }).Bytes.Length;

    private static long SkiaResizeEncode(byte[] data, int box, SKEncodedImageFormat format, int quality)
    {
        using var decoded = SkiaBaseline.Decode(data);
        using var resized = SkiaBaseline.Resize(decoded, box);
        using var encoded = SkiaBaseline.Encode(resized, format, quality);
        return encoded.Size;
    }

    /// <summary>Reads the EXIF origin, rotates the full-size image upright, then resizes and encodes.</summary>
    private static long SkiaPhoneThumbnail(byte[] data)
    {
        using var codec = SKCodec.Create(SKData.CreateCopy(data));
        using var decoded = SKBitmap.Decode(codec);
        using var upright = new SKBitmap(decoded.Height, decoded.Width, decoded.ColorType, decoded.AlphaType);
        using (var canvas = new SKCanvas(upright))
        {
            canvas.Translate(upright.Width, 0);
            canvas.RotateDegrees(90);
            canvas.DrawBitmap(decoded, 0, 0);
        }

        using var resized = SkiaBaseline.Resize(upright, 600);
        using var encoded = SkiaBaseline.Encode(resized, SKEncodedImageFormat.Jpeg, 85);
        return encoded.Size;
    }

    /// <summary>Draws an image with alpha onto white, then encodes it as JPEG, which has no alpha.</summary>
    private static long SkiaFlatten(byte[] data)
    {
        using var decoded = SkiaBaseline.Decode(data);
        using var opaque = new SKBitmap(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(opaque))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(decoded, 0, 0);
        }

        using var encoded = SkiaBaseline.Encode(opaque, SKEncodedImageFormat.Jpeg, 80);
        return encoded.Size;
    }
}
