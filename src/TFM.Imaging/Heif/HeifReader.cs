using System.Buffers.Binary;
using System.Text;
using TFM.Imaging.Metadata;

namespace TFM.Imaging.Heif;

/// <summary>What a HEIF container says about its primary image, and where its metadata lies.</summary>
internal readonly record struct HeifFile(
    int Width,
    int Height,
    ImageOrientation Orientation,
    ReadOnlyMemory<byte> Exif,
    ReadOnlyMemory<byte> Xmp,
    ReadOnlyMemory<byte> Icc);

/// <summary>
/// Reads the container of a HEIC or AVIF file: the ISO base media file format boxes
/// (ISO/IEC 14496-12) as the image file format uses them (ISO/IEC 23008-12, HEIF). Only the
/// container is read: the size, orientation and colour profile of the primary image, and the EXIF
/// and XMP items. The coded pictures (HEVC, AV1) are not decoded.
/// </summary>
/// <remarks>
/// <para>
/// A HEIF file is a <c>meta</c> box describing items. <c>pitm</c> names the primary item;
/// <c>iinf</c> lists each item's type ("Exif", or "mime" with a content type for XMP);
/// <c>iloc</c> says where each item's bytes are, in the file or in the <c>idat</c> box;
/// <c>iprp</c> holds properties (<c>ipco</c>) and which items they apply to (<c>ipma</c>):
/// <c>ispe</c> the size, <c>colr</c> the colour profile, <c>irot</c> and <c>imir</c> the turn and
/// mirror a viewer must apply.
/// </para>
/// <para>
/// Orientation comes from <c>irot</c> and <c>imir</c>, applied in the order they are associated,
/// never from the EXIF item: HEIF says a reader must ignore the EXIF orientation, and phones
/// write both, so honouring EXIF as well would turn the picture twice.
/// </para>
/// <para>
/// Every size, count and offset is checked against the data before it is used. A file whose
/// boxes cannot be walked, or that has no primary item with a size, is corrupt; a metadata item
/// that points outside the file is left out.
/// </para>
/// </remarks>
internal static class HeifReader
{
    private const uint Ftyp = 'f' << 24 | 't' << 16 | 'y' << 8 | 'p';
    private const uint Meta = 'm' << 24 | 'e' << 16 | 't' << 8 | 'a';
    private const uint Pitm = 'p' << 24 | 'i' << 16 | 't' << 8 | 'm';
    private const uint Iinf = 'i' << 24 | 'i' << 16 | 'n' << 8 | 'f';
    private const uint Infe = 'i' << 24 | 'n' << 16 | 'f' << 8 | 'e';
    private const uint Iloc = 'i' << 24 | 'l' << 16 | 'o' << 8 | 'c';
    private const uint Iprp = 'i' << 24 | 'p' << 16 | 'r' << 8 | 'p';
    private const uint Ipco = 'i' << 24 | 'p' << 16 | 'c' << 8 | 'o';
    private const uint Ipma = 'i' << 24 | 'p' << 16 | 'm' << 8 | 'a';
    private const uint Idat = 'i' << 24 | 'd' << 16 | 'a' << 8 | 't';
    private const uint Ispe = 'i' << 24 | 's' << 16 | 'p' << 8 | 'e';
    private const uint Colr = 'c' << 24 | 'o' << 16 | 'l' << 8 | 'r';
    private const uint Irot = 'i' << 24 | 'r' << 16 | 'o' << 8 | 't';
    private const uint Imir = 'i' << 24 | 'm' << 16 | 'i' << 8 | 'r';
    private const uint ExifType = 'E' << 24 | 'x' << 16 | 'i' << 8 | 'f';
    private const uint MimeType = 'm' << 24 | 'i' << 16 | 'm' << 8 | 'e';

    /// <summary>More items or properties than any image file has; beyond it the file is refused.</summary>
    private const int MaxEntries = 65_536;

    /// <summary>
    /// Whether the data starts as a HEIF file does, and which kind: AVIF when any of its brands
    /// says so, else HEIF when one is a HEIF brand. Other files of the same family (MP4, MOV) are
    /// not images and give <see cref="ImageFormat.Unknown"/>.
    /// </summary>
    public static ImageFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(data[4..]) != Ftyp)
            return ImageFormat.Unknown;

        uint size = BinaryPrimitives.ReadUInt32BigEndian(data);
        int end = size >= 16 && size <= (uint)data.Length ? (int)size : Math.Min(data.Length, 16);

        // The major brand, then (after a four byte version) the compatible brands.
        var format = ImageFormat.Unknown;
        for (int at = 8; at + 4 <= end; at += at == 8 ? 8 : 4)
        {
            var brand = data.Slice(at, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8))
                return ImageFormat.Avif;
            if (IsHeifBrand(brand))
                format = ImageFormat.Heif;
        }

        return format;
    }

    /// <summary>The primary image's size and orientation, and where the metadata items and the profile are.</summary>
    /// <exception cref="ImagingException">The boxes cannot be walked, or there is no primary image with a size.</exception>
    public static HeifFile Read(ReadOnlyMemory<byte> data, ImageFormat format, MetadataKinds kinds = MetadataKinds.None, int maxBlockBytes = int.MaxValue)
    {
        var span = data.Span;
        int pos = 0;
        while (TryReadBox(span, ref pos, span.Length, out uint type, out int start, out int end))
        {
            if (type == Meta)
                return ReadMeta(data, start, end, format, kinds, maxBlockBytes);
        }

        throw Corrupt(format, "The file has no meta box that fits in the data.");
    }

    /// <summary>The metadata blocks, for <see cref="ImageDecoder.ReadMetadata"/>.</summary>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, ImageFormat format, MetadataReadOptions options)
    {
        var file = Read(data, format, options.Kinds, options.MaxBlockBytes);
        return new MetadataBlocks { Exif = file.Exif, Xmp = file.Xmp, Icc = file.Icc };
    }

    private static HeifFile ReadMeta(ReadOnlyMemory<byte> data, int start, int end, ImageFormat format, MetadataKinds kinds, int maxBlockBytes)
    {
        var span = data.Span;

        // meta is a full box: a version and flags come before its children.
        int pos = start + 4;
        if (pos > end)
            throw Corrupt(format, "The meta box is truncated.");

        (int Start, int End) pitm = default, iinf = default, iloc = default, ipco = default, ipma = default, idat = default;
        while (TryReadBox(span, ref pos, end, out uint type, out int bodyStart, out int bodyEnd))
        {
            switch (type)
            {
                case Pitm: pitm = (bodyStart, bodyEnd); break;
                case Iinf: iinf = (bodyStart, bodyEnd); break;
                case Iloc: iloc = (bodyStart, bodyEnd); break;
                case Idat: idat = (bodyStart, bodyEnd); break;
                case Iprp:
                    int inner = bodyStart;
                    while (TryReadBox(span, ref inner, bodyEnd, out uint propertyType, out int innerStart, out int innerEnd))
                    {
                        if (propertyType == Ipco)
                            ipco = (innerStart, innerEnd);
                        else if (propertyType == Ipma && ipma.End == 0)
                            ipma = (innerStart, innerEnd);
                    }

                    break;
            }
        }

        if (pitm.End == 0)
            throw Corrupt(format, "The file names no primary item.");

        var cursor = new Cursor(span[pitm.Start..pitm.End]);
        byte pitmVersion = cursor.U8();
        cursor.Skip(3);
        uint primary = pitmVersion == 0 ? cursor.U16() : cursor.U32();
        if (cursor.Failed)
            throw Corrupt(format, "The primary item box is truncated.");

        // The properties of the primary item, in the order they are associated: that is the
        // order transformations apply in.
        int width = 0, height = 0;
        var orientation = new Transform(1, 0, 0, 1);
        ReadOnlyMemory<byte> icc = default;
        foreach (int index in PropertiesOf(span, ipma, primary, format))
        {
            if (!TryGetProperty(span, ipco, index, out uint type, out int bodyStart, out int bodyEnd))
                continue;

            var body = span[bodyStart..bodyEnd];
            switch (type)
            {
                case Ispe when body.Length >= 12 && width == 0:
                    uint w = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                    uint h = BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
                    if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue)
                        throw Corrupt(format, $"The image size {w} x {h} is not valid.");
                    (width, height) = ((int)w, (int)h);
                    break;

                // A turn of 90 degrees anticlockwise, 0 to 3 times.
                case Irot when body.Length >= 1:
                    for (int i = 0; i < (body[0] & 3); i++)
                        orientation = orientation.Then(new Transform(0, 1, -1, 0));
                    break;

                // Axis 0 exchanges top and bottom; axis 1 exchanges left and right.
                case Imir when body.Length >= 1:
                    orientation = orientation.Then((body[0] & 1) == 0 ? new Transform(1, 0, 0, -1) : new Transform(-1, 0, 0, 1));
                    break;

                // An embedded profile is "prof" (unrestricted) or "rICC" (restricted); "nclx" is
                // a set of code points, not a profile.
                case Colr when body.Length > 4 && icc.IsEmpty && MetadataBlocks.WantsIcc(kinds):
                    if ((body.StartsWith("prof"u8) || body.StartsWith("rICC"u8)) && body.Length - 4 <= maxBlockBytes)
                        icc = data.Slice(bodyStart + 4, body.Length - 4);
                    break;
            }
        }

        if (width == 0)
            throw Corrupt(format, "The primary item has no size.");

        ReadOnlyMemory<byte> exif = default, xmp = default;
        bool wantsExif = MetadataBlocks.WantsExif(kinds), wantsXmp = MetadataBlocks.WantsXmp(kinds);
        if (wantsExif || wantsXmp)
        {
            FindMetadataItems(span, iinf, out uint exifItem, out uint xmpItem);
            if (wantsExif && exifItem != 0)
                exif = TiffOf(ItemData(data, iloc, idat, exifItem, maxBlockBytes));
            if (wantsXmp && xmpItem != 0)
                xmp = ItemData(data, iloc, idat, xmpItem, maxBlockBytes);
        }

        return new HeifFile(width, height, orientation.ToOrientation(), exif, xmp, icc);
    }

    /// <summary>
    /// An Exif item is a four byte offset and then the data; the TIFF header is that many bytes
    /// further on, after whatever "Exif\0\0" style prefix the writer left.
    /// </summary>
    private static ReadOnlyMemory<byte> TiffOf(ReadOnlyMemory<byte> item)
    {
        if (item.Length < 4)
            return default;

        uint offset = BinaryPrimitives.ReadUInt32BigEndian(item.Span);
        return offset <= (uint)(item.Length - 4) ? item[(4 + (int)offset)..] : default;
    }

    /// <summary>The first "Exif" item and the first XMP item ("mime" with the RDF content type), 0 when there is none.</summary>
    private static void FindMetadataItems(ReadOnlySpan<byte> span, (int Start, int End) iinf, out uint exifItem, out uint xmpItem)
    {
        exifItem = xmpItem = 0;
        if (iinf.End == 0)
            return;

        var cursor = new Cursor(span[iinf.Start..iinf.End]);
        byte version = cursor.U8();
        cursor.Skip(3);
        uint count = version == 0 ? cursor.U16() : cursor.U32();
        if (cursor.Failed)
            return;

        int pos = iinf.Start + cursor.Position;
        for (uint i = 0; i < count && i < MaxEntries; i++)
        {
            if (!TryReadBox(span, ref pos, iinf.End, out uint type, out int start, out int end))
                return;
            if (type != Infe)
                continue;

            // Item types came with version 2; earlier versions cannot name an Exif or mime item.
            var entry = new Cursor(span[start..end]);
            byte entryVersion = entry.U8();
            entry.Skip(3);
            if (entryVersion < 2)
                continue;

            uint id = entryVersion == 2 ? entry.U16() : entry.U32();
            entry.Skip(2);
            uint itemType = entry.U32();
            if (entry.Failed)
                continue;

            if (itemType == ExifType && exifItem == 0)
            {
                exifItem = id;
            }
            else if (itemType == MimeType && xmpItem == 0)
            {
                entry.SkipString();
                if (entry.String() == "application/rdf+xml")
                    xmpItem = id;
            }
        }
    }

    /// <summary>
    /// An item's bytes, from <c>iloc</c>: a slice of the file when they lie in one extent, a new
    /// array when they are in several. Empty when the item is not located, lies outside the data,
    /// is built from other items, or is over the limit.
    /// </summary>
    private static ReadOnlyMemory<byte> ItemData(ReadOnlyMemory<byte> data, (int Start, int End) iloc, (int Start, int End) idat, uint wanted, int maxBytes)
    {
        if (iloc.End == 0)
            return default;

        var cursor = new Cursor(data.Span[iloc.Start..iloc.End]);
        byte version = cursor.U8();
        cursor.Skip(3);
        byte sizes = cursor.U8();
        byte moreSizes = cursor.U8();
        int offsetSize = sizes >> 4, lengthSize = sizes & 15;
        int baseOffsetSize = moreSizes >> 4, indexSize = version is 1 or 2 ? moreSizes & 15 : 0;
        uint itemCount = version < 2 ? cursor.U16() : cursor.U32();
        if (cursor.Failed || version > 2 || !IsFieldSize(offsetSize) || !IsFieldSize(lengthSize) || !IsFieldSize(baseOffsetSize) || !IsFieldSize(indexSize))
            return default;

        for (uint i = 0; i < itemCount && i < MaxEntries; i++)
        {
            uint id = version < 2 ? cursor.U16() : cursor.U32();
            int method = version is 1 or 2 ? cursor.U16() & 15 : 0;
            cursor.Skip(2);
            ulong baseOffset = cursor.Sized(baseOffsetSize);
            int extentCount = cursor.U16();
            if (cursor.Failed)
                return default;

            if (id != wanted)
            {
                cursor.Skip(extentCount * (indexSize + offsetSize + lengthSize));
                if (cursor.Failed)
                    return default;
                continue;
            }

            // Method 0 counts from the start of the file, method 1 from the start of idat's data;
            // method 2 builds the item from other items, which no metadata item needs.
            var source = method switch
            {
                0 => data,
                1 when idat.End != 0 => data[idat.Start..idat.End],
                _ => default
            };
            if (source.IsEmpty || extentCount == 0)
                return default;

            var extents = new List<(int Start, int Length)>(extentCount);
            long total = 0;
            for (int e = 0; e < extentCount; e++)
            {
                cursor.Skip(indexSize);
                ulong offset = baseOffset + cursor.Sized(offsetSize);
                ulong length = cursor.Sized(lengthSize);
                if (cursor.Failed || offset > (ulong)source.Length)
                    return default;

                // A length of zero, allowed for a lone extent, means "to the end of the source".
                if (length == 0 && extentCount == 1)
                    length = (ulong)source.Length - offset;
                if (length > (ulong)source.Length - offset)
                    return default;

                extents.Add(((int)offset, (int)length));
                total += (long)length;
            }

            if (total > maxBytes)
                return default;
            if (extents.Count == 1)
                return source.Slice(extents[0].Start, extents[0].Length);

            var joined = new byte[total];
            int at = 0;
            foreach (var (extentStart, extentLength) in extents)
            {
                source.Span.Slice(extentStart, extentLength).CopyTo(joined.AsSpan(at));
                at += extentLength;
            }

            return joined;
        }

        return default;
    }

    /// <summary>The 1-based indices into <c>ipco</c> of the properties associated with an item, in order.</summary>
    private static List<int> PropertiesOf(ReadOnlySpan<byte> span, (int Start, int End) ipma, uint item, ImageFormat format)
    {
        var indices = new List<int>();
        if (ipma.End == 0)
            return indices;

        var cursor = new Cursor(span[ipma.Start..ipma.End]);
        byte version = cursor.U8();
        cursor.Skip(2);
        bool wide = (cursor.U8() & 1) != 0;
        uint entries = cursor.U32();
        for (uint i = 0; i < entries && i < MaxEntries && !cursor.Failed; i++)
        {
            uint id = version < 1 ? cursor.U16() : cursor.U32();
            int count = cursor.U8();
            for (int a = 0; a < count && !cursor.Failed; a++)
            {
                // The top bit says the property is essential; the rest is the index.
                int index = wide ? cursor.U16() & 0x7FFF : cursor.U8() & 0x7F;
                if (id == item && index != 0)
                    indices.Add(index);
            }

            if (id == item)
                break;
        }

        if (cursor.Failed)
            throw Corrupt(format, "The item property associations are truncated.");
        return indices;
    }

    private static bool TryGetProperty(ReadOnlySpan<byte> span, (int Start, int End) ipco, int index, out uint type, out int bodyStart, out int bodyEnd)
    {
        type = 0;
        bodyStart = bodyEnd = 0;
        if (ipco.End == 0 || index > MaxEntries)
            return false;

        int pos = ipco.Start;
        for (int i = 1; i <= index; i++)
        {
            if (!TryReadBox(span, ref pos, ipco.End, out type, out bodyStart, out bodyEnd))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the box at <paramref name="pos"/> and moves past it: a 32-bit size and a type, a
    /// 64-bit size after them when the first is 1, and a size of 0 meaning "to the end".
    /// Returns <see langword="false"/> when no whole box fits before <paramref name="end"/>.
    /// </summary>
    private static bool TryReadBox(ReadOnlySpan<byte> span, ref int pos, int end, out uint type, out int bodyStart, out int bodyEnd)
    {
        type = 0;
        bodyStart = bodyEnd = 0;
        if (pos > end - 8)
            return false;

        ulong size = BinaryPrimitives.ReadUInt32BigEndian(span[pos..]);
        type = BinaryPrimitives.ReadUInt32BigEndian(span[(pos + 4)..]);
        int header = 8;
        if (size == 1)
        {
            if (pos > end - 16)
                return false;
            size = BinaryPrimitives.ReadUInt64BigEndian(span[(pos + 8)..]);
            header = 16;
        }
        else if (size == 0)
        {
            size = (ulong)(end - pos);
        }

        if (size < (ulong)header || size > (ulong)(end - pos))
            return false;

        bodyStart = pos + header;
        bodyEnd = pos + (int)size;
        pos = bodyEnd;
        return true;
    }

    private static bool IsFieldSize(int size) => size is 0 or 4 or 8;

    private static bool IsHeifBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("hevc"u8) ||
        brand.SequenceEqual("hevx"u8) || brand.SequenceEqual("heim"u8) || brand.SequenceEqual("heis"u8) ||
        brand.SequenceEqual("hevm"u8) || brand.SequenceEqual("hevs"u8) || brand.SequenceEqual("mif1"u8) ||
        brand.SequenceEqual("msf1"u8);

    private static ImagingException Corrupt(ImageFormat format, string message) => ImagingException.Corrupt(format, message);

    /// <summary>
    /// A turn or mirror as the 2 by 2 matrix that moves a stored point to where it is shown,
    /// x to the right and y down. Composing the properties in order and naming the result is
    /// simpler, and harder to get wrong, than a table of every pair.
    /// </summary>
    private readonly record struct Transform(int A, int B, int C, int D)
    {
        /// <summary>This transform, then <paramref name="next"/>.</summary>
        public Transform Then(Transform next) => new(
            next.A * A + next.B * C, next.A * B + next.B * D,
            next.C * A + next.D * C, next.C * B + next.D * D);

        public ImageOrientation ToOrientation() => (A, B, C, D) switch
        {
            (-1, 0, 0, 1) => ImageOrientation.TopRight,
            (-1, 0, 0, -1) => ImageOrientation.BottomRight,
            (1, 0, 0, -1) => ImageOrientation.BottomLeft,
            (0, 1, 1, 0) => ImageOrientation.LeftTop,
            (0, -1, 1, 0) => ImageOrientation.RightTop,
            (0, -1, -1, 0) => ImageOrientation.RightBottom,
            (0, 1, -1, 0) => ImageOrientation.LeftBottom,
            _ => ImageOrientation.TopLeft
        };
    }

    /// <summary>Reads big-endian fields in turn; reading past the end sets <see cref="Failed"/> and gives zeros.</summary>
    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; }

        public bool Failed { get; private set; }

        public byte U8() => Take(1) ? _data[Position - 1] : (byte)0;

        public ushort U16() => Take(2) ? BinaryPrimitives.ReadUInt16BigEndian(_data[(Position - 2)..]) : (ushort)0;

        public uint U32() => Take(4) ? BinaryPrimitives.ReadUInt32BigEndian(_data[(Position - 4)..]) : 0;

        /// <summary>A field of 0, 4 or 8 bytes, as <c>iloc</c> declares its field sizes; 0 bytes reads as 0.</summary>
        public ulong Sized(int size) => size switch
        {
            0 => 0,
            4 => U32(),
            _ => Take(8) ? BinaryPrimitives.ReadUInt64BigEndian(_data[(Position - 8)..]) : 0
        };

        public void Skip(long count)
        {
            if (count < 0 || count > _data.Length - Position)
                Failed = true;
            else
                Position += (int)count;
        }

        /// <summary>A NUL-terminated string, or empty when it is not terminated.</summary>
        public string String()
        {
            if (Failed)
                return string.Empty;

            int length = _data[Position..].IndexOf((byte)0);
            if (length < 0)
            {
                Failed = true;
                return string.Empty;
            }

            string text = Encoding.UTF8.GetString(_data.Slice(Position, length));
            Position += length + 1;
            return text;
        }

        public void SkipString() => String();

        private bool Take(int count)
        {
            if (Failed || count > _data.Length - Position)
            {
                Failed = true;
                return false;
            }

            Position += count;
            return true;
        }
    }
}
