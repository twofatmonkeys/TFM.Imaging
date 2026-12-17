using TFM.Imaging.Internal;
using TFM.Imaging.Metadata;

namespace TFM.Imaging.Png;

/// <summary>Finds the metadata chunks of a PNG, which may sit before or after its image data.</summary>
internal static class PngMetadata
{
    public const uint Exif = 0x65584966;
    public const uint Iccp = 0x69434350;

    /// <exception cref="ImagingException">The chunks cannot be walked.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        bool iccSeen = false;

        var chunks = new PngChunks(data.Span);
        while (chunks.MoveNext())
        {
            switch (chunks.Type)
            {
                // The first eXIf chunk counts, as in the decoder; the format allows only one.
                case Exif when wantsExif && blocks.Exif.IsEmpty:
                    blocks.Exif = data.Slice(chunks.PayloadStart, chunks.PayloadLength);
                    break;

                case Iccp when wantsIcc && !iccSeen:
                    iccSeen = true;
                    blocks.IccOwned = InflateProfile(data.Slice(chunks.PayloadStart, chunks.PayloadLength), options.MaxBlockBytes);
                    break;
            }
        }

        return blocks;
    }

    /// <summary>
    /// An iCCP chunk: the profile's name (1 to 79 bytes), a NUL, the compression method (0, the
    /// only one defined) and the profile as a zlib stream.
    /// </summary>
    private static byte[]? InflateProfile(ReadOnlyMemory<byte> payload, int maxBytes)
    {
        int nameEnd = payload.Span.IndexOf((byte)0);
        if (nameEnd is < 1 or > 79 || nameEnd + 2 >= payload.Length || payload.Span[nameEnd + 1] != 0)
            return null;

        return Inflater.TryInflate(payload[(nameEnd + 2)..], maxBytes);
    }
}
