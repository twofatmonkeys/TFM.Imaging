namespace TFM.Imaging.Metadata;

/// <summary>
/// Where a file's metadata blocks are, as a container walk found them: slices of the file, not yet
/// copied or parsed, or a new array where a block had to be put together or decompressed. Each
/// format's <c>Locate</c> fills one in.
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

    /// <summary>The ICC profile, when it lies in the file in one piece; empty otherwise.</summary>
    public ReadOnlyMemory<byte> Icc;

    /// <summary>The ICC profile as a new array, when it was assembled from pieces or inflated.</summary>
    public byte[]? IccOwned;

    /// <summary>Whether a read of these kinds has to find the EXIF block.</summary>
    public static bool WantsExif(MetadataKinds kinds) => (kinds & (MetadataKinds.Exif | MetadataKinds.Gps)) != 0;

    /// <summary>Whether a read of these kinds has to find the colour profile.</summary>
    public static bool WantsIcc(MetadataKinds kinds) => (kinds & MetadataKinds.IccProfile) != 0;
}
