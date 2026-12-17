using System.Buffers.Binary;
using System.Text;

namespace TFM.Imaging.Tiff;

/// <summary>One directory entry: a tag, its type, how many values, and where they are.</summary>
/// <param name="Tag">The tag number.</param>
/// <param name="Type">The value type.</param>
/// <param name="Count">How many values.</param>
/// <param name="ValueOffset">Absolute offset of the first value within the TIFF data.</param>
internal readonly record struct IfdEntry(ushort Tag, TiffFieldType Type, long Count, long ValueOffset);

/// <summary>
/// Reads the image file directories of TIFF-structured data: a TIFF or BigTIFF file, or the EXIF
/// block inside a JPEG, PNG or WebP. Every offset is checked against the data before it is used,
/// and directory chains are followed with a guard against loops, because this structure comes
/// from untrusted files and is full of pointers.
/// </summary>
internal sealed class IfdReader
{
    /// <summary>More entries than any real directory carries; a bigger count means a corrupt file.</summary>
    private const int MaxEntriesPerDirectory = 4096;

    private readonly ReadOnlyMemory<byte> _data;

    private IfdReader(ReadOnlyMemory<byte> data, bool bigEndian, bool bigTiff, long firstDirectory)
    {
        _data = data;
        BigEndian = bigEndian;
        BigTiff = bigTiff;
        FirstDirectoryOffset = firstDirectory;
    }

    /// <summary>Whether multi-byte values are stored most significant byte first ("MM").</summary>
    public bool BigEndian { get; }

    /// <summary>Whether this is BigTIFF, with 64-bit offsets and counts.</summary>
    public bool BigTiff { get; }

    /// <summary>The offset of the first directory.</summary>
    public long FirstDirectoryOffset { get; }

    /// <summary>The TIFF-structured data.</summary>
    public ReadOnlySpan<byte> Data => _data.Span;

    /// <summary>Reads the 8 or 16 byte header, or returns <see langword="null"/> if it is not one.</summary>
    public static IfdReader? TryCreate(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (span.Length < 8)
            return null;

        bool bigEndian;
        if (span[0] == (byte)'I' && span[1] == (byte)'I')
            bigEndian = false;
        else if (span[0] == (byte)'M' && span[1] == (byte)'M')
            bigEndian = true;
        else
            return null;

        ushort magic = ReadUInt16(span[2..], bigEndian);
        if (magic == 42)
            return new IfdReader(data, bigEndian, bigTiff: false, ReadUInt32(span[4..], bigEndian));

        if (magic == 43 && span.Length >= 16 && ReadUInt16(span[4..], bigEndian) == 8 && ReadUInt16(span[6..], bigEndian) == 0)
        {
            ulong first = ReadUInt64(span[8..], bigEndian);
            return first > long.MaxValue ? null : new IfdReader(data, bigEndian, bigTiff: true, (long)first);
        }

        return null;
    }

    /// <summary>
    /// Reads the directory at <paramref name="offset"/>. Returns <see langword="false"/> when the
    /// directory itself does not fit in the data. Entries of an unknown type, or whose values
    /// would fall outside the data, are left out rather than failing the whole directory.
    /// </summary>
    public bool TryReadDirectory(long offset, List<IfdEntry> entries, out long nextDirectoryOffset)
    {
        entries.Clear();
        nextDirectoryOffset = 0;
        var span = Data;

        int countSize = BigTiff ? 8 : 2;
        int entrySize = BigTiff ? 20 : 12;
        int offsetSize = BigTiff ? 8 : 4;

        if (offset < 8 || offset > span.Length - countSize)
            return false;

        long count = BigTiff ? (long)Math.Min(ReadUInt64(span[(int)offset..], BigEndian), long.MaxValue) : ReadUInt16(span[(int)offset..], BigEndian);
        if (count > MaxEntriesPerDirectory)
            return false;

        long entriesStart = offset + countSize;
        long entriesEnd = entriesStart + count * entrySize;
        if (entriesEnd > span.Length)
            return false;

        for (long i = 0; i < count; i++)
        {
            var entry = span.Slice((int)(entriesStart + i * entrySize), entrySize);
            ushort tag = ReadUInt16(entry, BigEndian);
            var type = (TiffFieldType)ReadUInt16(entry[2..], BigEndian);
            int typeSize = SizeOf(type);
            if (typeSize == 0)
                continue;

            ulong rawCount = BigTiff ? ReadUInt64(entry[4..], BigEndian) : ReadUInt32(entry[4..], BigEndian);
            if (rawCount == 0 || rawCount > int.MaxValue / (ulong)typeSize)
                continue;

            long valueCount = (long)rawCount;
            long byteLength = valueCount * typeSize;
            long valueOffset;
            if (byteLength <= offsetSize)
            {
                valueOffset = entriesStart + i * entrySize + (BigTiff ? 12 : 8);
            }
            else
            {
                ulong pointer = BigTiff ? ReadUInt64(entry[12..], BigEndian) : ReadUInt32(entry[8..], BigEndian);
                if (pointer > (ulong)span.Length)
                    continue;
                valueOffset = (long)pointer;
            }

            if (valueOffset + byteLength > span.Length)
                continue;

            entries.Add(new IfdEntry(tag, type, valueCount, valueOffset));
        }

        if (entriesEnd + offsetSize <= span.Length)
        {
            ulong next = BigTiff ? ReadUInt64(span[(int)entriesEnd..], BigEndian) : ReadUInt32(span[(int)entriesEnd..], BigEndian);
            nextDirectoryOffset = next > long.MaxValue ? 0 : (long)next;
        }

        return true;
    }

    /// <summary>The raw bytes of an entry's values.</summary>
    public ReadOnlySpan<byte> GetBytes(in IfdEntry entry) =>
        Data.Slice((int)entry.ValueOffset, (int)(entry.Count * SizeOf(entry.Type)));

    /// <summary>
    /// Reads value <paramref name="index"/> of an integer entry (any unsigned or signed integer
    /// type) as a 64-bit integer. Returns <see langword="false"/> for a non-integer type.
    /// </summary>
    public bool TryGetInteger(in IfdEntry entry, long index, out long value)
    {
        value = 0;
        if ((ulong)index >= (ulong)entry.Count)
            return false;

        return TryDecodeInteger(Data[(int)(entry.ValueOffset + index * SizeOf(entry.Type))..], entry.Type, BigEndian, out value);
    }

    /// <summary>
    /// Decodes one integer value from the start of <paramref name="span"/>, which must hold at
    /// least <see cref="SizeOf"/> bytes. Returns <see langword="false"/> for a non-integer type.
    /// </summary>
    public static bool TryDecodeInteger(ReadOnlySpan<byte> span, TiffFieldType type, bool bigEndian, out long value)
    {
        value = 0;
        switch (type)
        {
            case TiffFieldType.Byte:
            case TiffFieldType.Undefined:
                value = span[0];
                return true;
            case TiffFieldType.SByte:
                value = (sbyte)span[0];
                return true;
            case TiffFieldType.Short:
                value = ReadUInt16(span, bigEndian);
                return true;
            case TiffFieldType.SShort:
                value = (short)ReadUInt16(span, bigEndian);
                return true;
            case TiffFieldType.Long:
            case TiffFieldType.Ifd:
                value = ReadUInt32(span, bigEndian);
                return true;
            case TiffFieldType.SLong:
                value = (int)ReadUInt32(span, bigEndian);
                return true;
            case TiffFieldType.Long8:
            case TiffFieldType.Ifd8:
                ulong unsigned = ReadUInt64(span, bigEndian);
                if (unsigned > long.MaxValue)
                    return false;
                value = (long)unsigned;
                return true;
            case TiffFieldType.SLong8:
                value = (long)ReadUInt64(span, bigEndian);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Reads value <paramref name="index"/> of any numeric entry as a double. A rational with a
    /// zero denominator reads as 0, which is how EXIF writers mark an unknown value.
    /// </summary>
    public bool TryGetDouble(in IfdEntry entry, long index, out double value)
    {
        value = 0;
        if ((ulong)index >= (ulong)entry.Count)
            return false;

        return TryDecodeDouble(Data[(int)(entry.ValueOffset + index * SizeOf(entry.Type))..], entry.Type, BigEndian, out value);
    }

    /// <summary>
    /// Decodes one numeric value from the start of <paramref name="span"/>, which must hold at
    /// least <see cref="SizeOf"/> bytes, as a double. Returns <see langword="false"/> for a type
    /// that is not a number.
    /// </summary>
    public static bool TryDecodeDouble(ReadOnlySpan<byte> span, TiffFieldType type, bool bigEndian, out double value)
    {
        value = 0;
        switch (type)
        {
            case TiffFieldType.Rational:
            {
                uint numerator = ReadUInt32(span, bigEndian);
                uint denominator = ReadUInt32(span[4..], bigEndian);
                value = denominator == 0 ? 0 : (double)numerator / denominator;
                return true;
            }
            case TiffFieldType.SRational:
            {
                int numerator = (int)ReadUInt32(span, bigEndian);
                int denominator = (int)ReadUInt32(span[4..], bigEndian);
                value = denominator == 0 ? 0 : (double)numerator / denominator;
                return true;
            }
            case TiffFieldType.Float:
                value = bigEndian ? BinaryPrimitives.ReadSingleBigEndian(span) : BinaryPrimitives.ReadSingleLittleEndian(span);
                return true;
            case TiffFieldType.Double:
                value = bigEndian ? BinaryPrimitives.ReadDoubleBigEndian(span) : BinaryPrimitives.ReadDoubleLittleEndian(span);
                return true;
            default:
                if (!TryDecodeInteger(span, type, bigEndian, out long integer))
                    return false;
                value = integer;
                return true;
        }
    }

    /// <summary>Reads an ASCII entry up to its first NUL.</summary>
    public string GetAscii(in IfdEntry entry)
    {
        var bytes = GetBytes(entry);
        int end = bytes.IndexOf((byte)0);
        if (end >= 0)
            bytes = bytes[..end];
        return Encoding.Latin1.GetString(bytes);
    }

    /// <summary>The size of one value of a type, or 0 for an unknown type.</summary>
    public static int SizeOf(TiffFieldType type) => type switch
    {
        TiffFieldType.Byte or TiffFieldType.Ascii or TiffFieldType.SByte or TiffFieldType.Undefined => 1,
        TiffFieldType.Short or TiffFieldType.SShort => 2,
        TiffFieldType.Long or TiffFieldType.SLong or TiffFieldType.Float or TiffFieldType.Ifd => 4,
        TiffFieldType.Rational or TiffFieldType.SRational or TiffFieldType.Double or
            TiffFieldType.Long8 or TiffFieldType.SLong8 or TiffFieldType.Ifd8 => 8,
        _ => 0
    };

    public static ushort ReadUInt16(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span);

    public static uint ReadUInt32(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span);

    public static ulong ReadUInt64(ReadOnlySpan<byte> span, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(span) : BinaryPrimitives.ReadUInt64LittleEndian(span);
}
