using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Walks a JPEG's segments from its start of image marker to its first scan: the one walk the
/// header reader, the metadata reader and the metadata rewriter all use, so they cannot disagree
/// about where a segment is.
/// </summary>
/// <remarks>
/// The walk ends by returning the start of scan segment; a file that stops, or reaches its end of
/// image marker, before a scan is corrupt and throws.
/// </remarks>
internal ref struct JpegSegments
{
    public const byte StartOfImage = 0xD8;
    public const byte EndOfImage = 0xD9;
    public const byte StartOfScan = 0xDA;

    private readonly ReadOnlySpan<byte> _data;
    private int _next;

    /// <exception cref="ImagingException">The data does not start with a start of image marker.</exception>
    public JpegSegments(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != StartOfImage)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The data does not start with a JPEG start of image marker.");

        _data = data;
        _next = 2;
    }

    /// <summary>The current segment's marker code.</summary>
    public byte Marker { get; private set; }

    /// <summary>
    /// Where the current segment starts, counting anything that precedes its marker (fill bytes,
    /// stray bytes, markers that stand alone), so that consecutive segments cover the file.
    /// </summary>
    public int SegmentStart { get; private set; }

    /// <summary>Where the payload starts, after the marker and the two length bytes.</summary>
    public int PayloadStart { get; private set; }

    /// <summary>The payload's length.</summary>
    public int PayloadLength { get; private set; }

    /// <summary>Where the segment ends and the next one starts.</summary>
    public readonly int SegmentEnd => PayloadStart + PayloadLength;

    /// <summary>The current segment's payload.</summary>
    public readonly ReadOnlySpan<byte> Payload => _data.Slice(PayloadStart, PayloadLength);

    /// <summary>
    /// Moves to the next segment. Returns <see langword="false"/> only after the start of scan
    /// segment has been returned.
    /// </summary>
    /// <remarks>
    /// Inlined, with the failures kept out of line, so the walk's position stays in registers in
    /// the caller's loop, as it did when the header reader held this loop itself.
    /// </remarks>
    /// <exception cref="ImagingException">A segment is truncated, or the file ends before a scan.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        if (Marker == StartOfScan)
            return false;

        var span = _data;
        int pos = _next;
        SegmentStart = pos;

        while (true)
        {
            // Segments are separated by a marker: 0xFF, any number of 0xFF fill bytes, then the
            // marker code. Bytes between segments are not allowed, but some writers leave them, so
            // they are skipped rather than rejected.
            while (pos < span.Length && span[pos] != 0xFF)
                pos++;
            while (pos < span.Length && span[pos] == 0xFF)
                pos++;
            if (pos >= span.Length)
                throw NoScan();

            byte marker = span[pos++];

            if (marker == 0x00 || marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue;

            if (marker == EndOfImage)
                throw NoScan();

            if (pos + 2 > span.Length)
                throw Truncated(null);

            int length = BinaryPrimitives.ReadUInt16BigEndian(span[pos..]);
            if (length < 2 || pos + length > span.Length)
                throw Truncated(marker);

            Marker = marker;
            PayloadStart = pos + 2;
            PayloadLength = length - 2;
            _next = pos + length;
            return true;
        }
    }

    private static ImagingException NoScan() =>
        ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG ends before its first scan.");

    private static ImagingException Truncated(byte? marker) => ImagingException.Corrupt(ImageFormat.Jpeg,
        marker is { } m ? $"A JPEG segment (marker 0x{m:X2}) is truncated." : "A JPEG segment is truncated.");
}
