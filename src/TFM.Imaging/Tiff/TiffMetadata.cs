using TFM.Imaging.Metadata;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Finds the metadata of a TIFF, whose own first directory holds the tags that EXIF borrowed, the
/// pointers to the EXIF and GPS directories, and the other blocks as the values of its tags.
/// </summary>
internal static class TiffMetadata
{
    private const ushort IccProfileTag = 0x8773;
    private const ushort XmpTag = 0x02BC;
    private const ushort IptcTag = 0x83BB;
    private const ushort PhotoshopTag = 0x8649;

    /// <remarks>
    /// Asks less of the file than decoding does: the header and the first directory have to be
    /// readable, but the image may be one this library does not decode.
    /// </remarks>
    /// <exception cref="ImagingException">The header or the first directory is not readable.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var reader = IfdReader.TryCreate(data) ?? throw ImagingException.Corrupt(ImageFormat.Tiff, "The TIFF header is not valid.");
        var directory = new List<IfdEntry>();
        if (!reader.TryReadDirectory(reader.FirstDirectoryOffset, directory, out _))
            throw ImagingException.Corrupt(ImageFormat.Tiff, "The first TIFF image directory lies outside the data.");

        var blocks = new MetadataBlocks();
        if (MetadataBlocks.WantsExif(options.Kinds))
        {
            blocks.Exif = data;
            blocks.ExifIsWholeFile = true;
        }

        if (MetadataBlocks.WantsIcc(options.Kinds))
            blocks.Icc = ValueOf(data, directory, IccProfileTag, options.MaxBlockBytes);

        if (MetadataBlocks.WantsXmp(options.Kinds))
            blocks.Xmp = ValueOf(data, directory, XmpTag, options.MaxBlockBytes);

        if (MetadataBlocks.WantsIptc(options.Kinds))
        {
            // The datasets have a tag of their own; failing that, they may be among the image resources.
            blocks.Iptc = ValueOf(data, directory, IptcTag, options.MaxBlockBytes);
            if (blocks.Iptc.IsEmpty)
                blocks.TakeIptcFrom(ValueOf(data, directory, PhotoshopTag, options.MaxBlockBytes), options.MaxBlockBytes);
        }

        return blocks;
    }

    /// <summary>
    /// The bytes of a tag whose value is a block of bytes, or empty when it is missing or over the
    /// limit. The type is Undefined or Byte, or Long: a good many writers store the IPTC tag as
    /// 32-bit numbers, the block padded to a multiple of four, and readers take the bytes as they lie.
    /// </summary>
    private static ReadOnlyMemory<byte> ValueOf(ReadOnlyMemory<byte> data, List<IfdEntry> directory, ushort tag, int maxBytes)
    {
        foreach (var entry in directory)
        {
            if (entry.Tag != tag || entry.Type is not (TiffFieldType.Undefined or TiffFieldType.Byte or TiffFieldType.Long))
                continue;

            long length = entry.Count * IfdReader.SizeOf(entry.Type);
            return length <= maxBytes ? data.Slice((int)entry.ValueOffset, (int)length) : default;
        }

        return default;
    }
}
