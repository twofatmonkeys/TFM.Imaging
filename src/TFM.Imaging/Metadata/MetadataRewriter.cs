using TFM.Imaging.Internal;
using TFM.Imaging.Jpeg;
using TFM.Imaging.Png;
using TFM.Imaging.WebP;

namespace TFM.Imaging;

/// <summary>
/// Changes the metadata of an image file without touching its picture: the compressed image data
/// is copied byte for byte, so nothing is decoded, nothing is recompressed and no quality is
/// lost. Works on JPEG, PNG and WebP.
/// </summary>
public static class MetadataRewriter
{
    /// <summary>
    /// Gives the file this metadata in place of its own: each kind <paramref name="metadata"/>
    /// holds is written, and each kind it does not hold is removed. To change one kind and keep
    /// the rest, start from what the file has:
    /// <c>Rewrite(file, ImageDecoder.ReadMetadata(file) with { Xmp = newXmp })</c>.
    /// </summary>
    /// <remarks>
    /// The picture is not looked at, so it is for the caller to see that the metadata suits it:
    /// an orientation says how the stored pixels are to be turned, and a colour profile what
    /// their numbers mean. WebP has no place for IPTC, which is left out there.
    /// </remarks>
    /// <exception cref="ImagingException">
    /// <see cref="ImagingErrorKind.Unsupported"/> for a format other than JPEG, PNG and WebP;
    /// <see cref="ImagingErrorKind.Corrupt"/> when the container cannot be walked;
    /// <see cref="ImagingErrorKind.LimitExceeded"/> when a block cannot be made to fit the format.
    /// </exception>
    public static byte[] Rewrite(ReadOnlyMemory<byte> source, ImageMetadata metadata)
    {
        using var destination = new PooledStream(source.Length + 4096);
        Rewrite(source, metadata, destination);
        return destination.ToArray();
    }

    /// <inheritdoc cref="Rewrite(ReadOnlyMemory{byte}, ImageMetadata)"/>
    public static void Rewrite(ReadOnlyMemory<byte> source, ImageMetadata metadata, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(destination);
        Copy(source, MetadataKinds.All, metadata, destination);
    }

    /// <summary>
    /// Removes kinds of metadata from the file; with no kinds given, all of it. What is not
    /// removed stays as it is, byte for byte.
    /// </summary>
    /// <remarks>
    /// <see cref="MetadataKinds.Gps"/> without <see cref="MetadataKinds.Exif"/> removes where the
    /// image was taken and keeps the rest: the EXIF block is then written again without its GPS
    /// directory, and the XMP packet without the GPS properties it mirrors from EXIF, or left
    /// out when it cannot be read, since what it says cannot be checked. Either is left exactly
    /// as it was when it records no place.
    /// </remarks>
    /// <exception cref="ImagingException">As for <see cref="Rewrite(ReadOnlyMemory{byte}, ImageMetadata)"/>.</exception>
    public static byte[] Strip(ReadOnlyMemory<byte> source, MetadataKinds kinds = MetadataKinds.All)
    {
        using var destination = new PooledStream(source.Length);
        Strip(source, destination, kinds);
        return destination.ToArray();
    }

    /// <inheritdoc cref="Strip(ReadOnlyMemory{byte}, MetadataKinds)"/>
    public static void Strip(ReadOnlyMemory<byte> source, Stream destination, MetadataKinds kinds = MetadataKinds.All)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var drop = kinds;
        var insert = ImageMetadata.Empty;
        const MetadataKinds WholeExif = MetadataKinds.Exif | MetadataKinds.Gps;
        bool place = (kinds & MetadataKinds.Gps) != 0;

        // Half of the EXIF block: it cannot be dropped, it has to be written again without that
        // half. When the block has nothing of that half, it is not touched at all.
        if ((kinds & WholeExif) is MetadataKinds.Exif or MetadataKinds.Gps)
        {
            drop &= ~WholeExif;
            var exif = ImageDecoder.ReadMetadata(source, new MetadataReadOptions { Kinds = WholeExif }).Exif;
            var kept = exif is null ? null : new ImageMetadata { Exif = exif }.Without(kinds & WholeExif).Exif;
            if (exif is not null && (kept is null || kept.Count != exif.Count || kept.Unnamed.Length != exif.Unnamed.Length ||
                                     kept.Thumbnail.Length != exif.Thumbnail.Length))
            {
                drop |= WholeExif;
                insert = insert with { Exif = kept };
            }
        }

        if (place && (kinds & MetadataKinds.Xmp) == 0)
        {
            var xmp = ImageDecoder.ReadMetadata(source, new MetadataReadOptions { Kinds = MetadataKinds.Xmp }).Xmp;
            var kept = xmp is null ? null : new ImageMetadata { Xmp = xmp }.Without(MetadataKinds.Gps).Xmp;
            if (!ReferenceEquals(kept, xmp))
            {
                drop |= MetadataKinds.Xmp;
                insert = insert with { Xmp = kept };
            }
        }

        Copy(source, drop, insert, destination);
    }

    private static void Copy(ReadOnlyMemory<byte> source, MetadataKinds drop, ImageMetadata insert, Stream destination)
    {
        var format = ImageDecoder.DetectFormat(source.Span);
        switch (format)
        {
            case ImageFormat.Jpeg:
                JpegMetadata.Rewrite(source, drop, insert, destination);
                break;
            case ImageFormat.Png:
                PngMetadata.Rewrite(source, drop, insert, destination);
                break;
            case ImageFormat.WebP:
                WebPMetadata.Rewrite(source, drop, insert, destination);
                break;
            case ImageFormat.Unknown:
                throw ImagingException.Unsupported(ImageFormat.Unknown, "The data is not a recognised image format.");
            default:
                throw ImagingException.Unsupported(format, $"The metadata of a {format} file cannot be rewritten; that of a JPEG, PNG or WebP can.");
        }
    }
}
