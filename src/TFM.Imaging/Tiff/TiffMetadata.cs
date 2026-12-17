using TFM.Imaging.Metadata;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Finds the metadata of a TIFF, whose own first directory holds the tags that EXIF borrowed and
/// the pointers to the EXIF and GPS directories.
/// </summary>
internal static class TiffMetadata
{
    /// <remarks>
    /// Asks less of the file than decoding does: the header and the first directory have to be
    /// readable, but the image may be one this library does not decode.
    /// </remarks>
    /// <exception cref="ImagingException">The header or the first directory is not readable.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataKinds kinds)
    {
        var reader = IfdReader.TryCreate(data) ?? throw ImagingException.Corrupt(ImageFormat.Tiff, "The TIFF header is not valid.");
        if (!reader.TryReadDirectory(reader.FirstDirectoryOffset, [], out _))
            throw ImagingException.Corrupt(ImageFormat.Tiff, "The first TIFF image directory lies outside the data.");

        var blocks = new MetadataBlocks();
        if (MetadataBlocks.WantsExif(kinds))
        {
            blocks.Exif = data;
            blocks.ExifIsWholeFile = true;
        }

        return blocks;
    }
}
