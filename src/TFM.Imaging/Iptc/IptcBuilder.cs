using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TFM.Imaging;

/// <summary>
/// Builds IPTC-IIM metadata: from nothing, or from what a file carries with some of it changed or
/// removed. <see cref="Build"/> gives an <see cref="IptcData"/>, which an encoder can embed.
/// </summary>
/// <remarks>
/// The block is always written as UTF-8 and says so (dataset 1:90), with the record versions a
/// reader expects (1:0 and 2:0); those three are the builder's to write and cannot be set. Text
/// read from a Latin-1 block is converted. Datasets are written record by record, in the order
/// they were added within a record.
/// </remarks>
public sealed class IptcBuilder
{
    private static readonly byte[] Utf8Declaration = [0x1B, 0x25, 0x47];

    private readonly List<(byte Record, byte DataSet, byte[] Value)> _dataSets = [];

    /// <summary>An empty builder.</summary>
    public IptcBuilder()
    {
    }

    /// <summary>A builder holding every dataset of <paramref name="source"/>.</summary>
    public static IptcBuilder From(IptcData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var builder = new IptcBuilder();
        foreach (var entry in source)
        {
            if (IptcData.IsBinary(entry.Record, entry.DataSet))
                continue;

            // UTF-8 bytes go across as they are. Latin-1 text is converted where the dataset is
            // one known to hold text; an unnamed one may be binary, and keeps its bytes.
            bool convert = !source.IsUtf8 && entry.Name != UnnamedName(entry.Record, entry.DataSet);
            builder._dataSets.Add((entry.Record, entry.DataSet, convert ? Encoding.UTF8.GetBytes(entry.Text) : entry.Bytes.ToArray()));
        }

        return builder;
    }

    /// <summary>Sets a dataset to one text value, replacing every dataset with its record and number.</summary>
    public IptcBuilder Set(byte record, byte dataSet, string value)
    {
        Remove(record, dataSet);
        return Add(record, dataSet, value);
    }

    /// <summary>Adds a text value, keeping any already there: keywords and bylines are one dataset each.</summary>
    public IptcBuilder Add(byte record, byte dataSet, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return AddBytes(record, dataSet, Encoding.UTF8.GetBytes(value));
    }

    /// <summary>Adds a dataset of bytes, for the few that are not text.</summary>
    public IptcBuilder AddBytes(byte record, byte dataSet, ReadOnlySpan<byte> value)
    {
        if (record is 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(record), record, "IIM records are numbered 1 to 9.");
        if (IptcData.IsBinary(record, dataSet))
            throw new ArgumentException($"Dataset {record}:{dataSet} is written by the builder: the record versions and the character set.", nameof(dataSet));

        _dataSets.Add((record, dataSet, value.ToArray()));
        return this;
    }

    /// <summary>Removes every dataset with this record and number.</summary>
    public IptcBuilder Remove(byte record, byte dataSet)
    {
        _dataSets.RemoveAll(d => d.Record == record && d.DataSet == dataSet);
        return this;
    }

    /// <summary>Sets the keywords (2:25), one dataset each, replacing any there.</summary>
    public IptcBuilder SetKeywords(IEnumerable<string> keywords)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        Remove(2, 25);
        foreach (string keyword in keywords)
            Add(2, 25, keyword);
        return this;
    }

    /// <summary>The metadata as built so far. The builder can go on being used.</summary>
    public IptcData Build()
    {
        using var block = new MemoryStream();
        Write(block, 1, 0, [0, 4]);
        Write(block, 1, 90, Utf8Declaration);
        foreach (var (record, dataSet, value) in _dataSets.Where(d => d.Record == 1))
            Write(block, record, dataSet, value);

        Write(block, 2, 0, [0, 4]);
        foreach (var (record, dataSet, value) in _dataSets.Where(d => d.Record != 1).OrderBy(d => d.Record))
            Write(block, record, dataSet, value);

        return IptcData.Read(block.GetBuffer().AsSpan(0, (int)block.Length))!;
    }

    /// <summary>
    /// One dataset: the marker, the record and number, and the length in two bytes, or, from
    /// 32,768 bytes up, as a count of four with the length in four bytes after it.
    /// </summary>
    private static void Write(Stream block, byte record, byte dataSet, ReadOnlySpan<byte> value)
    {
        Span<byte> header = stackalloc byte[9];
        header[0] = 0x1C;
        header[1] = record;
        header[2] = dataSet;
        int headerLength = 5;
        if (value.Length < 0x8000)
        {
            BinaryPrimitives.WriteUInt16BigEndian(header[3..], (ushort)value.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(header[3..], 0x8004);
            BinaryPrimitives.WriteUInt32BigEndian(header[5..], (uint)value.Length);
            headerLength = 9;
        }

        block.Write(header[..headerLength]);
        block.Write(value);
    }

    private static string UnnamedName(byte record, byte dataSet) =>
        string.Create(CultureInfo.InvariantCulture, $"{record}:{dataSet}");
}
