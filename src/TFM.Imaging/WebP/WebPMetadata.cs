using TFM.Imaging.Metadata;

namespace TFM.Imaging.WebP;

/// <summary>
/// Finds the metadata chunks of a WebP, which only the extended layout (VP8X) can carry. As in
/// the decoder, a chunk that does not fit ends the walk: what was found before it is kept.
/// </summary>
internal static class WebPMetadata
{
    /// <exception cref="ImagingException">The RIFF header or the first chunk is not a WebP's.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataKinds kinds)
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

        bool wantsExif = MetadataBlocks.WantsExif(kinds);
        while (WebPDecoder.TryReadChunk(span, ref pos, end, out var chunk))
        {
            if (chunk.Tag == WebPDecoder.ExifTag && wantsExif && blocks.Exif.IsEmpty)
                blocks.Exif = data.Slice(chunk.Start, chunk.Length);
        }

        return blocks;
    }
}
