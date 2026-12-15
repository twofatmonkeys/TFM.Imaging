// The LSB-first bit writer of the VP8L bitstream, with the reset, clone and swap libwebp's
// src/utils/bit_writer_utils.c gives the lossless encoder for trying alternatives (BSD-3-Clause,
// see THIRD-PARTY-NOTICES.txt).

using System.Buffers;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>
/// Writes bits least significant first into a pooled, growing byte buffer. Whole bytes are
/// written out as soon as 32 bits are pending, so <see cref="NumBytes"/> is the size the stream
/// would have if it ended now, which is how the encoder compares alternatives.
/// </summary>
internal sealed class Vp8LBitWriter : IDisposable
{
    private byte[] _buffer;
    private int _length;
    private ulong _bits;
    private int _used;

    public Vp8LBitWriter(int capacity) => _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(capacity, 256));

    /// <summary>A position to come back to with <see cref="Reset"/>.</summary>
    public readonly record struct Mark(int Length, ulong Bits, int Used);

    /// <summary>The bytes written so far, the pending partial byte included.</summary>
    public int NumBytes => _length + ((_used + 7) >> 3);

    public Mark Position => new(_length, _bits, _used);

    /// <summary>Goes back to <paramref name="mark"/>; the bytes before it must still be this writer's.</summary>
    public void Reset(Mark mark)
    {
        _length = mark.Length;
        _bits = mark.Bits;
        _used = mark.Used;
    }

    /// <summary>Writes the low <paramref name="count"/> bits of <paramref name="bits"/>, up to 32.</summary>
    public void PutBits(uint bits, int count)
    {
        if (count == 0)
            return;
        if (_used >= 32)
            Flush32();
        _bits |= (ulong)bits << _used;
        _used += count;
    }

    private void Flush32()
    {
        Ensure(4);
        uint low = (uint)_bits;
        _buffer[_length] = (byte)low;
        _buffer[_length + 1] = (byte)(low >> 8);
        _buffer[_length + 2] = (byte)(low >> 16);
        _buffer[_length + 3] = (byte)(low >> 24);
        _length += 4;
        _bits >>= 32;
        _used -= 32;
    }

    private void Ensure(int extra)
    {
        if (_length + extra <= _buffer.Length)
            return;
        var grown = ArrayPool<byte>.Shared.Rent(Math.Max(_length + extra, _buffer.Length * 2));
        _buffer.AsSpan(0, _length).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = grown;
    }

    /// <summary>Makes this writer a copy of <paramref name="source"/>.</summary>
    public void CopyFrom(Vp8LBitWriter source)
    {
        _length = 0;
        Ensure(source._length);
        source._buffer.AsSpan(0, source._length).CopyTo(_buffer);
        _length = source._length;
        _bits = source._bits;
        _used = source._used;
    }

    /// <summary>Exchanges the contents of two writers.</summary>
    public void Swap(Vp8LBitWriter other)
    {
        (_buffer, other._buffer) = (other._buffer, _buffer);
        (_length, other._length) = (other._length, _length);
        (_bits, other._bits) = (other._bits, _bits);
        (_used, other._used) = (other._used, _used);
    }

    /// <summary>Pads the last byte with zeros and returns the whole stream.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        Ensure(8);
        while (_used > 0)
        {
            _buffer[_length++] = (byte)_bits;
            _bits >>= 8;
            _used -= 8;
        }

        _used = 0;
        _bits = 0;
        return _buffer.AsSpan(0, _length);
    }

    public void Dispose()
    {
        if (_buffer.Length > 0)
            ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
        _length = 0;
    }
}
