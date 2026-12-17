namespace TFM.Imaging.Tests;

/// <summary>
/// Decoders read untrusted files, so a damaged file must fail with <see cref="ImagingException"/>
/// and nothing else: never an index, overflow or decompression exception, never a hang. This
/// mutates every committed fixture of every format and decodes the result. The mutations are
/// seeded from the fixture's name (<see cref="Fixtures.Seed"/>), so a run is the same every time
/// and a failure can be run again; they do not explore further from run to run.
/// </summary>
public class RobustnessTests
{
    private const int MutationsPerFixture = 300;

    public static TheoryData<string, string> AllFixtures()
    {
        var data = new TheoryData<string, string>();
        foreach (var (folder, file) in Fixtures.All())
            data.Add(folder, file);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void MutatedFixture_FailsOnlyWithImagingException(string folder, string file)
    {
        var original = Fixtures.Load(folder, file);
        var random = new Random(Fixtures.Seed(folder, file, test: 1));
        var options = new ImageDecodeOptions { MaxPixels = 4_000_000, MaxDecodedBytes = 64L << 20 };

        for (int i = 0; i < MutationsPerFixture; i++)
        {
            var mutated = Fuzz.Mutate(original, random);
            try
            {
                using var image = ImageDecoder.Decode(mutated, options);
            }
            catch (ImagingException)
            {
            }
            catch (Exception other)
            {
                Assert.Fail($"{folder}/{file} mutation {i} threw {other.GetType().Name}: {other.Message}");
            }
        }
    }

    /// <summary>
    /// The same kind of mutations through everything else that reads untrusted bytes: see
    /// <see cref="Fuzz.Exercise"/>. tests/TFM.Imaging.Stress runs the same for longer, with other seeds.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void MutatedFixture_IdentifyAndDecodePixels_FailOnlyWithImagingException(string folder, string file)
    {
        var original = Fixtures.Load(folder, file);
        var random = new Random(Fixtures.Seed(folder, file, test: 2));

        for (int i = 0; i < MutationsPerFixture; i++)
        {
            var mutated = Fuzz.Mutate(original, random);
            try
            {
                Fuzz.Exercise(mutated, i);
            }
            catch (Exception other)
            {
                Assert.Fail($"{folder}/{file} mutation {i} threw {other.GetType().Name}: {other.Message}");
            }
        }
    }
}
