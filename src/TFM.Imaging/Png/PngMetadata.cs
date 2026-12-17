using TFM.Imaging.Metadata;

namespace TFM.Imaging.Png;

/// <summary>Finds the metadata chunks of a PNG, which may sit before or after its image data.</summary>
internal static class PngMetadata
{
    public const uint Exif = 0x65584966;

    /// <exception cref="ImagingException">The chunks cannot be walked.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataKinds kinds)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(kinds);

        var chunks = new PngChunks(data.Span);
        while (chunks.MoveNext())
        {
            // The first eXIf chunk counts, as in the decoder; the format allows only one.
            if (chunks.Type == Exif && wantsExif && blocks.Exif.IsEmpty)
                blocks.Exif = data.Slice(chunks.PayloadStart, chunks.PayloadLength);
        }

        return blocks;
    }
}
