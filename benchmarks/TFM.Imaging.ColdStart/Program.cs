using System.Diagnostics;
using System.Globalization;
using TFM.Imaging;

// Usage: TFM.Imaging.ColdStart <file> <default|samples> <decodes>
// Decodes one file the given number of times in this fresh process and prints each decode's
// time in milliseconds on one line.
byte[] data = File.ReadAllBytes(args[0]);
var options = args[1] == "samples" ? new ImageDecodeOptions { AllowEncoded = false } : ImageDecodeOptions.Default;
int decodes = int.Parse(args[2], CultureInfo.InvariantCulture);
var times = new double[decodes];

for (int i = 0; i < decodes; i++)
{
    long start = Stopwatch.GetTimestamp();
    using (ImageDecoder.Decode(data, options))
    {
    }

    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}

Console.WriteLine(string.Join(" ", times.Select(t => t.ToString("F3", CultureInfo.InvariantCulture))));
