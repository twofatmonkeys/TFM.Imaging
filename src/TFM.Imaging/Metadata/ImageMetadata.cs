using TFM.Imaging.Metadata;

namespace TFM.Imaging;

/// <summary>The kinds of metadata an image file can carry, for choosing which to read, keep or remove.</summary>
[Flags]
public enum MetadataKinds
{
    None = 0,

    /// <summary>EXIF apart from its GPS directory: camera, exposure, dates, orientation, resolution.</summary>
    Exif = 1,

    /// <summary>The GPS directory of the EXIF block: where the image was taken.</summary>
    Gps = 2,

    /// <summary>The XMP packet: titles, descriptions, keywords, rights and whatever else software has recorded.</summary>
    Xmp = 4,

    /// <summary>The ICC colour profile: what the image's colour numbers mean.</summary>
    IccProfile = 8,

    /// <summary>The IPTC-IIM datasets: caption, headline, keywords, byline, as news and stock photography record them.</summary>
    Iptc = 16,

    All = Exif | Gps | Xmp | IccProfile | Iptc
}

/// <summary>Choices for <see cref="ImageDecoder.ReadMetadata"/>.</summary>
public sealed record MetadataReadOptions
{
    /// <summary>The options used when none are given.</summary>
    public static MetadataReadOptions Default { get; } = new();

    /// <summary>Which kinds to read; the rest are not looked at. Defaults to <see cref="MetadataKinds.All"/>.</summary>
    public MetadataKinds Kinds { get; init; } = MetadataKinds.All;

    /// <summary>
    /// The most bytes one block of metadata may take once put together or decompressed; a larger
    /// block is left out, as a damaged one is. Metadata comes from untrusted files, and a few
    /// compressed bytes can claim to expand without end. Defaults to 16 MiB.
    /// </summary>
    public int MaxBlockBytes { get; init; } = 16 << 20;

    internal void Validate()
    {
        if (MaxBlockBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxBlockBytes), MaxBlockBytes, "MaxBlockBytes must be positive.");
    }
}

/// <summary>
/// The metadata of an image, each kind <see langword="null"/> when the file does not carry it,
/// it was not asked for, or its block is too damaged to read. Holds its own copy of everything,
/// so it stays valid after the file it was read from is gone.
/// </summary>
public sealed record ImageMetadata
{
    /// <summary>No metadata.</summary>
    public static ImageMetadata Empty { get; } = new();

    /// <summary>EXIF, with its GPS directory.</summary>
    public ExifData? Exif { get; init; }

    /// <summary>XMP.</summary>
    public XmpData? Xmp { get; init; }

    /// <summary>The ICC colour profile.</summary>
    public IccProfile? IccProfile { get; init; }

    /// <summary>The IPTC-IIM datasets.</summary>
    public IptcData? Iptc { get; init; }

    /// <summary>Whether there is no metadata of any kind.</summary>
    public bool IsEmpty => Exif is null && Xmp is null && IccProfile is null && Iptc is null;

    public override string ToString()
    {
        if (IsEmpty)
            return "No metadata";

        var parts = new List<string>(4);
        if (Exif is not null)
            parts.Add($"EXIF ({Exif.Count} entries)");
        if (Xmp is not null)
            parts.Add("XMP");
        if (IccProfile is not null)
            parts.Add($"ICC ({IccProfile.Description ?? IccProfile.ColourSpace.ToString()})");
        if (Iptc is not null)
            parts.Add($"IPTC ({Iptc.Count} datasets)");
        return string.Join(", ", parts);
    }

    internal static ImageMetadata From(in MetadataBlocks blocks, MetadataReadOptions options)
    {
        ExifData? exif = null;
        if (!blocks.Exif.IsEmpty && (blocks.ExifIsWholeFile || blocks.Exif.Length <= options.MaxBlockBytes))
        {
            exif = ExifReader.Read(blocks.Exif,
                general: (options.Kinds & MetadataKinds.Exif) != 0,
                gps: (options.Kinds & MetadataKinds.Gps) != 0,
                tiffFile: blocks.ExifIsWholeFile);
        }

        IccProfile? icc = null;
        if (blocks.IccOwned is not null)
            icc = IccProfile.FromOwned(blocks.IccOwned);
        else if (!blocks.Icc.IsEmpty)
            IccProfile.TryParse(blocks.Icc.Span, out icc);

        XmpData? xmp = null;
        if (blocks.XmpOwned is not null)
            xmp = XmpData.FromOwned(blocks.XmpOwned, []);
        else if (!blocks.Xmp.IsEmpty)
            xmp = XmpData.FromOwned(blocks.Xmp.ToArray(), blocks.XmpExtensions?.ToArray() ?? []);

        IptcData? iptc = blocks.Iptc.IsEmpty ? null : IptcData.Read(blocks.Iptc.Span);

        return exif is null && icc is null && xmp is null && iptc is null
            ? Empty
            : new ImageMetadata { Exif = exif, Xmp = xmp, IccProfile = icc, Iptc = iptc };
    }
}
