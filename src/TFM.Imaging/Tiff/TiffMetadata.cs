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

        return blocks;
    }

    /// <summary>The bytes of a tag whose value is a block of bytes, or empty when it is missing or over the limit.</summary>
    private static ReadOnlyMemory<byte> ValueOf(ReadOnlyMemory<byte> data, List<IfdEntry> directory, ushort tag, int maxBytes)
    {
        foreach (var entry in directory)
        {
            if (entry.Tag == tag && entry.Type is TiffFieldType.Undefined or TiffFieldType.Byte && entry.Count <= maxBytes)
                return data.Slice((int)entry.ValueOffset, (int)entry.Count);
        }

        return default;
    }
}
