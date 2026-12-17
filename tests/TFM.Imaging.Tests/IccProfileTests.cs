using System.Buffers.Binary;
using System.Globalization;

namespace TFM.Imaging.Tests;

/// <summary>
/// ICC profiles against tests/fixtures/metadata: profiles that icc_profiles.py writes by hand, so
/// what each must say about itself is one of the generator's inputs, and images carrying them in
/// every container, from which the profile must come back byte for byte.
/// </summary>
public class IccProfileTests
{
    private const string Folder = "metadata";

    public static TheoryData<string> Profiles() => With("profile");

    public static TheoryData<string> ImagesWithProfiles() => With("icc");

    [Theory]
    [MemberData(nameof(Profiles))]
    public void Profile_SaysWhatItWasWrittenToSay(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var want = Fixtures.Manifest(Folder)[file].GetProperty("profile");

        Assert.True(IccProfile.TryParse(bytes, out var profile));

        Assert.Equal(want.GetProperty("size").GetInt32(), profile.Data.Length);
        Assert.Equal(bytes, profile.Data.ToArray());
        Assert.Equal(want.GetProperty("version").GetString(), profile.Version.ToString());
        Assert.Equal(Enum.Parse<IccProfileClass>(want.GetProperty("profileClass").GetString()!), profile.Class);
        Assert.Equal(Enum.Parse<IccColourSpace>(want.GetProperty("colourSpace").GetString()!), profile.ColourSpace);
        Assert.Equal(Enum.Parse<IccColourSpace>(want.GetProperty("connectionSpace").GetString()!), profile.ConnectionSpace);
        Assert.Equal(want.GetProperty("components").GetInt32(), profile.ComponentCount);
        Assert.Equal(Enum.Parse<IccRenderingIntent>(want.GetProperty("intent").GetString()!), profile.RenderingIntent);
        Assert.Equal(DateTime.Parse(want.GetProperty("created").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), profile.Created);
        Assert.Equal(want.GetProperty("description").GetString(), profile.Description);
        Assert.Equal(want.GetProperty("copyright").GetString(), profile.Copyright);
        Assert.Equal(Enum.Parse<IccWellKnownProfile>(want.GetProperty("wellKnown").GetString()!), profile.WellKnown);
        Assert.Equal(want.GetProperty("tags").EnumerateArray().Select(t => t.GetString()), profile.Tags.Select(t => t.Signature));
        Assert.True(profile.ProfileId.Span.SequenceEqual(new byte[16]));
        Assert.Contains(profile.ColourSpace.ToString(), profile.ToString());
    }

    [Theory]
    [MemberData(nameof(ImagesWithProfiles))]
    public void ImageProfile_ComesBackByteForByte(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var expected = Fixtures.Load(Folder, Fixtures.Manifest(Folder)[file].GetProperty("icc").GetString()!);

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.NotNull(metadata.IccProfile);
        Assert.Equal(Canonical.Sha256(expected), Canonical.Sha256(metadata.IccProfile.Data.Span));
        Assert.Equal(IccWellKnownProfile.Srgb, metadata.IccProfile.WellKnown);

        // Changing the caller's bytes afterwards must not reach the profile.
        Array.Clear(bytes);
        Assert.Equal(Canonical.Sha256(expected), Canonical.Sha256(metadata.IccProfile.Data.Span));
    }

    [Fact]
    public void Kinds_ChooseTheProfile()
    {
        var bytes = Fixtures.Load(Folder, "icc_and_exif.jpg");

        var all = ImageDecoder.ReadMetadata(bytes);
        var profileOnly = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.IccProfile });
        var exifOnly = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Exif | MetadataKinds.Gps });

        Assert.NotNull(all.Exif);
        Assert.NotNull(all.IccProfile);
        Assert.Null(profileOnly.Exif);
        Assert.NotNull(profileOnly.IccProfile);
        Assert.NotNull(exifOnly.Exif);
        Assert.Null(exifOnly.IccProfile);
        Assert.Contains("ICC (Synthetic sRGB)", all.ToString());
    }

    [Theory]
    [InlineData("icc_big.jpg")]
    [InlineData("icc_big.png")]
    [InlineData("icc_srgb.webp")]
    [InlineData("icc_srgb.tif")]
    public void ProfileOverTheLimit_IsLeftOut(string file)
    {
        var bytes = Fixtures.Load(Folder, file);

        // The PNG's profile is a kilobyte compressed and 150,000 bytes inflated: the limit is on the latter.
        var metadata = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 500 });

        Assert.Null(metadata.IccProfile);
    }

    [Fact]
    public void JpegProfileParts_MayComeInAnyOrder_ButMustAllBeThere()
    {
        var jpeg = Fixtures.Load(Folder, "icc_big.jpg");
        var expected = Fixtures.Load(Folder, "big_srgb.icc");
        var parts = PartOffsets(jpeg);
        Assert.Equal(3, parts.Count);

        // Renumber the parts 3, 2, 1 and reorder their profile bytes to match: same profile.
        var reversed = (byte[])jpeg.Clone();
        var payloads = parts.Select(p => jpeg.AsSpan(p.Data, p.Length).ToArray()).ToList();
        Assert.Equal(payloads[0].Length, payloads[1].Length);
        payloads[1].CopyTo(reversed, parts[0].Data);
        payloads[0].CopyTo(reversed, parts[1].Data);
        reversed[parts[0].Number] = 2;
        reversed[parts[1].Number] = 1;
        Assert.Equal(expected, ImageDecoder.ReadMetadata(reversed).IccProfile!.Data.ToArray());

        // A part numbered twice, or a count that disagrees, is not a profile.
        var duplicate = (byte[])jpeg.Clone();
        duplicate[parts[1].Number] = 1;
        Assert.Null(ImageDecoder.ReadMetadata(duplicate).IccProfile);

        var miscounted = (byte[])jpeg.Clone();
        miscounted[parts[2].Number + 1] = 4;
        Assert.Null(ImageDecoder.ReadMetadata(miscounted).IccProfile);
    }

    [Theory]
    [InlineData(new byte[] { 0x78, 0x20, 0, 0, 0, 1, 0x4B, 0x04, 0x00 })]
    [InlineData(new byte[] { 0x78, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[0])]
    public void PngProfileThatDoesNotInflate_IsLeftOut_NotThrown(byte[] zlib)
    {
        // The first is a stream that asks for a preset dictionary, which .NET's zlib reports as
        // an IOException, not as the InvalidDataException other damage gives.
        byte[] png = Fixtures.Load(Folder, "icc_srgb.png");
        int at = png.AsSpan().IndexOf("iCCP"u8);
        int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at - 4));
        int data = png.AsSpan(at).IndexOf((byte)0) + at + 2;
        Array.Clear(png, data, at + 4 + length - data);
        zlib.CopyTo(png, data);

        var metadata = ImageDecoder.ReadMetadata(png);

        Assert.Null(metadata.IccProfile);
        Assert.Equal(8, ImageDecoder.Identify(png).Width);
        Assert.Equal(png.Length > 0, MetadataRewriter.Strip(png).Length > 0);
    }

    [Fact]
    public void NotAProfile_IsRefused()
    {
        var profile = Fixtures.Load(Folder, "srgb_v4.icc");

        Assert.False(IccProfile.TryParse([], out _));
        Assert.False(IccProfile.TryParse(profile.AsSpan(0, 131), out _));
        Assert.False(IccProfile.TryParse(profile.AsSpan(0, profile.Length - 1), out _));

        var noSignature = (byte[])profile.Clone();
        noSignature[36] = (byte)'x';
        Assert.False(IccProfile.TryParse(noSignature, out _));

        var hugeSize = (byte[])profile.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(hugeSize, uint.MaxValue);
        Assert.False(IccProfile.TryParse(hugeSize, out _));
    }

    [Fact]
    public void BytesAfterTheProfile_AreNotPartOfIt()
    {
        var profile = Fixtures.Load(Folder, "srgb_v4.icc");
        var padded = new byte[profile.Length + 10];
        profile.CopyTo(padded, 0);

        Assert.True(IccProfile.TryParse(padded, out var parsed));
        Assert.Equal(profile, parsed.Data.ToArray());
    }

    [Fact]
    public void TagOutsideTheProfile_IsLeftOut_AndABadDateIsNull()
    {
        var profile = Fixtures.Load(Folder, "srgb_v4.icc");
        int descriptionEntry = 132;
        Assert.Equal("desc"u8.ToArray(), profile.AsSpan(descriptionEntry, 4).ToArray());
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(descriptionEntry + 4), (uint)profile.Length - 4);
        BinaryPrimitives.WriteUInt16BigEndian(profile.AsSpan(26), 13);

        Assert.True(IccProfile.TryParse(profile, out var parsed));

        Assert.DoesNotContain(parsed.Tags, t => t.Signature == "desc");
        Assert.Null(parsed.Description);
        Assert.Null(parsed.Created);
        Assert.Equal(IccWellKnownProfile.Srgb, parsed.WellKnown);
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public void MutatedProfile_NeverThrows(string file)
    {
        var original = Fixtures.Load(Folder, file);
        if (original.Length > 4096)
            original = original[..4096];
        BinaryPrimitives.WriteUInt32BigEndian(original, (uint)original.Length);
        var random = new Random(original.Length);

        for (int i = 0; i < 2000; i++)
        {
            var mutated = (byte[])original.Clone();
            int changes = 1 + random.Next(6);
            for (int c = 0; c < changes; c++)
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);

            if (!IccProfile.TryParse(mutated.AsSpan(0, random.Next(4) == 0 ? random.Next(mutated.Length) : mutated.Length), out var profile))
                continue;

            _ = profile.Description;
            _ = profile.Copyright;
            _ = profile.WellKnown;
            _ = profile.Created;
            _ = profile.ToString();
            foreach (var tag in profile.Tags)
                Assert.True(profile.TryGetTagData(tag.Signature, out _));
        }
    }

    private static TheoryData<string> With(string property)
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.TryGetProperty(property, out _))
                data.Add(file);
        }

        return data;
    }

    /// <summary>For each ICC segment of a JPEG: where its part number is, and where its profile bytes are.</summary>
    private static List<(int Number, int Data, int Length)> PartOffsets(byte[] jpeg)
    {
        var parts = new List<(int, int, int)>();
        int at = 0;
        while (true)
        {
            int found = jpeg.AsSpan(at).IndexOf("ICC_PROFILE\0"u8);
            if (found < 0)
                break;
            at += found;
            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at - 2));
            parts.Add((at + 12, at + 14, segmentLength - 2 - 14));
            at += 14;
        }

        return parts;
    }
}
