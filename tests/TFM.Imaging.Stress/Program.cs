using System.Diagnostics;
using System.Globalization;
using TFM.Imaging;
using TFM.Imaging.Tests;

// Fuzzes the library for far longer than the test suite can: every fixture under tests/fixtures
// is damaged many thousands of times and put through every entry point that reads untrusted
// bytes (Fuzz.Exercise, the robustness tests' own). Anything but an ImagingException is a defect.
//
//   dotnet run -c Release -f net10.0 --project tests/TFM.Imaging.Stress -- [options] [filter ...]
//
//   --mutations N   mutations per fixture (default 20,000; the tests do 300)
//   --seed S        varies the mutations (default 1); a run is repeatable from its seed
//   filter          only fixtures whose "folder/file" contains one of these, any case
//
// Exits 1 if anything strayed, with each distinct failure, how often, and the first mutation
// that caused it. Run it on the oldest and newest target frameworks when a parser changes: the
// suite's seeds are fixed, so it no longer explores, and both metadata defects of December 2026
// showed about once in 150,000 mutations. The large fixtures take minutes each at that count.

int mutations = 20_000;
int seed = 1;
var filters = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--mutations" or "--seed")
    {
        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
            return Usage($"{args[i]} needs a whole number.");
        if (args[i++] == "--mutations")
            mutations = value;
        else
            seed = value;
    }
    else if (args[i].StartsWith('-'))
    {
        return Usage($"Unknown option {args[i]}.");
    }
    else
    {
        filters.Add(args[i]);
    }
}

string? root = FindFixtures();
if (root is null)
    return Usage("No tests/fixtures folder above the program; run it from inside the repository.");

var fixtures = Directory.EnumerateDirectories(root)
    .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
    .SelectMany(d => Directory.EnumerateFiles(d).Where(f => Path.GetFileName(f) != "manifest.json"))
    .Select(f => (Name: $"{Path.GetFileName(Path.GetDirectoryName(f))}/{Path.GetFileName(f)}", Path: f))
    .Where(f => filters.Count == 0 || filters.Any(x => f.Name.Contains(x, StringComparison.OrdinalIgnoreCase)))
    .OrderBy(f => f.Name, StringComparer.Ordinal)
    .ToList();
if (fixtures.Count == 0)
    return Usage("No fixture matches.");

Console.WriteLine($"{fixtures.Count} fixtures, {mutations:N0} mutations each, seed {seed}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
var failures = new Dictionary<string, (int Count, int First)>();
var clock = Stopwatch.StartNew();
foreach (var (name, path) in fixtures)
{
    byte[] original = File.ReadAllBytes(path);
    var random = new Random(SeedFor(name, seed));
    for (int i = 0; i < mutations; i++)
    {
        byte[] mutated = Fuzz.Mutate(original, random);
        try
        {
            Fuzz.Exercise(mutated, i);
        }
        catch (Exception stray)
        {
            string where = stray.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("TFM.Imaging.", StringComparison.Ordinal) && !l.Contains("Fuzz.", StringComparison.Ordinal))?.Trim() ?? "";
            string key = $"{name}: {stray.GetType().FullName}: {stray.Message.Split('\n')[0].Trim()}\n          {where}";
            failures[key] = failures.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, i);
        }
    }
}

foreach (var (failure, (count, first)) in failures.OrderBy(f => f.Key, StringComparer.Ordinal))
    Console.WriteLine($"{count,7} x  {failure}\n          first at mutation {first}");
Console.WriteLine(failures.Count == 0
    ? $"No stray exceptions in {clock.Elapsed.TotalSeconds:N0} s."
    : $"{failures.Count} distinct stray exceptions in {clock.Elapsed.TotalSeconds:N0} s. Repeat with the same seed and a filter to reproduce one.");
return failures.Count == 0 ? 0 : 1;

static int Usage(string problem)
{
    Console.Error.WriteLine(problem);
    Console.Error.WriteLine("Usage: dotnet run -c Release -f net10.0 --project tests/TFM.Imaging.Stress -- [--mutations N] [--seed S] [filter ...]");
    return 2;
}

// The same on every run and framework for a given fixture and seed (FNV-1a), unlike string.GetHashCode.
static int SeedFor(string name, int seed)
{
    uint hash = 2166136261;
    foreach (char c in $"{name}#{seed.ToString(CultureInfo.InvariantCulture)}")
    {
        hash ^= c;
        hash *= 16777619;
    }

    return (int)hash;
}

static string? FindFixtures()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        string candidate = Path.Combine(directory.FullName, "tests", "fixtures");
        if (Directory.Exists(candidate))
            return candidate;
    }

    return null;
}
