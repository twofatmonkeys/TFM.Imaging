using TFM.Imaging.Metadata;

namespace TFM.Imaging.Jpeg;

/// <summary>Finds the metadata segments of a JPEG, which all sit before its first scan.</summary>
internal static class JpegMetadata
{
    public const byte App1 = 0xE1;

    /// <summary>What an APP1 segment holding EXIF starts with.</summary>
    public static ReadOnlySpan<byte> ExifPrefix => "Exif\0\0"u8;

    /// <exception cref="ImagingException">The segments cannot be walked as far as the first scan.</exception>
    public static MetadataBlocks Locate(ReadOnlyMemory<byte> data, MetadataKinds kinds)
    {
        var blocks = new MetadataBlocks();
        bool wantsExif = MetadataBlocks.WantsExif(kinds);

        var segments = new JpegSegments(data.Span);
        while (segments.MoveNext())
        {
            // The first EXIF segment is the one every reader takes; the header reader does too.
            if (segments.Marker == App1 && wantsExif && blocks.Exif.IsEmpty && segments.Payload.StartsWith(ExifPrefix))
                blocks.Exif = data.Slice(segments.PayloadStart + ExifPrefix.Length, segments.PayloadLength - ExifPrefix.Length);
        }

        return blocks;
    }
}
