using TFM.Imaging.Metadata;

namespace TFM.Imaging.WebP;

/// <summary>
/// Finds the metadata chunks of a WebP, which only the extended layout (VP8X) can carry. As in
/// the decoder, a chunk that does not fit ends the walk: what was found before it is kept.
/// </summary>
internal static class WebPMetadata
{
    public const uint IccpTag = 'I' | 'C' << 8 | 'C' << 16 | (uint)'P' << 24;
    public const uint XmpTag = 'X' | 'M' << 8 | 'P' << 16 | (uint)' ' << 24;

    /// <exception cref="ImagingException">The RIFF header or the first chunk is not a WebP's.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        var span = data.Span;
        var first = WebPDecoder.ReadFirstChunk(span, out int pos, out int end);
        switch (first.Tag)
        {
            case WebPDecoder.Vp8Tag:
            case WebPDecoder.Vp8LTag:
                return blocks;

            case WebPDecoder.Vp8XTag:
                break;

            default:
                throw ImagingException.Corrupt(ImageFormat.WebP,
                    $"The first chunk is '{WebPDecoder.TagText(first.Tag)}', not 'VP8 ', 'VP8L' or 'VP8X'.");
        }

        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        bool wantsXmp = MetadataBlocks.WantsXmp(options.Kinds);
        while (WebPDecoder.TryReadChunk(span, ref pos, end, out var chunk))
        {
            // The first chunk of each kind counts, as in the decoder.
            if (chunk.Tag == WebPDecoder.ExifTag && wantsExif && blocks.Exif.IsEmpty)
                blocks.Exif = data.Slice(chunk.Start, chunk.Length);
            else if (chunk.Tag == IccpTag && wantsIcc && blocks.Icc.IsEmpty && chunk.Length <= options.MaxBlockBytes)
                blocks.Icc = data.Slice(chunk.Start, chunk.Length);
            else if (chunk.Tag == XmpTag && wantsXmp && blocks.Xmp.IsEmpty && chunk.Length <= options.MaxBlockBytes)
                blocks.Xmp = data.Slice(chunk.Start, chunk.Length);
        }

        return blocks;
    }
}
