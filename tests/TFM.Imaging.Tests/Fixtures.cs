namespace TFM.Imaging.Tests;

/// <summary>
/// Loads the committed fixtures and their manifests (tests/fixtures/&lt;format&gt;/manifest.json),
/// which the generate_&lt;format&gt;.py scripts beside them produce.
/// </summary>
internal static class Fixtures
{
    public static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures");

    public static byte[] Load(string folder, string file) => File.ReadAllBytes(Path.Combine(Root, folder, file));

    /// <summary>The manifest entries of one format folder, keyed by file name.</summary>
    public static IReadOnlyDictionary<string, JsonElement> Manifest(string folder)
    {
        using var stream = File.OpenRead(Path.Combine(Root, folder, "manifest.json"));
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("file").GetString()!, e => e.Clone());
    }

    /// <summary>Theory data: one row per fixture file in a format folder.</summary>
    public static TheoryData<string> Files(string folder)
    {
        var data = new TheoryData<string>();
        foreach (var file in Manifest(folder).Keys.Order())
            data.Add(file);
        return data;
    }

    /// <summary>
    /// A seed for a test's random mutations that is the same on every run, every machine and
    /// every framework: an FNV-1a hash of the fixture's name and a number that tells one test's
    /// sequence from another's. Never seed from <see cref="HashCode"/> or
    /// <see cref="object.GetHashCode"/>: those differ from process to process, so a failure
    /// seen once could not be run again.
    /// </summary>
    public static int Seed(string folder, string file, int test)
    {
        uint hash = 2166136261;
        foreach (char c in $"{folder}/{file}#{test}")
        {
            hash ^= c;
            hash *= 16777619;
        }

        return (int)hash;
    }

    /// <summary>Every fixture of every format, for tests that apply to all of them.</summary>
    public static IEnumerable<(string Folder, string File)> All() =>
        Directory.EnumerateDirectories(Root)
            .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
            .SelectMany(d => Manifest(Path.GetFileName(d)).Keys.Select(f => (Path.GetFileName(d), f)));
}
