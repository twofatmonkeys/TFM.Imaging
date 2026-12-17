using System.Buffers.Binary;
using System.Text;
using TFM.Imaging.Iptc;
using TFM.Imaging.Metadata;

namespace TFM.Imaging.Jpeg;

/// <summary>Finds the metadata segments of a JPEG, which all sit before its first scan.</summary>
internal static class JpegMetadata
{
    public const byte App1 = 0xE1;
    public const byte App2 = 0xE2;
    public const byte App13 = 0xED;

    /// <summary>What an APP1 segment holding EXIF starts with.</summary>
    public static ReadOnlySpan<byte> ExifPrefix => "Exif\0\0"u8;

    /// <summary>
    /// What an APP2 segment holding part of an ICC profile starts with (ICC.1 annex B); the
    /// part's number, from 1, and the number of parts follow, a byte each.
    /// </summary>
    public static ReadOnlySpan<byte> IccPrefix => "ICC_PROFILE\0"u8;

    /// <summary>What an APP1 segment holding the XMP packet starts with (XMP specification Part 3).</summary>
    public static ReadOnlySpan<byte> XmpPrefix => "http://ns.adobe.com/xap/1.0/\0"u8;

    /// <summary>
    /// What an APP1 segment holding part of an Extended XMP packet starts with; a 32 character
    /// GUID, the packet's full length and this part's offset in it follow.
    /// </summary>
    public static ReadOnlySpan<byte> ExtendedXmpPrefix => "http://ns.adobe.com/xmp/extension/\0"u8;

    private const int ExtendedXmpHeaderLength = 35 + 32 + 4 + 4;

    /// <exception cref="ImagingException">The segments cannot be walked as far as the first scan.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        bool wantsXmp = MetadataBlocks.WantsXmp(options.Kinds);
        List<(int Number, int Count, int Start, int Length)>? iccParts = null;
        bool wantsIptc = MetadataBlocks.WantsIptc(options.Kinds);
        List<ExtendedXmpPart>? xmpParts = null;
        List<(int Start, int Length)>? resourceParts = null;

        var segments = new JpegSegments(data.Span);
        while (segments.MoveNext())
        {
            if (segments.Marker == App1)
            {
                var payload = segments.Payload;

                // The first segment of each kind is the one every reader takes; the header reader does too.
                if (wantsExif && blocks.Exif.IsEmpty && payload.StartsWith(ExifPrefix))
                {
                    blocks.Exif = data.Slice(segments.PayloadStart + ExifPrefix.Length, segments.PayloadLength - ExifPrefix.Length);
                }
                else if (wantsXmp && blocks.Xmp.IsEmpty && payload.StartsWith(XmpPrefix))
                {
                    blocks.Xmp = data.Slice(segments.PayloadStart + XmpPrefix.Length, segments.PayloadLength - XmpPrefix.Length);
                }
                else if (wantsXmp && payload.Length > ExtendedXmpHeaderLength && payload.StartsWith(ExtendedXmpPrefix))
                {
                    var header = payload[ExtendedXmpPrefix.Length..];
                    (xmpParts ??= []).Add(new ExtendedXmpPart(
                        Encoding.ASCII.GetString(header[..32]),
                        BinaryPrimitives.ReadUInt32BigEndian(header[32..]),
                        BinaryPrimitives.ReadUInt32BigEndian(header[36..]),
                        segments.PayloadStart + ExtendedXmpHeaderLength,
                        segments.PayloadLength - ExtendedXmpHeaderLength));
                }
            }
            else if (segments.Marker == App13 && wantsIptc)
            {
                var prefix = PhotoshopResources.App13Prefix;
                if (segments.Payload.StartsWith(prefix))
                    (resourceParts ??= []).Add((segments.PayloadStart + prefix.Length, segments.PayloadLength - prefix.Length));
            }
            else if (segments.Marker == App2 && wantsIcc)
            {
                var payload = segments.Payload;
                int header = IccPrefix.Length + 2;
                if (payload.Length > header && payload.StartsWith(IccPrefix))
                {
                    (iccParts ??= []).Add((payload[header - 2], payload[header - 1],
                        segments.PayloadStart + header, segments.PayloadLength - header));
                }
            }
        }

        if (iccParts is not null)
            AssembleIcc(data, iccParts, options.MaxBlockBytes, ref blocks);
        if (xmpParts is not null && !blocks.Xmp.IsEmpty)
            blocks.XmpExtensions = AssembleExtendedXmp(data, xmpParts, options.MaxBlockBytes);
        if (resourceParts is not null)
            blocks.TakeIptcFrom(JoinResources(data, resourceParts, options.MaxBlockBytes), options.MaxBlockBytes);
        if (blocks.Xmp.Length > options.MaxBlockBytes)
            blocks.Xmp = default;
        return blocks;
    }

    /// <summary>
    /// Puts each Extended XMP packet together from its parts. A part says which packet it belongs
    /// to (a GUID), how long that packet is in all and where the part goes in it; a packet whose
    /// parts do not add up to its length is left out, and all of them together are held to the
    /// block limit.
    /// </summary>
    private static List<(string Guid, byte[] Data)>? AssembleExtendedXmp(ReadOnlyMemory<byte> data, List<ExtendedXmpPart> parts, int maxBytes)
    {
        List<(string Guid, byte[] Data)>? packets = null;
        long budget = maxBytes;
        foreach (var group in parts.GroupBy(p => p.Guid, StringComparer.Ordinal))
        {
            uint full = group.First().FullLength;
            if (full == 0 || full > budget)
                continue;

            var packet = new byte[full];
            long filled = 0;
            bool sound = true;
            foreach (var part in group)
            {
                if (part.FullLength != full || part.Offset > full || (uint)part.Length > full - part.Offset)
                {
                    sound = false;
                    break;
                }

                data.Span.Slice(part.Start, part.Length).CopyTo(packet.AsSpan((int)part.Offset));
                filled += part.Length;
            }

            if (!sound || filled != full)
                continue;

            budget -= full;
            (packets ??= []).Add((group.Key, packet));
        }

        return packets;
    }

    /// <summary>One APP1 segment of Extended XMP: which packet, its whole length, and this part's place in it.</summary>
    private readonly record struct ExtendedXmpPart(string Guid, uint FullLength, uint Offset, int Start, int Length);

    /// <summary>
    /// The image resources of a JPEG: one APP13 segment's as they lie, or several segments' joined,
    /// since resources larger than a segment simply run on into the next. Empty when over the limit.
    /// </summary>
    private static ReadOnlyMemory<byte> JoinResources(ReadOnlyMemory<byte> data, List<(int Start, int Length)> parts, int maxBytes)
    {
        if (parts.Count == 1)
            return data.Slice(parts[0].Start, parts[0].Length);

        long total = 0;
        foreach (var part in parts)
            total += part.Length;
        if (total > maxBytes)
            return default;

        var joined = new byte[total];
        int at = 0;
        foreach (var part in parts)
        {
            data.Span.Slice(part.Start, part.Length).CopyTo(joined.AsSpan(at));
            at += part.Length;
        }

        return joined;
    }

    /// <summary>
    /// Joins the parts of a profile in the order of their numbers. A segment holds at most
    /// 65,519 bytes of profile, so larger profiles are split; the parts may be stored in any
    /// order. A set that is not exactly parts 1 to N of N is not a profile and is left out.
    /// </summary>
    private static void AssembleIcc(ReadOnlyMemory<byte> data, List<(int Number, int Count, int Start, int Length)> parts,
        int maxBytes, ref MetadataBlocks blocks)
    {
        int count = parts[0].Count;
        if (parts.Count != count)
            return;

        if (count == 1)
        {
            if (parts[0].Number == 1 && parts[0].Length <= maxBytes)
                blocks.Icc = data.Slice(parts[0].Start, parts[0].Length);
            return;
        }

        parts.Sort(static (a, b) => a.Number.CompareTo(b.Number));
        long total = 0;
        for (int i = 0; i < count; i++)
        {
            if (parts[i].Number != i + 1 || parts[i].Count != count)
                return;
            total += parts[i].Length;
        }

        if (total > maxBytes)
            return;

        var profile = new byte[total];
        int at = 0;
        foreach (var part in parts)
        {
            data.Span.Slice(part.Start, part.Length).CopyTo(profile.AsSpan(at));
            at += part.Length;
        }

        blocks.IccOwned = profile;
    }
}
