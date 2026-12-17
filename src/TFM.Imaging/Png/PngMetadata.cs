using TFM.Imaging.Internal;
using TFM.Imaging.Metadata;

namespace TFM.Imaging.Png;

/// <summary>Finds the metadata chunks of a PNG, which may sit before or after its image data.</summary>
internal static class PngMetadata
{
    public const uint Exif = 0x65584966;
    public const uint Iccp = 0x69434350;
    public const uint Itxt = 0x69545874;

    /// <summary>The keyword of the iTXt chunk that holds the XMP packet (XMP specification Part 3).</summary>
    private static ReadOnlySpan<byte> XmpKeyword => "XML:com.adobe.xmp\0"u8;

    /// <exception cref="ImagingException">The chunks cannot be walked.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        bool wantsXmp = MetadataBlocks.WantsXmp(options.Kinds);
        bool iccSeen = false;
        bool xmpSeen = false;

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

                case Itxt when wantsXmp && !xmpSeen && chunks.Payload.StartsWith(XmpKeyword):
                    xmpSeen = true;
                    ReadXmp(data.Slice(chunks.PayloadStart, chunks.PayloadLength), options.MaxBlockBytes, ref blocks);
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

    /// <summary>
    /// An iTXt chunk: the keyword and a NUL, a compression flag, a compression method, a language
    /// tag and a NUL, a translated keyword and a NUL, then the text in UTF-8, which is a zlib
    /// stream when the flag is 1. XMP is meant to be stored uncompressed; both are read.
    /// </summary>
    private static void ReadXmp(ReadOnlyMemory<byte> payload, int maxBytes, ref MetadataBlocks blocks)
    {
        var span = payload.Span;
        int at = XmpKeyword.Length;
        if (at + 2 > span.Length)
            return;

        byte compressed = span[at];
        byte method = span[at + 1];
        at += 2;

        for (int field = 0; field < 2; field++)
        {
            int end = span[at..].IndexOf((byte)0);
            if (end < 0)
                return;
            at += end + 1;
        }

        if (compressed == 0)
        {
            if (span.Length - at <= maxBytes)
                blocks.Xmp = payload[at..];
        }
        else if (compressed == 1 && method == 0)
        {
            blocks.XmpOwned = Inflater.TryInflate(payload[at..], maxBytes);
        }
    }
}
