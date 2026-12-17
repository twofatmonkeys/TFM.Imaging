namespace TFM.Imaging.Metadata;

/// <summary>
/// Where a file's metadata blocks are, as a container walk found them: slices of the file, not yet
/// copied or parsed. Each format's <c>Locate</c> fills one in.
/// </summary>
internal struct MetadataBlocks
{
    /// <summary>The TIFF-structured EXIF block; empty when there is none.</summary>
    public ReadOnlyMemory<byte> Exif;

    /// <summary>
    /// Whether <see cref="Exif"/> is the file itself, as it is for a TIFF, whose own directories
    /// hold the tags. The file is then not a block to hold to a block's size limit.
    /// </summary>
    public bool ExifIsWholeFile;

    /// <summary>Whether a read of these kinds has to find the EXIF block.</summary>
    public static bool WantsExif(MetadataKinds kinds) => (kinds & (MetadataKinds.Exif | MetadataKinds.Gps)) != 0;
}
