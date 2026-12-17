using TFM.Imaging.Metadata;

namespace TFM.Imaging.Gif;

/// <summary>
/// Finds the XMP packet of a GIF, the only metadata the format carries: an application extension
/// named "XMP Data" with the authentication code "XMP" (XMP specification Part 3, section 1.1.2).
/// </summary>
/// <remarks>
/// The decoder stops at the first frame; a packet usually comes after the last, so this walks
/// every block to the trailer. Only the header has to be sound: a file that ends early, or has a
/// block this does not know, ends the walk with what was found, since many GIFs in circulation
/// are cut short and still show.
/// </remarks>
internal static class GifMetadata
{
    private const int ScreenDescriptorEnd = 13;

    /// <summary>
    /// The packet is followed by a 258 byte "magic trailer" (1, then 255 down to 0, then 0) laid
    /// out so that a reader skipping sub-blocks from the packet's first byte, as a reader that
    /// does not know XMP does, lands on the block terminator.
    /// </summary>
    private const int MagicTrailerLength = 258;

    /// <exception cref="ImagingException">The header or the global colour table is truncated.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var span = data.Span;
        if (span.Length < ScreenDescriptorEnd)
            throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF header or logical screen descriptor is truncated.");

        int pos = ScreenDescriptorEnd;
        if ((span[10] & 0x80) != 0)
            pos += 3 * (2 << (span[10] & 7));
        if (pos > span.Length)
            throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF global colour table is truncated.");

        var blocks = new MetadataBlocks();
        if (!MetadataBlocks.WantsXmp(options.Kinds))
            return blocks;

        while (pos < span.Length)
        {
            byte introducer = span[pos++];
            if (introducer == 0x2C)
            {
                // Image descriptor: position and size (8), flags, an optional local colour table,
                // the LZW code size, then the data as sub-blocks.
                if (pos + 9 > span.Length)
                    break;
                byte flags = span[pos + 8];
                pos += 9;
                if ((flags & 0x80) != 0)
                    pos += 3 * (2 << (flags & 7));
                pos++;
                if (!TrySkipSubBlocks(span, ref pos))
                    break;
            }
            else if (introducer == 0x21)
            {
                if (pos >= span.Length)
                    break;
                byte label = span[pos++];
                if (label == 0xFF && pos + 12 <= span.Length && span[pos] == 11 && span.Slice(pos + 1, 11).SequenceEqual("XMP DataXMP"u8))
                {
                    int start = pos + 12;
                    pos = start;
                    if (!TrySkipSubBlocks(span, ref pos))
                        break;

                    int length = pos - start - MagicTrailerLength;
                    if (length > 0 && length <= options.MaxBlockBytes)
                    {
                        blocks.Xmp = data.Slice(start, length);
                        break;
                    }
                }
                else if (!TrySkipSubBlocks(span, ref pos))
                {
                    break;
                }
            }
            else if (introducer != 0)
            {
                // The trailer (0x3B), or something that is not a block.
                break;
            }
        }

        return blocks;
    }

    /// <summary>Moves past a run of sub-blocks and its terminator; false when the data ends first.</summary>
    private static bool TrySkipSubBlocks(ReadOnlySpan<byte> span, ref int pos)
    {
        while (pos < span.Length)
        {
            int size = span[pos++];
            if (size == 0)
                return true;
            pos += size;
        }

        return false;
    }
}
