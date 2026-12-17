using System.Globalization;

namespace TFM.Imaging.Tests;

/// <summary>
/// The EXIF model against tests/fixtures/metadata, whose EXIF blocks generate_metadata.py lays
/// out by hand in both byte orders: every expected value is one of the generator's inputs.
/// </summary>
public class ExifModelTests
{
    private const string Folder = "metadata";

    /// <summary>The fixtures that carry the hand-laid EXIF block.</summary>
    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.TryGetProperty("exif", out _))
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryEntry_HasItsDirectoryTypeValueAndDescription(string file)
    {
        var exif = Read(file);
        var expect = Fixtures.Manifest(Folder)[file].GetProperty("exif");

        Assert.Equal(expect.GetProperty("entries").GetArrayLength(), exif.Count);
        foreach (var want in expect.GetProperty("entries").EnumerateArray())
        {
            var directory = Enum.Parse<ExifDirectory>(want.GetProperty("directory").GetString()!);
            ushort tag = want.GetProperty("tag").GetUInt16();
            string name = want.GetProperty("name").GetString()!;

            var entry = exif.Find(tag, directory);
            Assert.True(entry is not null, $"{directory} {name} is missing");
            Assert.Equal(name, entry.Name);
            Assert.Equal(Enum.Parse<TiffFieldType>(want.GetProperty("type").GetString()!), entry.Type);
            Assert.Equal(want.GetProperty("count").GetInt32(), entry.Count);
            Assert.Equal(expect.GetProperty("byteOrder").GetString() == "MM", entry.IsBigEndian);
            Assert.Equal(want.GetProperty("bytesSha256").GetString(), Canonical.Sha256(entry.Bytes.Span));
            Assert.Equal(want.GetProperty("description").GetString(), entry.Description);

            Assert.Equal(want.TryGetProperty("text", out var text) ? text.GetString() : null, entry.Text);

            if (want.TryGetProperty("numbers", out var numbers))
            {
                Assert.Equal(numbers.GetArrayLength(), entry.Numbers.Count);
                for (int i = 0; i < entry.Numbers.Count; i++)
                    Assert.Equal(numbers[i].GetDouble(), entry.Numbers[i], 12);
            }
            else
            {
                Assert.Empty(entry.Numbers);
            }

            if (want.TryGetProperty("rationals", out var rationals))
            {
                Assert.Equal(
                    rationals.EnumerateArray().Select(r => new Rational(r[0].GetInt64(), r[1].GetInt64())),
                    entry.Rationals);
            }
            else
            {
                Assert.Empty(entry.Rationals);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Gps_CombinesTheDirectory(string file)
    {
        var want = Fixtures.Manifest(Folder)[file].GetProperty("exif").GetProperty("gps");

        var gps = Read(file).Gps;

        Assert.NotNull(gps);
        Assert.Equal(want.GetProperty("latitude").GetDouble(), gps.Latitude, 9);
        Assert.Equal(want.GetProperty("longitude").GetDouble(), gps.Longitude, 9);
        Assert.Equal(want.GetProperty("altitude").GetDouble(), gps.Altitude!.Value, 9);
        Assert.Equal(Date(want.GetProperty("timestamp")), gps.Timestamp);
        Assert.Equal(TimeSpan.Zero, gps.Timestamp!.Value.Offset);
        Assert.Equal(want.GetProperty("speed").GetDouble(), gps.Speed!.Value, 9);
        Assert.Equal(want.GetProperty("imageDirection").GetDouble(), gps.ImageDirection!.Value, 9);
        Assert.Equal(want.GetProperty("horizontalError").GetDouble(), gps.HorizontalError!.Value, 9);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Dates_TakeTheirOffsetAndFractionFromTheirOwnTags(string file)
    {
        var want = Fixtures.Manifest(Folder)[file].GetProperty("exif");
        var exif = Read(file);

        AssertSameInstantAndOffset(Date(want.GetProperty("dateTimeOriginal")), exif.DateTimeOriginal);
        AssertSameInstantAndOffset(Date(want.GetProperty("dateTimeDigitised")), exif.DateTimeDigitised);
        AssertSameInstantAndOffset(Date(want.GetProperty("dateTimeModified")), exif.DateTimeModified);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ColourSpaceAndThumbnail_AreRead(string file)
    {
        var want = Fixtures.Manifest(Folder)[file].GetProperty("exif");
        var exif = Read(file);

        Assert.Equal(Enum.Parse<ExifColourSpace>(want.GetProperty("colourSpace").GetString()!), exif.ColourSpace);
        Assert.Equal(want.GetProperty("thumbnailSha256").GetString(), Canonical.Sha256(exif.Thumbnail.Span));
        Assert.Equal(ImageFormat.Jpeg, ImageDecoder.DetectFormat(exif.Thumbnail.Span));
    }

    [Fact]
    public void FindByName_PassesOverTheThumbnailDirectory()
    {
        var exif = Read("exif_rich_le.jpg");

        // The thumbnail directory reuses the primary directory's names for a different image.
        Assert.Null(exif.Find("Compression"));
        Assert.Equal(6, exif.Find(0x0103, ExifDirectory.Thumbnail)!.Numbers[0]);
        Assert.Equal(72, exif.Find("XResolution")!.Numbers[0]);
        Assert.Equal(96, exif.Find(0x011A, ExifDirectory.Thumbnail)!.Numbers[0]);
        Assert.True(exif.TryGetResolution(out var resolution));
        Assert.Equal(72, resolution.Horizontal);
    }

    [Fact]
    public void Kinds_GeneralTakesTheInteropAndThumbnailDirectories_GpsOnlyItsOwn()
    {
        var bytes = Fixtures.Load(Folder, "exif_rich_be.jpg");

        var general = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Exif }).Exif!;
        var gps = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Gps }).Exif!;

        Assert.Contains(general, e => e.Directory == ExifDirectory.Interop);
        Assert.Contains(general, e => e.Directory == ExifDirectory.Thumbnail);
        Assert.False(general.Thumbnail.IsEmpty);
        Assert.Null(general.Gps);

        Assert.All(gps, e => Assert.Equal(ExifDirectory.Gps, e.Directory));
        Assert.True(gps.Thumbnail.IsEmpty);
        Assert.NotNull(gps.Gps);
    }

    [Fact]
    public void TiffFile_NextDirectoryIsAnotherImage_NotAThumbnail()
    {
        // Two directories, each with one Make entry; the second is the file's second page.
        var tiff = new byte[64];
        "II"u8.CopyTo(tiff);
        tiff[2] = 42;
        tiff[4] = 8;
        WriteMakeDirectory(tiff, 8, next: 26, "Ab\0\0"u8);
        WriteMakeDirectory(tiff, 26, next: 0, "Cd\0\0"u8);

        var asFile = ImageDecoder.ReadMetadata(tiff).Exif!;
        var asBlock = ExifReader.Read(tiff)!;

        Assert.Single(asFile);
        Assert.Equal(2, asBlock.Count);
        Assert.Equal(ExifDirectory.Thumbnail, asBlock[1].Directory);
        Assert.Equal("Cd", asBlock[1].Text);
    }

    [Fact]
    public void ThumbnailOutsideTheBlock_IsLeftOut_NotThrown()
    {
        var block = ExifBlockOf("exif_rich_le.png");
        var truncated = block[..^20];

        var exif = ExifReader.Read(truncated)!;

        Assert.True(exif.Thumbnail.IsEmpty);
        Assert.Equal("Acme", exif.Find("Make")!.Text);
    }

    [Theory]
    [InlineData("2024:03:09 17:45:30", "2024-03-09T17:45:30+00:00")]
    [InlineData("2024-03-09T17:45:30", "2024-03-09T17:45:30+00:00")]
    [InlineData("0000:00:00 00:00:00", null)]
    [InlineData("                   ", null)]
    [InlineData("2024:02:30 10:00:00", null)]
    [InlineData("2024:03:09 24:00:00", null)]
    [InlineData("2024:03:09", null)]
    public void DateTimeModified_AcceptsDates_AndNothingElse(string stored, string? expected)
    {
        var text = System.Text.Encoding.ASCII.GetBytes(stored + "\0");
        var block = new byte[26 + text.Length];
        "II"u8.CopyTo(block);
        block[2] = 42;
        block[4] = 8;
        block[8] = 1;
        block[10] = 0x32;
        block[11] = 0x01;
        block[12] = 2;
        block[14] = (byte)text.Length;
        block[18] = 26;
        text.CopyTo(block, 26);

        var date = ExifReader.Read(block)!.DateTimeModified;

        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), date);
    }

    [Fact]
    public void Rational_DividesOut_AndZeroDenominatorIsZero()
    {
        Assert.Equal(0.5, new Rational(1, 2).ToDouble());
        Assert.Equal(0, new Rational(5, 0).ToDouble());
        Assert.Equal("-1/3", new Rational(-1, 3).ToString());
    }

    private static ExifData Read(string file) =>
        ImageDecoder.ReadMetadata(Fixtures.Load(Folder, file)).Exif ?? throw new InvalidOperationException($"{file} has no EXIF.");

    /// <summary>The raw eXIf chunk of a PNG fixture.</summary>
    private static byte[] ExifBlockOf(string pngFile)
    {
        var png = Fixtures.Load(Folder, pngFile);
        int at = png.AsSpan().IndexOf("eXIf"u8);
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at - 4));
        return png.AsSpan(at + 4, length).ToArray();
    }

    private static void WriteMakeDirectory(byte[] tiff, int at, byte next, ReadOnlySpan<byte> make)
    {
        tiff[at] = 1;
        tiff[at + 2] = 0x0F;
        tiff[at + 3] = 0x01;
        tiff[at + 4] = 2;
        tiff[at + 6] = 3;
        make.CopyTo(tiff.AsSpan(at + 10));
        tiff[at + 14] = next;
    }

    private static DateTimeOffset Date(JsonElement value) =>
        DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture);

    private static void AssertSameInstantAndOffset(DateTimeOffset expected, DateTimeOffset? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected, actual.Value);
        Assert.Equal(expected.Offset, actual.Value.Offset);
    }
}
