using TFM.Imaging.Exif;
using TFM.Imaging.Tiff;

namespace TFM.Imaging;

/// <summary>
/// Reads EXIF metadata from its TIFF-structured block: the APP1 segment of a JPEG after its
/// "Exif\0\0" marker, a PNG eXIf chunk, or a WebP EXIF chunk.
/// </summary>
/// <remarks>
/// Lenient by design: metadata is secondary to the image, so a damaged entry is skipped and a
/// damaged block yields whatever was readable, rather than failing the image it came with.
/// Reads the primary directory, its EXIF, GPS and interoperability sub-directories and the
/// thumbnail's directory. Entries for tags this library does not name, and the sub-directory
/// pointers themselves, are left out. Every entry keeps its own copy of its value, so the result
/// does not refer to the block.
/// </remarks>
public static class ExifReader
{
    private const ushort ExifPointerTag = 0x8769;
    private const ushort GpsPointerTag = 0x8825;
    private const ushort InteropPointerTag = 0xA005;
    private const ushort ThumbnailOffsetTag = 0x0201;
    private const ushort ThumbnailLengthTag = 0x0202;

    /// <summary>
    /// Reads an EXIF block. An "Exif\0\0" prefix, as JPEG and some WebP writers include, is
    /// accepted and skipped. Returns <see langword="null"/> if the block holds no readable entry.
    /// </summary>
    public static ExifData? Read(ReadOnlyMemory<byte> block) => Read(block, general: true, gps: true, tiffFile: false);

    /// <summary>
    /// As <see cref="Read(ReadOnlyMemory{byte})"/>, keeping only the kinds asked for:
    /// <paramref name="general"/> is everything but the GPS directory, <paramref name="gps"/> the
    /// GPS directory. <paramref name="tiffFile"/> says the data is a TIFF file, not an EXIF block:
    /// the directory after the first is then the file's next image, not a thumbnail.
    /// </summary>
    internal static ExifData? Read(ReadOnlyMemory<byte> block, bool general, bool gps, bool tiffFile)
    {
        if (block.Span.StartsWith("Exif\0\0"u8))
            block = block[6..];

        var reader = IfdReader.TryCreate(block);
        if (reader is null)
            return null;

        var entries = new List<ExifEntry>();
        var unnamed = new List<ExifEntry>();
        var scratch = new List<IfdEntry>();
        var visited = new HashSet<long>();
        var pointers = new Pointers();

        long thumbnailOffset = 0;
        if (visited.Add(reader.FirstDirectoryOffset) && reader.TryReadDirectory(reader.FirstDirectoryOffset, scratch, out long next))
        {
            Collect(reader, scratch, ExifDirectory.Primary, general, entries, unnamed, ref pointers);
            if (!tiffFile)
                thumbnailOffset = next;
        }

        // The EXIF directory is walked even when its entries are not wanted: it may hold the
        // pointer to the GPS directory.
        if (pointers.Exif > 0 && visited.Add(pointers.Exif) && reader.TryReadDirectory(pointers.Exif, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Exif, general, entries, unnamed, ref pointers);

        if (gps && pointers.Gps > 0 && visited.Add(pointers.Gps) && reader.TryReadDirectory(pointers.Gps, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Gps, keep: true, entries, unnamed, ref pointers);

        if (general && pointers.Interop > 0 && visited.Add(pointers.Interop) && reader.TryReadDirectory(pointers.Interop, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Interop, keep: true, entries, unnamed, ref pointers);

        byte[]? thumbnail = null;
        if (general && thumbnailOffset > 0 && visited.Add(thumbnailOffset) && reader.TryReadDirectory(thumbnailOffset, scratch, out _))
        {
            Collect(reader, scratch, ExifDirectory.Thumbnail, keep: true, entries, unnamed, ref pointers);
            thumbnail = ReadThumbnail(reader, scratch);
        }

        return entries.Count == 0 ? null : new ExifData([.. entries], thumbnail, [.. unnamed], reader.BigEndian, tiffFile);
    }

    private static void Collect(IfdReader reader, List<IfdEntry> directory, ExifDirectory kind, bool keep, List<ExifEntry> into,
        List<ExifEntry> unnamed, ref Pointers pointers)
    {
        foreach (var entry in directory)
        {
            // A pointer is followed only from the directories the specification puts it in, so a
            // stray one elsewhere cannot redirect the walk.
            switch (entry.Tag)
            {
                case ExifPointerTag:
                    if (kind == ExifDirectory.Primary && reader.TryGetInteger(entry, 0, out long exif))
                        pointers.Exif = exif;
                    continue;
                case GpsPointerTag:
                    if (kind is ExifDirectory.Primary or ExifDirectory.Exif && reader.TryGetInteger(entry, 0, out long gps))
                        pointers.Gps = gps;
                    continue;
                case InteropPointerTag:
                    if (kind is ExifDirectory.Primary or ExifDirectory.Exif && reader.TryGetInteger(entry, 0, out long interop))
                        pointers.Interop = interop;
                    continue;
            }

            if (!keep)
                continue;

            // A tag without a name is not reported, but it is kept for writing the block back.
            if (TryName(entry.Tag, kind, out string name, out bool isArray))
                into.Add(Convert(reader, entry, name, kind, isArray));
            else if (!IsPointer(entry.Tag, kind))
                unnamed.Add(Convert(reader, entry, string.Empty, kind, isArray: false));
        }
    }

    /// <summary>
    /// Whether a tag locates something in the block rather than describing the image: the
    /// sub-directory pointers, and the thumbnail's offset and length. A writer lays these out
    /// itself, so they are never set or copied.
    /// </summary>
    internal static bool IsPointer(ushort tag, ExifDirectory kind) =>
        tag is ExifPointerTag or GpsPointerTag or InteropPointerTag ||
        (kind == ExifDirectory.Thumbnail && tag is ThumbnailOffsetTag or ThumbnailLengthTag);

    internal static bool TryName(ushort tag, ExifDirectory kind, out string name, out bool isArray)
    {
        // The interoperability directory has its own few tags, whose numbers mean something else
        // in every other directory.
        if (kind == ExifDirectory.Interop)
        {
            isArray = tag == 0x0002;
            name = tag switch
            {
                0x0001 => "InteroperabilityIndex",
                0x0002 => "InteroperabilityVersion",
                0x1000 => "RelatedImageFileFormat",
                0x1001 => "RelatedImageWidth",
                0x1002 => "RelatedImageLength",
                _ => string.Empty
            };
            return name.Length > 0;
        }

        // GPS tags reuse low numbers that mean something else elsewhere, so a tag below 0x20
        // only names a GPS field inside the GPS directory.
        if ((tag < 0x20) != (kind == ExifDirectory.Gps))
        {
            name = string.Empty;
            isArray = false;
            return false;
        }

        return ExifTagNames.TryGet(tag, out name, out isArray);
    }

    private static ExifEntry Convert(IfdReader reader, in IfdEntry entry, string name, ExifDirectory kind, bool isArray)
    {
        int count = (int)Math.Min(entry.Count, int.MaxValue);
        var bytes = reader.GetBytes(entry);

        // A value too large to keep still gives its text, or its first numbers, as it always has.
        bool whole = bytes.Length <= ExifEntry.MaxKeptBytes;
        if (!whole)
        {
            bytes = entry.Type switch
            {
                TiffFieldType.Ascii => bytes[..ExifEntry.MaxKeptBytes],
                TiffFieldType.Undefined => default,
                _ => bytes[..Math.Min(bytes.Length, ExifEntry.MaxNumbers * IfdReader.SizeOf(entry.Type))]
            };
        }

        return new ExifEntry(entry.Tag, name, kind, entry.Type, count, isArray, bytes.ToArray(), whole, reader.BigEndian, entry.ValueOffset);
    }

    /// <summary>
    /// The JPEG the thumbnail directory points at, or <see langword="null"/> when it points at
    /// none, outside the block, or at something that does not start as a JPEG does.
    /// </summary>
    private static byte[]? ReadThumbnail(IfdReader reader, List<IfdEntry> directory)
    {
        long offset = -1, length = -1;
        foreach (var entry in directory)
        {
            if (entry.Tag == ThumbnailOffsetTag)
                reader.TryGetInteger(entry, 0, out offset);
            else if (entry.Tag == ThumbnailLengthTag)
                reader.TryGetInteger(entry, 0, out length);
        }

        var data = reader.Data;
        if (offset < 8 || length < 4 || length > ExifEntry.MaxKeptBytes || offset > data.Length - length)
            return null;

        var thumbnail = data.Slice((int)offset, (int)length);
        return thumbnail[0] == 0xFF && thumbnail[1] == 0xD8 ? thumbnail.ToArray() : null;
    }

    /// <summary>Where the sub-directories are, as the directories read so far say.</summary>
    private struct Pointers
    {
        public long Exif;
        public long Gps;
        public long Interop;
    }
}
