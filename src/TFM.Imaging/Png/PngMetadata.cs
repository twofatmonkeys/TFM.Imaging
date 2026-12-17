using TFM.Imaging.Internal;
using TFM.Imaging.Iptc;
using TFM.Imaging.Metadata;

namespace TFM.Imaging.Png;

/// <summary>Finds the metadata chunks of a PNG, which may sit before or after its image data.</summary>
internal static class PngMetadata
{
    public const uint Exif = 0x65584966;
    public const uint Iccp = 0x69434350;
    public const uint Itxt = 0x69545874;
    public const uint Text = 0x74455874;
    public const uint Ztxt = 0x7A545874;

    /// <summary>The keyword of the iTXt chunk that holds the XMP packet (XMP specification Part 3).</summary>
    private static ReadOnlySpan<byte> XmpKeyword => "XML:com.adobe.xmp\0"u8;

    /// <summary>
    /// The keyword of the text chunk ImageMagick and software built on it store IPTC in: PNG has no
    /// chunk for it, so the bytes go in as hexadecimal text.
    /// </summary>
    private static ReadOnlySpan<byte> RawIptcKeyword => "Raw profile type iptc\0"u8;

    /// <exception cref="ImagingException">The chunks cannot be walked.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        bool wantsXmp = MetadataBlocks.WantsXmp(options.Kinds);
        bool iccSeen = false;
        bool xmpSeen = false;
        bool wantsIptc = MetadataBlocks.WantsIptc(options.Kinds);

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

                case Text or Ztxt when wantsIptc && blocks.Iptc.IsEmpty && chunks.Payload.StartsWith(RawIptcKeyword):
                    ReadRawIptc(data.Slice(chunks.PayloadStart + RawIptcKeyword.Length, chunks.PayloadLength - RawIptcKeyword.Length),
                        chunks.Type == Ztxt, options.MaxBlockBytes, ref blocks);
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

        return Zlib.TryInflate(payload[(nameEnd + 2)..], maxBytes);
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
            blocks.XmpOwned = Zlib.TryInflate(payload[at..], maxBytes);
        }
    }

    /// <summary>
    /// A "Raw profile" text chunk: after the keyword (and, in zTXt, a method byte and a zlib
    /// stream), a line naming the profile, a line with its length, and the bytes as hexadecimal
    /// digits broken into lines. What the bytes are varies with the writer: a JPEG APP13 payload,
    /// image resources alone, or the datasets themselves.
    /// </summary>
    private static void ReadRawIptc(ReadOnlyMemory<byte> text, bool compressed, int maxBytes, ref MetadataBlocks blocks)
    {
        if (compressed)
        {
            if (text.IsEmpty || text.Span[0] != 0 || Zlib.TryInflate(text[1..], Math.Min(maxBytes, int.MaxValue / 3) * 3) is not { } inflated)
                return;
            text = inflated;
        }

        var span = text.Span;
        int at = 0;
        for (int line = 0; line < 3; line++)
        {
            int end = span[at..].IndexOf((byte)'\n');
            if (end < 0)
                return;
            at += end + 1;
        }

        // Room for one byte past the limit, so that a profile over it is told from one that fits.
        var bytes = new byte[Math.Min((span.Length - at) / 2, (long)maxBytes + 1)];
        int count = 0, high = -1;
        for (; at < span.Length && count < bytes.Length; at++)
        {
            int digit = span[at] switch
            {
                >= (byte)'0' and <= (byte)'9' => span[at] - '0',
                >= (byte)'a' and <= (byte)'f' => span[at] - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => span[at] - 'A' + 10,
                _ => -1
            };
            if (digit < 0)
                continue;
            if (high < 0)
            {
                high = digit;
            }
            else
            {
                bytes[count++] = (byte)(high << 4 | digit);
                high = -1;
            }
        }

        if (count > maxBytes)
            return;

        ReadOnlyMemory<byte> profile = bytes.AsMemory(0, count);
        if (profile.Span.StartsWith(PhotoshopResources.App13Prefix))
            profile = profile[PhotoshopResources.App13Prefix.Length..];

        if (!profile.IsEmpty && profile.Span[0] == 0x1C)
            blocks.Iptc = profile;
        else
            blocks.TakeIptcFrom(profile, maxBytes);
    }

    /// <summary>
    /// Writes the metadata as chunks, to go between IHDR and the image data: the profile as iCCP
    /// (which must come before the pixels), EXIF as eXIf, XMP as an uncompressed iTXt as its
    /// specification asks, and IPTC as the "Raw profile type iptc" text chunk, PNG having no
    /// chunk of its own for it.
    /// </summary>
    public static void Write(Stream destination, ImageMetadata metadata)
    {
        if (metadata.IccProfile is { } profile)
        {
            // The name is for people; readers ignore it. Method 0 is deflate.
            byte[] compressed = Zlib.Deflate(profile.Data.Span);
            byte[] payload = [.. "ICC Profile\0\0"u8, .. compressed];
            PngEncoder.WriteChunk(destination, "iCCP"u8, payload);
        }

        if (metadata.Exif is { } exif && (exif.Count > 0 || exif.Unnamed.Length > 0))
            PngEncoder.WriteChunk(destination, "eXIf"u8, exif.ToBlock());

        if (metadata.Xmp is { } xmp)
        {
            // Keyword, not compressed, method 0, no language tag, no translated keyword.
            byte[] payload = [.. XmpKeyword, 0, 0, 0, 0, .. xmp.WholePacket.Span];
            PngEncoder.WriteChunk(destination, "iTXt"u8, payload);
        }

        if (metadata.Iptc is { } iptc)
        {
            byte[] text = RawProfileText("iptc", PhotoshopResources.Wrap(PhotoshopResources.IptcId, iptc.Data.Span));
            byte[] payload = [.. RawIptcKeyword, 0, .. Zlib.Deflate(text)];
            PngEncoder.WriteChunk(destination, "zTXt"u8, payload);
        }
    }

    /// <summary>ImageMagick's text form of a profile: a line with its name, a line with its length, then hexadecimal, 36 bytes to a line.</summary>
    private static byte[] RawProfileText(string name, ReadOnlySpan<byte> profile)
    {
        var text = new System.Text.StringBuilder(profile.Length * 2 + profile.Length / 36 + 32);
        text.Append('\n').Append(name).Append('\n');
        text.Append(profile.Length.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(8)).Append('\n');
        for (int i = 0; i < profile.Length; i++)
        {
            text.Append(profile[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            if (i % 36 == 35)
                text.Append('\n');
        }

        text.Append('\n');
        return System.Text.Encoding.ASCII.GetBytes(text.ToString());
    }

    /// <summary>
    /// Copies a PNG with some of its metadata chunks left out and others put in after IHDR.
    /// Every other chunk, the image data among them, is copied as it is, CRC and all.
    /// </summary>
    /// <param name="source">The file.</param>
    /// <param name="drop">The kinds whose chunks are left out; the kinds <paramref name="insert"/> holds are always among them.</param>
    /// <param name="insert">What to write in their place.</param>
    /// <param name="destination">Where the new file goes.</param>
    /// <exception cref="ImagingException">The chunks cannot be walked, or the first is not IHDR.</exception>
    public static void Rewrite(ReadOnlyMemory<byte> source, MetadataKinds drop, ImageMetadata insert, Stream destination)
    {
        const uint Ihdr = 0x49484452;
        var span = source.Span;
        bool dropExif = MetadataBlocks.WantsExif(drop) || insert.Exif is not null;
        bool dropXmp = MetadataBlocks.WantsXmp(drop) || insert.Xmp is not null;
        bool dropIcc = MetadataBlocks.WantsIcc(drop) || insert.IccProfile is not null;
        bool dropIptc = MetadataBlocks.WantsIptc(drop) || insert.Iptc is not null;

        var chunks = new PngChunks(span);
        destination.Write(span[..8]);
        bool first = true;
        while (chunks.MoveNext())
        {
            if (first && chunks.Type != Ihdr)
                throw ImagingException.Corrupt(ImageFormat.Png, "The PNG does not start with an IHDR chunk.");

            bool dropped = chunks.Type switch
            {
                Exif => dropExif,
                Iccp => dropIcc,
                Itxt => dropXmp && chunks.Payload.StartsWith(XmpKeyword),
                Text or Ztxt => dropIptc && chunks.Payload.StartsWith(RawIptcKeyword),
                _ => false
            };
            if (!dropped)
                destination.Write(span[chunks.ChunkStart..chunks.ChunkEnd]);

            if (first)
            {
                Write(destination, insert);
                first = false;
            }
        }
    }
}
