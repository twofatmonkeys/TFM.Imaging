using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>
/// Reads a VP8L bitstream: bytes in order, bits least significant first, with up to 64 bits
/// buffered so a Huffman lookup or a whole literal pixel needs at most one refill.
/// </summary>
/// <remarks>
/// Reading past the end yields zero bits rather than failing on the spot, which keeps the hot
/// paths free of end checks. <see cref="IsOverrun"/> tells whether any of those invented bits
/// were consumed; decoders check it once per row and at the end, which bounds the extra work a
/// truncated stream can cause to one row.
/// </remarks>
internal ref struct Vp8LBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _bits;
    private int _count;

    // Next byte to load. It runs past the end of the data by the number of zero bytes invented
    // to pad a truncated stream.
    private int _pos;

    public Vp8LBitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        Fill();
    }

    /// <summary>Whether more bits were consumed than the data holds.</summary>
    public readonly bool IsOverrun => _pos > _data.Length && (long)(_pos - _data.Length) * 8 > _count;

    /// <summary>Reads <paramref name="n"/> bits, 0 to 24.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int n)
    {
        if (_count < n)
            Fill();
        uint value = (uint)_bits & ((1u << n) - 1);
        _bits >>= n;
        _count -= n;
        return value;
    }

    /// <summary>Makes sure at least <paramref name="n"/> bits (up to 56) are buffered for <see cref="Peek"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ensure(int n)
    {
        if (_count < n)
            Fill();
    }

    /// <summary>The next 32 buffered bits, without consuming them. Call <see cref="Ensure"/> first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint Peek() => (uint)_bits;

    /// <summary>Consumes <paramref name="n"/> bits already made available by <see cref="Ensure"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n)
    {
        _bits >>= n;
        _count -= n;
    }

    /// <summary>Tops the buffer up to at least 56 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Fill()
    {
        if (_pos <= _data.Length - 8)
        {
            // Load eight bytes at once and keep the whole ones that fit. The bits above the new
            // count are the following stream bytes, which the next fill ORs in again unchanged.
            _bits |= BinaryPrimitives.ReadUInt64LittleEndian(_data[_pos..]) << _count;
            _pos += (63 - _count) >> 3;
            _count |= 56;
            return;
        }

        (_bits, _count, _pos) = FillNearEnd(_data, _bits, _count, _pos);
    }

    /// <summary>
    /// The last seven bytes, and the zero bytes after them, one at a time. It takes and returns
    /// the reader's state by value so that a reader held in a local is never passed by reference,
    /// which would force that local out of registers in the decode loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ulong Bits, int Count, int Pos) FillNearEnd(ReadOnlySpan<byte> data, ulong bits, int count, int pos)
    {
        while (count <= 56)
        {
            if (pos < data.Length)
                bits |= (ulong)data[pos] << count;
            pos++;
            count += 8;
        }

        return (bits, count, pos);
    }
}
