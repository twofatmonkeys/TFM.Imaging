using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Text;
using TFM.Imaging.Internal;

namespace TFM.Imaging;

/// <summary>One IPTC dataset: a numbered field of a numbered record, and its value.</summary>
public sealed class IptcEntry
{
    internal IptcEntry(byte record, byte dataSet, string name, byte[] bytes, string text)
    {
        Record = record;
        DataSet = dataSet;
        Name = name;
        Bytes = bytes;
        Text = text;
    }

    /// <summary>The record: 1 is the envelope, 2 the application record that holds the editorial fields.</summary>
    public byte Record { get; }

    /// <summary>The dataset number within the record, for example 120 for the caption.</summary>
    public byte DataSet { get; }

    /// <summary>The dataset's name, for example "Caption" or "Keywords"; "2:231" style for one this library does not name.</summary>
    public string Name { get; }

    /// <summary>The value as stored.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>
    /// The value as text, in the character set the block declares (see <see cref="IptcData"/>).
    /// The few binary datasets read as what they mean: a version as its number, the character
    /// set as its name.
    /// </summary>
    public string Text { get; }

    public override string ToString() => $"{Name} = {Text}";
}

/// <summary>
/// The IPTC-IIM metadata of an image: the editorial fields news and stock photography have used
/// since before XMP, kept by most software beside their XMP equivalents.
/// </summary>
/// <remarks>
/// IIM text has no fixed character set. A block that declares UTF-8 (dataset 1:90) is read as
/// UTF-8. One that declares nothing is read as UTF-8 when all of its text is valid UTF-8, which
/// is what current software writes, and as Latin-1 otherwise.
/// </remarks>
public sealed class IptcData : IReadOnlyList<IptcEntry>
{
    /// <summary>More datasets than any real block has; a bigger count means a damaged one.</summary>
    private const int MaxEntries = 10_000;

    private readonly IptcEntry[] _entries;
    private readonly byte[] _data;

    private IptcData(IptcEntry[] entries, byte[] data, bool isUtf8)
    {
        _entries = entries;
        _data = data;
        IsUtf8 = isUtf8;
    }

    /// <summary>Whether the block's text was read as UTF-8, as opposed to Latin-1.</summary>
    internal bool IsUtf8 { get; }

    /// <summary>
    /// Reads a block of IIM datasets, copying it. Returns <see langword="null"/> when it holds no
    /// readable dataset. A damaged dataset ends the read with what came before it.
    /// </summary>
    public static IptcData? Read(ReadOnlySpan<byte> block)
    {
        var raw = new List<(byte Record, byte DataSet, int Start, int Length)>();
        int pos = 0;
        while (pos + 5 <= block.Length && block[pos] == 0x1C && raw.Count < MaxEntries)
        {
            byte record = block[pos + 1];
            byte dataSet = block[pos + 2];
            int length = BinaryPrimitives.ReadUInt16BigEndian(block[(pos + 3)..]);
            pos += 5;

            // The top bit set means the 15 bits below give how many bytes the real length takes.
            if ((length & 0x8000) != 0)
            {
                int lengthBytes = length & 0x7FFF;
                if (lengthBytes is 0 or > 4 || pos + lengthBytes > block.Length)
                    break;
                long extended = 0;
                for (int i = 0; i < lengthBytes; i++)
                    extended = extended << 8 | block[pos + i];
                pos += lengthBytes;
                if (extended > int.MaxValue)
                    break;
                length = (int)extended;
            }

            if (length > block.Length - pos)
                break;

            raw.Add((record, dataSet, pos, length));
            pos += length;
        }

        if (raw.Count == 0)
            return null;

        var encoding = EncodingOf(block, raw);
        var entries = new IptcEntry[raw.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var (record, dataSet, start, length) = raw[i];
            var value = block.Slice(start, length);
            entries[i] = new IptcEntry(record, dataSet, NameOf(record, dataSet), value.ToArray(), TextOf(record, dataSet, value, encoding));
        }

        return new IptcData(entries, block[..pos].ToArray(), ReferenceEquals(encoding, Encoding.UTF8));
    }

    /// <summary>The datasets as stored, to carry to another file.</summary>
    public ReadOnlyMemory<byte> Data => _data;

    public int Count => _entries.Length;

    public IptcEntry this[int index] => _entries[index];

    /// <summary>The first dataset with this record and number, or <see langword="null"/>.</summary>
    public IptcEntry? Find(byte record, byte dataSet)
    {
        foreach (var entry in _entries)
        {
            if (entry.DataSet == dataSet && entry.Record == record)
                return entry;
        }

        return null;
    }

    /// <summary>The text of every dataset with this record and number: some, such as keywords, repeat.</summary>
    public IReadOnlyList<string> FindAll(byte record, byte dataSet)
    {
        List<string>? found = null;
        foreach (var entry in _entries)
        {
            if (entry.DataSet == dataSet && entry.Record == record)
                (found ??= []).Add(entry.Text);
        }

        return found ?? (IReadOnlyList<string>)[];
    }

    /// <summary>2:05, the short title of the image.</summary>
    public string? ObjectName => Find(2, 5)?.Text;

    /// <summary>2:105, a headline.</summary>
    public string? Headline => Find(2, 105)?.Text;

    /// <summary>2:120, the caption or description.</summary>
    public string? Caption => Find(2, 120)?.Text;

    /// <summary>2:25, the keywords, one dataset each.</summary>
    public IReadOnlyList<string> Keywords => FindAll(2, 25);

    /// <summary>2:80, who made the image; it may repeat.</summary>
    public IReadOnlyList<string> Bylines => FindAll(2, 80);

    /// <summary>2:116, the copyright notice.</summary>
    public string? CopyrightNotice => Find(2, 116)?.Text;

    /// <summary>2:110, the credit line.</summary>
    public string? Credit => Find(2, 110)?.Text;

    /// <summary>2:90, the city.</summary>
    public string? City => Find(2, 90)?.Text;

    /// <summary>2:101, the country's name.</summary>
    public string? Country => Find(2, 101)?.Text;

    /// <summary>
    /// When the image's content was created: 2:55 (CCYYMMDD) with 2:60 (HHMMSS and an offset from
    /// UTC) when it is there. Without a time it is midnight; without an offset, offset zero,
    /// meaning unknown. <see langword="null"/> when the date is missing or not a date.
    /// </summary>
    public DateTimeOffset? DateCreated
    {
        get
        {
            var date = Find(2, 55)?.Text;
            if (date is null ||
                !DateTime.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return null;
            }

            var offset = TimeSpan.Zero;
            var time = Find(2, 60)?.Text;
            if (time is { Length: >= 6 } &&
                TimeSpan.TryParseExact(time[..6], "hhmmss", CultureInfo.InvariantCulture, out var timeOfDay))
            {
                day += timeOfDay;
                if (time.Length == 11 && time[6] is '+' or '-' &&
                    TimeSpan.TryParseExact(time[7..], "hhmm", CultureInfo.InvariantCulture, out var parsed))
                {
                    offset = time[6] == '-' ? -parsed : parsed;
                }
            }

            return MetadataDates.Create(day, offset);
        }
    }

    public IEnumerator<IptcEntry> GetEnumerator() => ((IEnumerable<IptcEntry>)_entries).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _entries.GetEnumerator();

    public override string ToString() => $"{Count} IPTC datasets";

    /// <summary>
    /// UTF-8 when dataset 1:90 holds its escape sequence (ESC % G), or when nothing is declared
    /// and every text value is valid UTF-8; otherwise Latin-1, which maps every byte to a character.
    /// </summary>
    private static Encoding EncodingOf(ReadOnlySpan<byte> block, List<(byte Record, byte DataSet, int Start, int Length)> raw)
    {
        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        bool declared = false;
        foreach (var (record, dataSet, start, length) in raw)
        {
            if (record == 1 && dataSet == 90)
            {
                declared = true;
                if (block.Slice(start, length).SequenceEqual<byte>([0x1B, 0x25, 0x47]))
                    return Encoding.UTF8;
            }
        }

        if (declared)
            return Encoding.Latin1;

        foreach (var (record, dataSet, start, length) in raw)
        {
            if (IsBinary(record, dataSet))
                continue;

            try
            {
                strict.GetCharCount(block.Slice(start, length));
            }
            catch (DecoderFallbackException)
            {
                return Encoding.Latin1;
            }
        }

        return Encoding.UTF8;
    }

    internal static bool IsBinary(byte record, byte dataSet) => (record, dataSet) is (1, 0) or (1, 90) or (2, 0);

    private static string TextOf(byte record, byte dataSet, ReadOnlySpan<byte> value, Encoding encoding)
    {
        if (dataSet == 0 && record is 1 or 2 && value.Length == 2)
            return BinaryPrimitives.ReadUInt16BigEndian(value).ToString(CultureInfo.InvariantCulture);
        if (record == 1 && dataSet == 90)
            return value.SequenceEqual<byte>([0x1B, 0x25, 0x47]) ? "UTF-8" : Convert.ToHexString(value);
        return encoding.GetString(value);
    }

    /// <summary>The names of the datasets of IIM version 4, envelope and application records.</summary>
    internal static string NameOf(byte record, byte dataSet) => (record, dataSet) switch
    {
        (1, 0) => "EnvelopeRecordVersion",
        (1, 5) => "Destination",
        (1, 20) => "FileFormat",
        (1, 22) => "FileFormatVersion",
        (1, 30) => "ServiceIdentifier",
        (1, 40) => "EnvelopeNumber",
        (1, 50) => "ProductId",
        (1, 60) => "EnvelopePriority",
        (1, 70) => "DateSent",
        (1, 80) => "TimeSent",
        (1, 90) => "CodedCharacterSet",
        (1, 100) => "UniqueObjectName",
        (2, 0) => "ApplicationRecordVersion",
        (2, 3) => "ObjectTypeReference",
        (2, 4) => "ObjectAttributeReference",
        (2, 5) => "ObjectName",
        (2, 7) => "EditStatus",
        (2, 8) => "EditorialUpdate",
        (2, 10) => "Urgency",
        (2, 12) => "SubjectReference",
        (2, 15) => "Category",
        (2, 20) => "SupplementalCategories",
        (2, 22) => "FixtureIdentifier",
        (2, 25) => "Keywords",
        (2, 26) => "ContentLocationCode",
        (2, 27) => "ContentLocationName",
        (2, 30) => "ReleaseDate",
        (2, 35) => "ReleaseTime",
        (2, 37) => "ExpirationDate",
        (2, 38) => "ExpirationTime",
        (2, 40) => "SpecialInstructions",
        (2, 42) => "ActionAdvised",
        (2, 45) => "ReferenceService",
        (2, 47) => "ReferenceDate",
        (2, 50) => "ReferenceNumber",
        (2, 55) => "DateCreated",
        (2, 60) => "TimeCreated",
        (2, 62) => "DigitalCreationDate",
        (2, 63) => "DigitalCreationTime",
        (2, 65) => "OriginatingProgram",
        (2, 70) => "ProgramVersion",
        (2, 75) => "ObjectCycle",
        (2, 80) => "Byline",
        (2, 85) => "BylineTitle",
        (2, 90) => "City",
        (2, 92) => "Sublocation",
        (2, 95) => "ProvinceState",
        (2, 100) => "CountryCode",
        (2, 101) => "Country",
        (2, 103) => "OriginalTransmissionReference",
        (2, 105) => "Headline",
        (2, 110) => "Credit",
        (2, 115) => "Source",
        (2, 116) => "CopyrightNotice",
        (2, 118) => "Contact",
        (2, 120) => "Caption",
        (2, 122) => "CaptionWriter",
        (2, 130) => "ImageType",
        (2, 131) => "ImageOrientation",
        (2, 135) => "LanguageIdentifier",
        _ => string.Create(CultureInfo.InvariantCulture, $"{record}:{dataSet}")
    };
}
