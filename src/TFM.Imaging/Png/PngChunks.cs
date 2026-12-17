using System.Buffers.Binary;

namespace TFM.Imaging.Png;

/// <summary>
/// Walks a PNG's chunks from its signature to IEND: the one walk the decoder, the metadata reader
/// and the metadata rewriter all use, so they cannot disagree about where a chunk is.
/// </summary>
/// <remarks>
/// CRCs are not verified: every read is bounds checked, so a damaged chunk cannot do harm, and
/// checking them would cost a pass over the whole file for no gain in safety. Data that stops
/// without an IEND chunk ends the walk quietly; a chunk that does not fit throws.
/// </remarks>
internal ref struct PngChunks
{
    public const uint Iend = 0x49454E44;

    private readonly ReadOnlySpan<byte> _data;
    private int _next;

    /// <exception cref="ImagingException">The data does not start with the PNG signature.</exception>
    public PngChunks(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || !data[..8].SequenceEqual(ImageDecoder.PngSignature))
            throw ImagingException.Corrupt(ImageFormat.Png, "The data does not start with the PNG signature.");

        _data = data;
        _next = 8;
    }

    /// <summary>The current chunk's type, its four letters as a big-endian number.</summary>
    public uint Type { get; private set; }

    /// <summary>Where the payload starts, after the length and the type.</summary>
    public int PayloadStart { get; private set; }

    /// <summary>The payload's length.</summary>
    public int PayloadLength { get; private set; }

    /// <summary>Where the chunk starts, at its length field.</summary>
    public readonly int ChunkStart => PayloadStart - 8;

    /// <summary>Where the chunk ends, after its CRC.</summary>
    public readonly int ChunkEnd => PayloadStart + PayloadLength + 4;

    /// <summary>The current chunk's payload.</summary>
    public readonly ReadOnlySpan<byte> Payload => _data.Slice(PayloadStart, PayloadLength);

    /// <summary>Moves to the next chunk. Nothing follows IEND.</summary>
    /// <exception cref="ImagingException">A chunk is truncated or has an invalid type code.</exception>
    public bool MoveNext()
    {
        var span = _data;
        int pos = _next;
        if (pos >= span.Length)
            return false;

        if (span.Length - pos < 12)
            throw ImagingException.Corrupt(ImageFormat.Png, "A PNG chunk is truncated.");

        uint length = BinaryPrimitives.ReadUInt32BigEndian(span[pos..]);
        uint type = BinaryPrimitives.ReadUInt32BigEndian(span[(pos + 4)..]);
        if (length > (uint)(span.Length - pos - 12))
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG chunk {TypeName(type)} is truncated.");
        if (!IsChunkType(type))
            throw ImagingException.Corrupt(ImageFormat.Png, "A PNG chunk has an invalid type code.");

        Type = type;
        PayloadStart = pos + 8;
        PayloadLength = (int)length;
        _next = type == Iend ? span.Length : ChunkEnd;
        return true;
    }

    public static bool IsChunkType(uint type)
    {
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            uint c = (type >> shift) & 0xFF;
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
                return false;
        }

        return true;
    }

    public static string TypeName(uint type) => IsChunkType(type)
        ? string.Create(4, type, static (chars, t) =>
        {
            for (int i = 0; i < 4; i++)
                chars[i] = (char)((t >> (24 - 8 * i)) & 0xFF);
        })
        : $"0x{type:X8}";
}
