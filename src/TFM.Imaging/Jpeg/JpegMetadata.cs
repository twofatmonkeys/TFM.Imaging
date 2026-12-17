using TFM.Imaging.Metadata;

namespace TFM.Imaging.Jpeg;

/// <summary>Finds the metadata segments of a JPEG, which all sit before its first scan.</summary>
internal static class JpegMetadata
{
    public const byte App1 = 0xE1;
    public const byte App2 = 0xE2;

    /// <summary>What an APP1 segment holding EXIF starts with.</summary>
    public static ReadOnlySpan<byte> ExifPrefix => "Exif\0\0"u8;

    /// <summary>
    /// What an APP2 segment holding part of an ICC profile starts with (ICC.1 annex B); the
    /// part's number, from 1, and the number of parts follow, a byte each.
    /// </summary>
    public static ReadOnlySpan<byte> IccPrefix => "ICC_PROFILE\0"u8;

    /// <exception cref="ImagingException">The segments cannot be walked as far as the first scan.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataReadOptions options)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(options.Kinds);
        bool wantsIcc = MetadataBlocks.WantsIcc(options.Kinds);
        List<(int Number, int Count, int Start, int Length)>? iccParts = null;

        var segments = new JpegSegments(data.Span);
        while (segments.MoveNext())
        {
            if (segments.Marker == App1)
            {
                // The first EXIF segment is the one every reader takes; the header reader does too.
                if (wantsExif && blocks.Exif.IsEmpty && segments.Payload.StartsWith(ExifPrefix))
                    blocks.Exif = data.Slice(segments.PayloadStart + ExifPrefix.Length, segments.PayloadLength - ExifPrefix.Length);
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
        return blocks;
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
