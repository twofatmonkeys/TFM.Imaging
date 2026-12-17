using System.Buffers.Binary;
using TFM.Imaging.Tiff;

namespace TFM.Imaging.Exif;

/// <summary>
/// Lays out an EXIF block: a TIFF header, the primary directory, the EXIF, interoperability and
/// GPS sub-directories it points to, and the thumbnail's directory with its JPEG (TIFF 6.0
/// section 2; EXIF 3.0 section 4.6).
/// </summary>
/// <remarks>
/// <para>
/// Each directory is followed by the values of its entries that do not fit in four bytes, at
/// even offsets, in tag order, which is how cameras lay a block out too. The pointers between
/// directories and to the thumbnail are worked out here, never taken from the entries: a pointer
/// read from another block would point nowhere.
/// </para>
/// <para>
/// A maker note is the exception to "values go wherever they fit". Makers address data inside
/// theirs by offsets from the start of the block, so one that moves stops making sense to the
/// maker's software. Padding is put before it to bring it back to the offset it was read at
/// whenever what is laid out before it is no longer than it was, which is so when a block is
/// written back unchanged or with entries removed or changed in place. When what precedes it has
/// grown, it moves, as it does with every tool that does not decode maker notes.
/// </para>
/// </remarks>
internal static class ExifWriter
{
    private const ushort ExifPointerTag = 0x8769;
    private const ushort GpsPointerTag = 0x8825;
    private const ushort InteropPointerTag = 0xA005;
    private const ushort CompressionTag = 0x0103;
    private const ushort ThumbnailOffsetTag = 0x0201;
    private const ushort ThumbnailLengthTag = 0x0202;
    private const ushort MakerNoteTag = 0x927C;

    /// <summary>The most padding worth spending to keep a maker note where it was.</summary>
    private const int MaxMakerNotePadding = 1 << 16;

    public static byte[] Write(ExifData exif)
    {
        bool bigEndian = exif.IsBigEndian;
        var thumbnail = exif.Thumbnail.Span;

        var primary = new Ifd();
        var exifDirectory = new Ifd();
        var gps = new Ifd();
        var interop = new Ifd();
        var thumb = new Ifd();

        foreach (var entry in exif)
            Add(entry);
        foreach (var entry in exif.Unnamed)
            Add(entry);

        void Add(ExifEntry entry)
        {
            if (entry.WritableBytes is not { Length: > 0 } bytes || ExifReader.IsPointer(entry.Tag, entry.Directory) ||
                (exif.IsFromTiffFile && entry.Directory == ExifDirectory.Primary && IsImageStructure(entry.Tag)))
            {
                return;
            }

            var directory = entry.Directory switch
            {
                ExifDirectory.Primary => primary,
                ExifDirectory.Exif => exifDirectory,
                ExifDirectory.Gps => gps,
                ExifDirectory.Interop => interop,
                _ => thumb
            };

            directory.Items.Add(new Item(entry.Tag, entry.Type, InOrder(bytes, entry.Type, entry.IsBigEndian, bigEndian),
                entry.Tag == MakerNoteTag && entry.Directory == ExifDirectory.Exif ? entry.ValueOffset : -1));
        }

        // The thumbnail's directory describes the thumbnail: without one it is not written.
        bool hasThumbnail = !thumbnail.IsEmpty;
        if (!hasThumbnail)
            thumb.Items.Clear();

        bool hasInterop = interop.Items.Count > 0;
        bool hasGps = gps.Items.Count > 0;
        bool hasExif = exifDirectory.Items.Count > 0 || hasInterop;

        // Pointers go in as entries with a placeholder, so that the sizes below count them.
        if (hasExif)
            primary.Items.Add(Pointer(ExifPointerTag));
        if (hasGps)
            primary.Items.Add(Pointer(GpsPointerTag));
        if (hasInterop)
            exifDirectory.Items.Add(Pointer(InteropPointerTag));
        if (hasThumbnail)
        {
            // Compression 6 is what says the thumbnail is a JPEG.
            if (!thumb.Items.Exists(i => i.Tag == CompressionTag))
                thumb.Items.Add(new Item(CompressionTag, TiffFieldType.Short, bigEndian ? [0, 6] : [6, 0], -1));
            thumb.Items.Add(Pointer(ThumbnailOffsetTag));
            thumb.Items.Add(Pointer(ThumbnailLengthTag));
        }

        int position = 8;
        position = primary.Place(position);
        if (hasExif)
            position = exifDirectory.Place(position);
        if (hasInterop)
            position = interop.Place(position);
        if (hasGps)
            position = gps.Place(position);
        if (hasThumbnail)
            position = thumb.Place(position);
        int thumbnailOffset = position;

        var block = new byte[position + thumbnail.Length];
        (bigEndian ? "MM"u8 : "II"u8).CopyTo(block);
        WriteUInt16(block.AsSpan(2), 42, bigEndian);
        WriteUInt32(block.AsSpan(4), 8, bigEndian);

        primary.SetPointer(ExifPointerTag, exifDirectory.Offset, bigEndian);
        primary.SetPointer(GpsPointerTag, gps.Offset, bigEndian);
        exifDirectory.SetPointer(InteropPointerTag, interop.Offset, bigEndian);
        thumb.SetPointer(ThumbnailOffsetTag, thumbnailOffset, bigEndian);
        thumb.SetPointer(ThumbnailLengthTag, thumbnail.Length, bigEndian);

        primary.WriteTo(block, hasThumbnail ? thumb.Offset : 0, bigEndian);
        if (hasExif)
            exifDirectory.WriteTo(block, 0, bigEndian);
        if (hasInterop)
            interop.WriteTo(block, 0, bigEndian);
        if (hasGps)
            gps.WriteTo(block, 0, bigEndian);
        if (hasThumbnail)
            thumb.WriteTo(block, 0, bigEndian);
        thumbnail.CopyTo(block.AsSpan(thumbnailOffset));
        return block;
    }

    private static Item Pointer(ushort tag) => new(tag, TiffFieldType.Long, new byte[4], -1);

    /// <summary>
    /// The value's bytes in the block's byte order. Numbers are reversed element by element when
    /// the entry came from a block of the other order; bytes, text and undefined data, whose
    /// inner layout is not known, are left as they are.
    /// </summary>
    private static byte[] InOrder(byte[] bytes, TiffFieldType type, bool isBigEndian, bool wantBigEndian)
    {
        int unit = type switch
        {
            TiffFieldType.Rational or TiffFieldType.SRational => 4,
            TiffFieldType.Byte or TiffFieldType.SByte or TiffFieldType.Ascii or TiffFieldType.Undefined => 1,
            _ => IfdReader.SizeOf(type)
        };
        if (isBigEndian == wantBigEndian || unit <= 1)
            return bytes;

        var reordered = (byte[])bytes.Clone();
        for (int at = 0; at + unit <= reordered.Length; at += unit)
            reordered.AsSpan(at, unit).Reverse();
        return reordered;
    }

    /// <summary>
    /// The tags of a TIFF file's directory that say how its pixels are stored, or that hold other
    /// metadata blocks: none belongs in an EXIF block describing some other file's pixels.
    /// </summary>
    private static bool IsImageStructure(ushort tag) => tag is
        0x00FE or 0x00FF or 0x0100 or 0x0101 or 0x0102 or 0x0103 or 0x0106 or 0x0107 or 0x010A or
        0x0111 or 0x0115 or 0x0116 or 0x0117 or 0x0118 or 0x0119 or 0x011C or 0x0120 or 0x0121 or
        0x0122 or 0x0123 or 0x0124 or 0x0125 or 0x012D or 0x013D or 0x0140 or 0x0141 or
        0x0142 or 0x0143 or 0x0144 or 0x0145 or 0x014A or 0x014C or 0x014E or 0x0150 or 0x0152 or 0x0153 or
        0x0154 or 0x0155 or 0x015B or (>= 0x0200 and <= 0x0209) or 0x0211 or 0x0212 or 0x0214 or
        0x02BC or 0x83BB or 0x8649 or 0x8773;

    private static void WriteUInt16(Span<byte> target, int value, bool bigEndian)
    {
        if (bigEndian)
            BinaryPrimitives.WriteUInt16BigEndian(target, (ushort)value);
        else
            BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)value);
    }

    private static void WriteUInt32(Span<byte> target, long value, bool bigEndian)
    {
        if (bigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(target, (uint)value);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)value);
    }

    /// <summary>One entry to write: its value already in the block's byte order.</summary>
    private readonly record struct Item(ushort Tag, TiffFieldType Type, byte[] Value, long OriginalOffset)
    {
        public int Count => Value.Length / Math.Max(1, IfdReader.SizeOf(Type));

        public bool IsInline => Value.Length <= 4;
    }

    private sealed class Ifd
    {
        private int _areaStart;
        private int _makerNotePadding;

        public List<Item> Items { get; } = [];

        public int Offset { get; private set; }

        /// <summary>Sorts the entries, fixes where the directory and its values go, and returns where they end.</summary>
        public int Place(int offset)
        {
            Items.Sort(static (a, b) => a.Tag.CompareTo(b.Tag));
            Offset = offset;
            _areaStart = offset + 2 + 12 * Items.Count + 4;

            int position = _areaStart;
            foreach (var item in Items)
            {
                if (item.IsInline)
                    continue;

                // The maker note goes back where it was, when what is before it leaves room.
                if (item.OriginalOffset >= position && item.OriginalOffset - position <= MaxMakerNotePadding)
                {
                    _makerNotePadding = (int)(item.OriginalOffset - position);
                    position += _makerNotePadding;
                }

                position += item.Value.Length;
                position += position & 1;
            }

            return position;
        }

        public void SetPointer(ushort tag, int value, bool bigEndian)
        {
            foreach (var item in Items)
            {
                if (item.Tag == tag && item.OriginalOffset < 0 && item.Type == TiffFieldType.Long && item.Value.Length == 4)
                    WriteUInt32(item.Value, value, bigEndian);
            }
        }

        public void WriteTo(byte[] block, int nextDirectory, bool bigEndian)
        {
            var span = block.AsSpan();
            WriteUInt16(span[Offset..], Items.Count, bigEndian);

            int entryAt = Offset + 2;
            int valueAt = _areaStart;
            foreach (var item in Items)
            {
                WriteUInt16(span[entryAt..], item.Tag, bigEndian);
                WriteUInt16(span[(entryAt + 2)..], (int)item.Type, bigEndian);
                WriteUInt32(span[(entryAt + 4)..], item.Count, bigEndian);

                if (item.IsInline)
                {
                    item.Value.CopyTo(span[(entryAt + 8)..]);
                }
                else
                {
                    if (item.OriginalOffset >= 0)
                        valueAt += _makerNotePadding;
                    WriteUInt32(span[(entryAt + 8)..], valueAt, bigEndian);
                    item.Value.CopyTo(span[valueAt..]);
                    valueAt += item.Value.Length;
                    valueAt += valueAt & 1;
                }

                entryAt += 12;
            }

            WriteUInt32(span[entryAt..], nextDirectory, bigEndian);
        }
    }
}
