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
/// Reads the primary directory and its EXIF and GPS sub-directories. Entries for tags this
/// library does not name, and the sub-directory pointers themselves, are left out.
/// </remarks>
public static class ExifReader
{
    private const ushort ExifPointerTag = 0x8769;
    private const ushort GpsPointerTag = 0x8825;
    private const ushort InteropPointerTag = 0xA005;

    /// <summary>Values beyond this many in one entry are not kept; no meaningful EXIF field is longer.</summary>
    private const int MaxNumbersPerEntry = 1024;

    /// <summary>
    /// Reads an EXIF block. An "Exif\0\0" prefix, as JPEG and some WebP writers include, is
    /// accepted and skipped. Returns <see langword="null"/> if the block holds no readable entry.
    /// </summary>
    public static ExifData? Read(ReadOnlyMemory<byte> block) => Read(block, general: true, gps: true);

    /// <summary>
    /// As <see cref="Read(ReadOnlyMemory{byte})"/>, keeping only the kinds asked for:
    /// <paramref name="general"/> is the primary and EXIF directories, <paramref name="gps"/> the
    /// GPS directory.
    /// </summary>
    internal static ExifData? Read(ReadOnlyMemory<byte> block, bool general, bool gps)
    {
        if (block.Span.StartsWith("Exif\0\0"u8))
            block = block[6..];

        var reader = IfdReader.TryCreate(block);
        if (reader is null)
            return null;

        var entries = new List<ExifEntry>();
        var scratch = new List<IfdEntry>();
        var visited = new HashSet<long>();

        long exifOffset = 0;
        long gpsOffset = 0;
        if (visited.Add(reader.FirstDirectoryOffset) && reader.TryReadDirectory(reader.FirstDirectoryOffset, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Primary, general, entries, ref exifOffset, ref gpsOffset);

        // The EXIF directory is walked even when its entries are not wanted: it may hold the
        // pointer to the GPS directory.
        long unused = 0;
        if (exifOffset > 0 && visited.Add(exifOffset) && reader.TryReadDirectory(exifOffset, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Exif, general, entries, ref unused, ref gpsOffset);

        if (gps && gpsOffset > 0 && visited.Add(gpsOffset) && reader.TryReadDirectory(gpsOffset, scratch, out _))
            Collect(reader, scratch, ExifDirectory.Gps, keep: true, entries, ref unused, ref unused);

        return entries.Count == 0 ? null : new ExifData([.. entries]);
    }

    private static void Collect(IfdReader reader, List<IfdEntry> directory, ExifDirectory kind, bool keep, List<ExifEntry> into,
        ref long exifOffset, ref long gpsOffset)
    {
        foreach (var entry in directory)
        {
            switch (entry.Tag)
            {
                case ExifPointerTag:
                    if (kind == ExifDirectory.Primary && reader.TryGetInteger(entry, 0, out long exif))
                        exifOffset = exif;
                    continue;
                case GpsPointerTag:
                    if (kind != ExifDirectory.Gps && reader.TryGetInteger(entry, 0, out long gps))
                        gpsOffset = gps;
                    continue;
                case InteropPointerTag:
                    continue;
            }

            // GPS tags reuse low numbers that mean something else elsewhere, so a tag below 0x20
            // only names a GPS field inside the GPS directory.
            if (!keep || (entry.Tag < 0x20) != (kind == ExifDirectory.Gps))
                continue;

            if (!ExifTagNames.TryGet(entry.Tag, out string name, out bool isArray))
                continue;

            var converted = Convert(reader, entry, name, kind, isArray);
            if (converted is not null)
                into.Add(converted);
        }
    }

    private static ExifEntry? Convert(IfdReader reader, in IfdEntry entry, string name, ExifDirectory kind, bool isArray)
    {
        int count = (int)Math.Min(entry.Count, int.MaxValue);

        if (entry.Type == TiffFieldType.Ascii)
            return new ExifEntry(entry.Tag, name, kind, entry.Type, count, isArray, reader.GetAscii(entry), null);

        if (entry.Type == TiffFieldType.Undefined)
            return new ExifEntry(entry.Tag, name, kind, entry.Type, count, isArray, null, null);

        int kept = Math.Min(count, MaxNumbersPerEntry);
        var numbers = new double[kept];
        for (int i = 0; i < kept; i++)
        {
            if (!reader.TryGetDouble(entry, i, out numbers[i]))
                return null;
        }

        return new ExifEntry(entry.Tag, name, kind, entry.Type, count, isArray, null, numbers);
    }
}
