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

    /// <summary>
    /// Copies a WebP with some of its metadata chunks left out and others put in. The image
    /// chunks, and any chunk this does not know, are copied as they are. A file in the simple
    /// layout becomes an extended one when it is given metadata, since only that layout carries
    /// any; it is copied unchanged when it is given none, having none to lose.
    /// </summary>
    /// <param name="source">The file.</param>
    /// <param name="drop">The kinds whose chunks are left out; the kinds <paramref name="insert"/> holds are always among them.</param>
    /// <param name="insert">What to write in their place: the profile after VP8X, EXIF and XMP after everything else. IPTC has no place and is left out.</param>
    /// <param name="destination">Where the new file goes.</param>
    public static void Rewrite(ReadOnlyMemory<byte> source, MetadataKinds drop, ImageMetadata insert, Stream destination)
    {
        var span = source.Span;
        var first = WebPDecoder.ReadFirstChunk(span, out int pos, out int end);
        if (first.Tag is WebPDecoder.Vp8Tag or WebPDecoder.Vp8LTag)
        {
            if (!WebPEncoder.HasContent(insert))
            {
                destination.Write(span[..end]);
                return;
            }

            var (width, height) = WebPDecoder.BitstreamSize(span, first);
            bool lossless = first.Tag == WebPDecoder.Vp8LTag;
            bool alpha = lossless && Lossless.Vp8LDecoder.ReadHeader(span.Slice(first.Start, first.Length)).AlphaHint;
            WebPEncoder.WriteExtended(destination, width, height, alpha, default, lossless ? "VP8L"u8 : "VP8 "u8, default,
                span.Slice(first.Start, first.Length), insert);
            return;
        }

        if (first.Tag != WebPDecoder.Vp8XTag || first.Length < 10)
            throw ImagingException.Corrupt(ImageFormat.WebP, $"The first chunk is '{WebPDecoder.TagText(first.Tag)}', not 'VP8 ', 'VP8L' or a whole 'VP8X'.");

        bool dropExif = MetadataBlocks.WantsExif(drop) || insert.Exif is not null;
        bool dropXmp = MetadataBlocks.WantsXmp(drop) || insert.Xmp is not null;
        bool dropIcc = MetadataBlocks.WantsIcc(drop) || insert.IccProfile is not null;

        var profile = insert.IccProfile is { } icc ? icc.Data.Span : default;
        byte[]? exif = insert.Exif is { } e && (e.Count > 0 || e.Unnamed.Length > 0) ? e.ToBlock() : null;
        var xmp = insert.Xmp is { } x ? x.WholePacket.Span : default;

        // The chunks that stay, in their order, and what they say is there.
        var kept = new List<WebPDecoder.Chunk>();
        bool hasProfile = !profile.IsEmpty, hasExif = exif is not null, hasXmp = !xmp.IsEmpty;
        long size = 4 + WebPEncoder.ChunkLength(10)
            + (hasProfile ? WebPEncoder.ChunkLength(profile.Length) : 0)
            + (hasExif ? WebPEncoder.ChunkLength(exif!.Length) : 0)
            + (hasXmp ? WebPEncoder.ChunkLength(xmp.Length) : 0);
        while (WebPDecoder.TryReadChunk(span, ref pos, end, out var chunk))
        {
            if ((chunk.Tag == IccpTag && dropIcc) || (chunk.Tag == WebPDecoder.ExifTag && dropExif) || (chunk.Tag == XmpTag && dropXmp))
                continue;

            hasProfile |= chunk.Tag == IccpTag;
            hasExif |= chunk.Tag == WebPDecoder.ExifTag;
            hasXmp |= chunk.Tag == XmpTag;
            kept.Add(chunk);
            size += WebPEncoder.ChunkLength(chunk.Length);
        }

        if (size > uint.MaxValue - 8)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, "The image and its metadata are more than a WebP file can hold.");

        // VP8X as it was, but for the three flags that say which metadata follows.
        Span<byte> vp8x = stackalloc byte[10];
        span.Slice(first.Start, 10).CopyTo(vp8x);
        vp8x[0] = (byte)((vp8x[0] & ~0x2C) | (hasProfile ? 0x20 : 0) | (hasExif ? 0x08 : 0) | (hasXmp ? 0x04 : 0));

        WebPEncoder.WriteRiff(destination, (int)size);
        WebPEncoder.WriteChunk(destination, "VP8X"u8, vp8x);
        if (!profile.IsEmpty)
            WebPEncoder.WriteChunk(destination, "ICCP"u8, profile);

        Span<byte> tag = stackalloc byte[4];
        foreach (var chunk in kept)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(tag, chunk.Tag);
            WebPEncoder.WriteChunk(destination, tag, span.Slice(chunk.Start, chunk.Length));
        }

        if (exif is not null)
            WebPEncoder.WriteChunk(destination, "EXIF"u8, exif);
        if (!xmp.IsEmpty)
            WebPEncoder.WriteChunk(destination, "XMP "u8, xmp);
    }
}
