using System.Globalization;

namespace TFM.Imaging.Tests;

/// <summary>
/// IPTC against tests/fixtures/metadata: blocks of IIM datasets that generate_metadata.py lays out
/// by hand, alone and inside each wrapper a file keeps them in, so the datasets a reader must
/// report are the generator's inputs.
/// </summary>
public class IptcTests
{
    private const string Folder = "metadata";

    public static TheoryData<string> Blocks() => With("iptc", "iptc");

    public static TheoryData<string> Images() => With("iptcData", null);

    [Theory]
    [MemberData(nameof(Blocks))]
    public void Block_GivesItsDatasets_InItsCharacterSet(string file)
    {
        var bytes = Fixtures.Load(Folder, file);

        var iptc = IptcData.Read(bytes);

        Assert.NotNull(iptc);
        Assert.Equal(bytes, iptc.Data.ToArray());
        AssertMatches(Fixtures.Manifest(Folder)[file].GetProperty("iptc"), iptc);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void ImageDatasets_AreFoundInTheirWrapper(string file)
    {
        var entry = Fixtures.Manifest(Folder)[file];
        var bytes = Fixtures.Load(Folder, file);

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.NotNull(metadata.Iptc);
        Assert.Equal(
            Canonical.Sha256(Fixtures.Load(Folder, entry.GetProperty("iptcData").GetString()!)),
            Canonical.Sha256(metadata.Iptc.Data.Span));
        AssertMatches(entry.GetProperty("iptc"), metadata.Iptc);
        Assert.Contains("IPTC", metadata.ToString());

        Assert.Null(ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.All & ~MetadataKinds.Iptc }).Iptc);
        Assert.Null(ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 64 }).Iptc);
    }

    [Fact]
    public void DamagedDataset_EndsTheRead_WithWhatCameBefore()
    {
        var block = Fixtures.Load(Folder, "iptc_utf8.iim");
        var whole = IptcData.Read(block)!;

        // Cut inside the last dataset: it is dropped, the rest stay.
        var cut = IptcData.Read(block.AsSpan(0, block.Length - 3))!;
        Assert.Equal(whole.Count - 1, cut.Count);
        Assert.Equal("Harbour", cut.ObjectName);

        Assert.Null(IptcData.Read([]));
        Assert.Null(IptcData.Read([0x1C, 2, 5]));
        Assert.Null(IptcData.Read([0x00, 0x1C, 2, 5, 0, 1, 65]));

        // An extended length that claims more length bytes than the format allows.
        Assert.Null(IptcData.Read([0x1C, 2, 5, 0x80, 0x05, 0, 0, 0, 0, 1, 65]));
    }

    [Fact]
    public void BytesAfterTheLastDataset_ArePadding_NotData()
    {
        var block = Fixtures.Load(Folder, "iptc_utf8.iim");
        var padded = new byte[block.Length + 3];
        block.CopyTo(padded, 0);

        Assert.Equal(block, IptcData.Read(padded)!.Data.ToArray());
    }

    [Fact]
    public void DateWithoutATime_IsMidnight_AndABadDateIsNull()
    {
        // 2:55 alone, then 2:55 that is not a date.
        var dateOnly = IptcData.Read([0x1C, 2, 55, 0, 8, .. "20240309"u8])!;
        var notADate = IptcData.Read([0x1C, 2, 55, 0, 8, .. "20241399"u8])!;

        Assert.Equal(new DateTimeOffset(2024, 3, 9, 0, 0, 0, TimeSpan.Zero), dateOnly.DateCreated);
        Assert.Null(notADate.DateCreated);
        Assert.Null(dateOnly.Caption);
        Assert.Empty(dateOnly.Keywords);
    }

    [Theory]
    [InlineData("20240309", "174530+2359")]
    [InlineData("00010101", "000000+1000")]
    public void DateThatCannotBeHeld_IsNull_NotThrown(string date, string time)
    {
        byte[] block = [0x1C, 2, 55, 0, 8, .. System.Text.Encoding.ASCII.GetBytes(date), 0x1C, 2, 60, 0, 11, .. System.Text.Encoding.ASCII.GetBytes(time)];

        Assert.Null(IptcData.Read(block)!.DateCreated);
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public void MutatedBlock_NeverThrows(string file)
    {
        var original = Fixtures.Load(Folder, file);
        if (original.Length > 2048)
            original = original[..2048];
        var random = new Random(original.Length);

        for (int i = 0; i < 2000; i++)
        {
            var mutated = (byte[])original.Clone();
            int changes = 1 + random.Next(5);
            for (int c = 0; c < changes; c++)
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);

            var iptc = IptcData.Read(mutated.AsSpan(0, random.Next(3) == 0 ? random.Next(mutated.Length) : mutated.Length));
            if (iptc is null)
                continue;

            _ = iptc.DateCreated;
            _ = iptc.Keywords;
            foreach (var entry in iptc)
                _ = entry.ToString();
        }
    }

    private static void AssertMatches(JsonElement expected, IptcData iptc)
    {
        var want = expected.GetProperty("datasets").EnumerateArray()
            .Select(d => (d.GetProperty("record").GetByte(), d.GetProperty("dataSet").GetByte(), d.GetProperty("name").GetString()!, d.GetProperty("text").GetString()!))
            .ToList();
        Assert.Equal(want, iptc.Select(e => (e.Record, e.DataSet, e.Name, e.Text)));

        var summary = expected.GetProperty("summary");
        Assert.Equal(summary.GetProperty("objectName").GetString(), iptc.ObjectName);
        Assert.Equal(summary.GetProperty("headline").GetString(), iptc.Headline);
        Assert.Equal(summary.GetProperty("caption").GetString(), iptc.Caption);
        Assert.Equal(summary.GetProperty("keywords").EnumerateArray().Select(k => k.GetString()), iptc.Keywords);
        Assert.Equal(summary.GetProperty("bylines").EnumerateArray().Select(k => k.GetString()), iptc.Bylines);
        Assert.Equal(summary.GetProperty("copyrightNotice").GetString(), iptc.CopyrightNotice);
        Assert.Equal(summary.GetProperty("credit").GetString(), iptc.Credit);
        Assert.Equal(summary.GetProperty("city").GetString(), iptc.City);
        Assert.Equal(summary.GetProperty("country").GetString(), iptc.Country);

        var date = DateTimeOffset.Parse(summary.GetProperty("dateCreated").GetString()!, CultureInfo.InvariantCulture);
        Assert.Equal(date, iptc.DateCreated);
        Assert.Equal(date.Offset, iptc.DateCreated!.Value.Offset);
    }

    private static TheoryData<string> With(string property, string? outcome)
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.TryGetProperty(property, out _) && (outcome is null || entry.GetProperty("outcome").GetString() == outcome))
                data.Add(file);
        }

        return data;
    }
}
