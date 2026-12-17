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

    /// <summary>The most a segment's payload can be: its two byte length counts itself.</summary>
    private const int MaxPayload = 65533;

    /// <summary>The most XMP packet one segment is to hold (XMP specification Part 3, section 1.1.3.1).</summary>
    internal const int MaxXmpPacket = 65502;

    /// <summary>
    /// Writes the metadata as segments, in the order writers put them after JFIF's APP0: EXIF,
    /// XMP (with Extended XMP when it does not fit in one segment), the ICC profile in as many
    /// parts as it needs, and IPTC as a Photoshop image resource.
    /// </summary>
    /// <exception cref="ImagingException">
    /// <see cref="ImagingErrorKind.LimitExceeded"/> when a block cannot be made to fit the format:
    /// an EXIF block over one segment even without its thumbnail, an unreadable XMP packet over
    /// one segment, or a profile over 255 parts.
    /// </exception>
    public static void Write(Stream destination, ImageMetadata metadata)
    {
        if (metadata.Exif is { } exif)
            WriteExif(destination, exif);
        if (metadata.Xmp is { } xmp)
            WriteXmp(destination, xmp);
        if (metadata.IccProfile is { } profile)
            WriteIcc(destination, profile.Data.Span);
        if (metadata.Iptc is { } iptc)
            WriteResources(destination, PhotoshopResources.Wrap(PhotoshopResources.IptcId, iptc.Data.Span));
    }

    private static void WriteExif(Stream destination, ExifData exif)
    {
        if (exif.Count == 0 && exif.Unnamed.Length == 0)
            return;

        // The thumbnail is the one part of a block that can be given up to make it fit.
        byte[] block = exif.ToBlock();
        int room = MaxPayload - ExifPrefix.Length;
        if (block.Length > room && !exif.Thumbnail.IsEmpty)
            block = ExifBuilder.From(exif).RemoveDirectory(ExifDirectory.Thumbnail).Build().ToBlock();
        if (block.Length > room)
            throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The EXIF block is {block.Length:N0} bytes; a JPEG segment holds {room:N0}.");

        WriteSegment(destination, App1, ExifPrefix, default, block);
    }

    private static void WriteXmp(Stream destination, XmpData xmp)
    {
        // A packet read from a JPEG with Extended XMP is split again from its merged properties;
        // any other is written as it stands when it fits.
        ReadOnlyMemory<byte> main = xmp.Packet;
        byte[]? extended = null;
        string? guid = null;
        if (xmp.HasExtensions || main.Length > MaxXmpPacket)
        {
            if (!xmp.IsReadable)
                throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The XMP packet is {main.Length:N0} bytes, a JPEG segment holds {MaxXmpPacket:N0}, and the packet cannot be read to be split.");
            (byte[] split, extended, guid) = XmpBuilder.From(xmp).BuildForJpeg(MaxXmpPacket);
            main = split;
        }

        WriteSegment(destination, App1, XmpPrefix, default, main.Span);
        if (extended is null)
            return;

        // Each part: the GUID, the whole packet's length, and where this part goes in it.
        const int PartSize = MaxPayload - ExtendedXmpHeaderLength;
        Span<byte> header = stackalloc byte[40];
        Encoding.ASCII.GetBytes(guid!, header);
        BinaryPrimitives.WriteUInt32BigEndian(header[32..], (uint)extended.Length);
        for (int at = 0; at < extended.Length; at += PartSize)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[36..], (uint)at);
            WriteSegment(destination, App1, ExtendedXmpPrefix, header, extended.AsSpan(at, Math.Min(PartSize, extended.Length - at)));
        }
    }

    private static void WriteIcc(Stream destination, ReadOnlySpan<byte> profile)
    {
        const int PartSize = MaxPayload - 14;
        int parts = (profile.Length + PartSize - 1) / PartSize;
        if (parts > 255)
            throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The ICC profile is {profile.Length:N0} bytes; a JPEG holds one of up to {255 * PartSize:N0}.");

        Span<byte> numbering = stackalloc byte[2];
        numbering[1] = (byte)parts;
        for (int part = 0; part < parts; part++)
        {
            numbering[0] = (byte)(part + 1);
            int at = part * PartSize;
            WriteSegment(destination, App2, IccPrefix, numbering, profile.Slice(at, Math.Min(PartSize, profile.Length - at)));
        }
    }

    /// <summary>Image resources as APP13 segments; resources longer than one segment run on into the next.</summary>
    internal static void WriteResources(Stream destination, ReadOnlySpan<byte> resources)
    {
        int partSize = MaxPayload - PhotoshopResources.App13Prefix.Length;
        for (int at = 0; at < resources.Length; at += partSize)
            WriteSegment(destination, App13, PhotoshopResources.App13Prefix, default, resources.Slice(at, Math.Min(partSize, resources.Length - at)));
    }

    /// <summary>One segment: the marker, the length of all that follows it, and the payload in up to three pieces.</summary>
    private static void WriteSegment(Stream destination, byte marker, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> header, ReadOnlySpan<byte> data)
    {
        Span<byte> start = stackalloc byte[4];
        start[0] = 0xFF;
        start[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(start[2..], (ushort)(2 + prefix.Length + header.Length + data.Length));
        destination.Write(start);
        destination.Write(prefix);
        destination.Write(header);
        destination.Write(data);
    }

    /// <summary>
    /// Copies a JPEG with some of its metadata segments left out and others put in. Everything
    /// from the first scan on, which is the picture, is copied as it is; so is every segment
    /// before it that is not one of the kinds dropped.
    /// </summary>
    /// <param name="source">The file.</param>
    /// <param name="drop">The kinds whose segments are left out; the kinds <paramref name="insert"/> holds are always among them.</param>
    /// <param name="insert">What to write in their place, after the leading APP0 segments.</param>
    /// <param name="destination">Where the new file goes.</param>
    public static void Rewrite(ReadOnlyMemory<byte> source, MetadataKinds drop, ImageMetadata insert, Stream destination)
    {
        var span = source.Span;
        bool dropExif = MetadataBlocks.WantsExif(drop) || insert.Exif is not null;
        bool dropXmp = MetadataBlocks.WantsXmp(drop) || insert.Xmp is not null;
        bool dropIcc = MetadataBlocks.WantsIcc(drop) || insert.IccProfile is not null;
        bool changeIptc = MetadataBlocks.WantsIptc(drop) || insert.Iptc is not null;

        // IPTC shares its segments with other image resources, which stay: they are gathered
        // first, so that what is written back is the others and the new datasets.
        List<(int Start, int Length)>? resourceParts = null;
        var segments = new JpegSegments(span);
        while (changeIptc && segments.MoveNext())
        {
            if (segments.Marker == App13 && segments.Payload.StartsWith(PhotoshopResources.App13Prefix))
            {
                int prefix = PhotoshopResources.App13Prefix.Length;
                (resourceParts ??= []).Add((segments.PayloadStart + prefix, segments.PayloadLength - prefix));
            }
        }

        destination.Write(span[..2]);
        bool inserted = false;
        segments = new JpegSegments(span);
        while (segments.MoveNext())
        {
            byte marker = segments.Marker;
            if (!inserted && marker != 0xE0)
            {
                Write(destination, insert with { Iptc = null });
                if (changeIptc)
                    WriteResources(destination, ResourcesWith(resourceParts is null ? default : JoinResources(source, resourceParts, int.MaxValue).Span, insert.Iptc));
                inserted = true;
            }

            if (marker == JpegSegments.StartOfScan)
            {
                destination.Write(span[segments.SegmentStart..]);
                return;
            }

            var payload = segments.Payload;
            bool dropped = marker switch
            {
                App1 => (dropExif && payload.StartsWith(ExifPrefix)) ||
                        (dropXmp && (payload.StartsWith(XmpPrefix) || payload.StartsWith(ExtendedXmpPrefix))),
                App2 => dropIcc && payload.StartsWith(IccPrefix),
                App13 => changeIptc && payload.StartsWith(PhotoshopResources.App13Prefix),
                _ => false
            };
            if (!dropped)
                destination.Write(span[segments.SegmentStart..segments.SegmentEnd]);
        }
    }

    /// <summary>
    /// Image resources without the IPTC datasets and without the digest Photoshop keeps of them
    /// (which would no longer match), then the new datasets when there are any.
    /// </summary>
    private static byte[] ResourcesWith(ReadOnlySpan<byte> existing, IptcData? iptc)
    {
        using var resources = new MemoryStream();
        var walk = new PhotoshopResources(existing);
        while (walk.MoveNext())
        {
            if (walk.Id is not (PhotoshopResources.IptcId or PhotoshopResources.IptcDigestId))
                resources.Write(existing[walk.ResourceStart..walk.ResourceEnd]);
        }

        if (iptc is not null)
            resources.Write(PhotoshopResources.Wrap(PhotoshopResources.IptcId, iptc.Data.Span));
        return resources.ToArray();
    }
}
