using TFM.Imaging.Iptc;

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

    /// <summary>The XMP packet, when it lies in the file in one piece; empty otherwise.</summary>
    public ReadOnlyMemory<byte> Xmp;

    /// <summary>The XMP packet as a new array, when it was inflated.</summary>
    public byte[]? XmpOwned;

    /// <summary>
    /// The Extended XMP a JPEG stores beside its packet, put together by GUID: which of them
    /// belongs to the packet is known only once the packet has been read.
    /// </summary>
    public List<(string Guid, byte[] Data)>? XmpExtensions;

    /// <summary>The IPTC-IIM datasets, taken out of whatever wraps them; empty when there are none.</summary>
    public ReadOnlyMemory<byte> Iptc;

    /// <summary>Whether a read of these kinds has to find the EXIF block.</summary>
    public static bool WantsExif(MetadataKinds kinds) => (kinds & (MetadataKinds.Exif | MetadataKinds.Gps)) != 0;

    /// <summary>Whether a read of these kinds has to find the colour profile.</summary>
    public static bool WantsIcc(MetadataKinds kinds) => (kinds & MetadataKinds.IccProfile) != 0;

    /// <summary>Whether a read of these kinds has to find the XMP packet.</summary>
    public static bool WantsXmp(MetadataKinds kinds) => (kinds & MetadataKinds.Xmp) != 0;

    /// <summary>Whether a read of these kinds has to find the IPTC datasets.</summary>
    public static bool WantsIptc(MetadataKinds kinds) => (kinds & MetadataKinds.Iptc) != 0;

    /// <summary>
    /// Takes the IPTC datasets out of Photoshop image resources, when they hold any within the limit.
    /// </summary>
    public void TakeIptcFrom(ReadOnlyMemory<byte> resources, int maxBytes)
    {
        if (PhotoshopResources.TryFind(resources.Span, PhotoshopResources.IptcId, out int start, out int length) && length <= maxBytes)
            Iptc = resources.Slice(start, length);
    }
}
