using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// A Huffman table from a DHT segment, built as libjpeg's jdhuff.c builds its derived tables:
/// canonical codes, the largest code of each length for the slow path, and a 9-bit lookahead
/// table that decodes most codes in one step.
/// </summary>
internal sealed class JpegHuffmanTable
{
    private const int LookaheadBits = 9;

    /// <summary>Code length in the high byte and symbol in the low byte, or 0 for a code longer than the lookahead.</summary>
    private readonly ushort[] _fast = new ushort[1 << LookaheadBits];

    /// <summary>The largest code of each length, or -1 when the length has none; index 17 is a sentinel.</summary>
    private readonly int[] _maxCode = new int[18];

    /// <summary>Added to a code of each length to give the index of its symbol.</summary>
    private readonly int[] _valueOffset = new int[18];

    private readonly byte[] _values = new byte[256];

    private JpegHuffmanTable()
    {
    }

    /// <summary>
    /// Builds a table from the 16 code counts and the symbols. Throws when the counts claim more
    /// symbols than 256 or more codes of a length than the length can hold.
    /// </summary>
    public static JpegHuffmanTable Build(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
    {
        var table = new JpegHuffmanTable();
        values.CopyTo(table._values);

        int code = 0, index = 0;
        for (int length = 1; length <= 16; length++)
        {
            int count = counts[length - 1];
            if (count == 0)
            {
                table._maxCode[length] = -1;
            }
            else
            {
                table._valueOffset[length] = index - code;
                for (int i = 0; i < count; i++, index++, code++)
                {
                    if (code >= 1 << length)
                        throw Corrupt("A JPEG Huffman table has more codes of one length than the length allows.");
                    if (length <= LookaheadBits)
                    {
                        // Every lookahead value that starts with this code decodes to it.
                        int shift = LookaheadBits - length;
                        ushort entry = (ushort)(length << 8 | values[index]);
                        table._fast.AsSpan(code << shift, 1 << shift).Fill(entry);
                    }
                }

                table._maxCode[length] = code - 1;
            }

            if (code > 1 << length)
                throw Corrupt("A JPEG Huffman table has more codes of one length than the length allows.");
            code <<= 1;
        }

        table._maxCode[17] = int.MaxValue;
        return table;
    }

    /// <summary>Decodes one symbol.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decode(ref JpegBitReader bits)
    {
        bits.Ensure(16);
        int entry = _fast[bits.Peek(LookaheadBits)];
        if (entry != 0)
        {
            bits.Skip(entry >> 8);
            return entry & 0xFF;
        }

        return DecodeLong(ref bits);
    }

    /// <summary>A code longer than the lookahead, by the largest code of each length.</summary>
    private int DecodeLong(ref JpegBitReader bits)
    {
        for (int length = LookaheadBits + 1; length <= 16; length++)
        {
            int code = bits.Peek(length);
            if (code <= _maxCode[length])
            {
                bits.Skip(length);
                return _values[code + _valueOffset[length]];
            }
        }

        throw Corrupt("The JPEG scan holds a code that is not in its Huffman table.");
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Jpeg, message);
}

/// <summary>
/// Reads the bits of a scan's entropy coded data: stuffed 0xFF 0x00 pairs give 0xFF, and a marker
/// ends the data. Past a marker the reader supplies zeros, as libjpeg does for scan data that
/// stops early; past the end of the file it supplies zeros only to look ahead, and consuming them
/// means the file is truncated (<see cref="CheckNotPastEnd"/>).
/// </summary>
internal ref struct JpegBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;
    private ulong _buffer;
    private int _count;
    private int _zerosAtEnd;
    private int _zerosAtMarker;
    private bool _atMarker;

    public JpegBitReader(ReadOnlySpan<byte> data, int position)
    {
        _data = data;
        _position = position;
    }

    /// <summary>The position of the first byte not yet read: after a scan, where its marker starts.</summary>
    public readonly int Position => _position;

    /// <summary>
    /// Whether the zeros supplied after a marker have been consumed: the scan data ran out, and
    /// libjpeg leaves every later block of the scan, up to a restart, with no coefficients.
    /// </summary>
    public readonly bool Insufficient => _zerosAtMarker > _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ensure(int bits)
    {
        if (_count < bits)
            Refill();
    }

    private void Refill()
    {
        // Eight bytes at once when none of them is 0xFF, which is nearly always: the same bytes
        // the loop below would take one at a time.
        int bytes = (64 - _count) >> 3;
        if (!_atMarker && bytes > 0 && _position <= _data.Length - 8)
        {
            ulong next = BinaryPrimitives.ReadUInt64BigEndian(_data[_position..]);
            if (((~next - 0x0101010101010101) & next & 0x8080808080808080) == 0)
            {
                _buffer = bytes == 8 ? next : _buffer << (8 * bytes) | next >> (64 - 8 * bytes);
                _position += bytes;
                _count += 8 * bytes;
                return;
            }
        }

        while (_count <= 56)
        {
            int b = 0;
            if (_atMarker)
            {
                _zerosAtMarker += 8;
            }
            else if (_position >= _data.Length)
            {
                _zerosAtEnd += 8;
            }
            else
            {
                b = _data[_position];
                if (b != 0xFF)
                {
                    _position++;
                }
                else
                {
                    // 0xFF, any further 0xFF fill bytes, then 0x00 for a stuffed 0xFF or a marker code.
                    int next = _position + 1;
                    while (next < _data.Length && _data[next] == 0xFF)
                        next++;
                    if (next < _data.Length && _data[next] == 0)
                    {
                        _position = next + 1;
                    }
                    else if (next < _data.Length)
                    {
                        _atMarker = true;
                        _zerosAtMarker += 8;
                        b = 0;
                    }
                    else
                    {
                        _position = _data.Length;
                        _zerosAtEnd += 8;
                        b = 0;
                    }
                }
            }

            _buffer = _buffer << 8 | (uint)b;
            _count += 8;
        }
    }

    public readonly int Peek(int bits) => (int)(_buffer >> (_count - bits)) & ((1 << bits) - 1);

    public void Skip(int bits) => _count -= bits;

    public int Bits(int bits)
    {
        Ensure(bits);
        int value = Peek(bits);
        _count -= bits;
        return value;
    }

    public bool Bit()
    {
        Ensure(1);
        _count--;
        return ((_buffer >> _count) & 1) != 0;
    }

    /// <summary>Reads <paramref name="size"/> bits as a signed magnitude (the JPEG EXTEND procedure).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Receive(int size)
    {
        if (size == 0)
            return 0;
        if (size > 16)
            ThrowTooManyBits(size);

        // A value whose top bit is clear is negative: the sign mask adds 1 - 2^size to it.
        int value = Bits(size);
        return value + (((value >> (size - 1)) - 1) & (1 - (1 << size)));
    }

    private static void ThrowTooManyBits(int size) =>
        throw ImagingException.Corrupt(ImageFormat.Jpeg, $"A JPEG coefficient claims {size} bits; at most 16 are possible.");

    /// <summary>Throws when bits beyond the end of the file have been consumed.</summary>
    public readonly void CheckNotPastEnd()
    {
        if (_zerosAtEnd > _count)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG scan data is truncated.");
    }

    /// <summary>
    /// Drops the bits left in the buffer and reads the restart marker that must follow:
    /// RST0 to RST7, numbered <paramref name="expected"/>.
    /// </summary>
    public void Restart(int expected)
    {
        CheckNotPastEnd();
        _buffer = 0;
        _count = 0;
        _zerosAtEnd = 0;
        _zerosAtMarker = 0;
        _atMarker = false;

        int pos = _position;
        while (pos < _data.Length && _data[pos] != 0xFF)
            pos++;
        while (pos < _data.Length && _data[pos] == 0xFF)
            pos++;
        if (pos >= _data.Length)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG scan data is truncated before a restart marker.");
        if (_data[pos] != 0xD0 + (expected & 7))
            throw ImagingException.Corrupt(ImageFormat.Jpeg, $"The JPEG has marker 0x{_data[pos]:X2} where restart marker RST{expected & 7} belongs.");
        _position = pos + 1;
    }
}
