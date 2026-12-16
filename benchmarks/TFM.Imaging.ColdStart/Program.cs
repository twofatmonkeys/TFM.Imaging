using System.Diagnostics;
using System.Globalization;
using TFM.Imaging;

// Usage: TFM.Imaging.ColdStart <file> <default|samples|thumbnail|rendition> <runs>
// Runs one operation on one file the given number of times in this fresh process and prints each
// run's time in milliseconds on one line. default and samples decode (pass-through or samples);
// thumbnail renders to fit 400x400 as JPEG q85 and rendition to fit 1280x1280 as WebP q75, as the
// ThumbnailBenchmarks cases do and as a worker or low-traffic site pays on its first images.
byte[] data = File.ReadAllBytes(args[0]);
Action operation = args[1] switch
{
    "default" => () => ImageDecoder.Decode(data).Dispose(),
    "samples" => () => ImageDecoder.Decode(data, new ImageDecodeOptions { AllowEncoded = false }).Dispose(),
    "thumbnail" => () => ImageRenderer.Render(data, Render(400, ImageFormat.Jpeg, 85)),
    "rendition" => () => ImageRenderer.Render(data, Render(1280, ImageFormat.WebP, 75)),
    _ => throw new ArgumentException($"Unknown mode '{args[1]}'."),
};
int runs = int.Parse(args[2], CultureInfo.InvariantCulture);
var times = new double[runs];

for (int i = 0; i < runs; i++)
{
    long start = Stopwatch.GetTimestamp();
    operation();
    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}

Console.WriteLine(string.Join(" ", times.Select(t => t.ToString("F3", CultureInfo.InvariantCulture))));

static RenderOptions Render(int box, ImageFormat format, int quality) => new()
{
    Resize = new ResizeOptions { Width = box, Height = box, Fit = FitMode.Max },
    Format = format,
    Quality = quality,
};
