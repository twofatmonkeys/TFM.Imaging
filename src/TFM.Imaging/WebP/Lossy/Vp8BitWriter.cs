// Ported from libwebp 1.6.0 src/utils/bit_writer_utils.c and bit_writer_utils.h (VP8BitWriter).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The VP8 boolean entropy encoder (RFC 6386 section 7), libwebp's VP8BitWriter: bytes of 0xFF are
/// held back as a run until the next byte shows whether a carry has to propagate through them.
/// The output buffer is rented from the shared pool; dispose returns it.
/// </summary>
internal sealed class Vp8BitWriter : IDisposable
{
    private int _range;    // range - 1
    private int _value;
    private int _run;      // number of pending 0xFF bytes
    private int _nbBits;   // number of pending bits
    private byte[] _buffer;
    private int _pos;

    public Vp8BitWriter(int expectedSize)
    {
        _range = 255 - 1;
        _value = 0;
        _run = 0;
        _nbBits = -8;
        _pos = 0;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(expectedSize, 1024));
    }

    /// <summary>The bytes written so far (complete only after <see cref="Finish"/>).</summary>
    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _pos);

    /// <summary>The number of bytes written (VP8BitWriterSize).</summary>
    public int Size => _pos;

    public int PutBit(int bit, int probability)
    {
        int split = (_range * probability) >> 8;
        if (bit != 0)
        {
            _value += split + 1;
            _range -= split + 1;
        }
        else
        {
            _range = split;
        }

        if (_range < 127)
        {
            int shift = Vp8EncoderTables.Norm[_range];
            _range = Vp8EncoderTables.NewRange[_range];
            _value <<= shift;
            _nbBits += shift;
            if (_nbBits > 0)
                Flush();
        }

        return bit;
    }

    public bool PutBit(bool bit, int probability) => PutBit(bit ? 1 : 0, probability) != 0;

    public int PutBitUniform(int bit)
    {
        int split = _range >> 1;
        if (bit != 0)
        {
            _value += split + 1;
            _range -= split + 1;
        }
        else
        {
            _range = split;
        }

        if (_range < 127)
        {
            _range = Vp8EncoderTables.NewRange[_range];
            _value <<= 1;
            _nbBits += 1;
            if (_nbBits > 0)
                Flush();
        }

        return bit;
    }

    public bool PutBitUniform(bool bit) => PutBitUniform(bit ? 1 : 0) != 0;

    /// <summary>Writes <paramref name="nbBits"/> bits of <paramref name="value"/>, most significant first.</summary>
    public void PutBits(uint value, int nbBits)
    {
        for (uint mask = 1u << (nbBits - 1); mask != 0; mask >>= 1)
            PutBitUniform((value & mask) != 0 ? 1 : 0);
    }

    /// <summary>A flag, then the magnitude and the sign (the sign last), as the VP8 headers code it.</summary>
    public void PutSignedBits(int value, int nbBits)
    {
        if (PutBitUniform(value != 0 ? 1 : 0) == 0)
            return;
        if (value < 0)
            PutBits((uint)((-value << 1) | 1), nbBits + 1);
        else
            PutBits((uint)(value << 1), nbBits + 1);
    }

    /// <summary>Pads with zeros and flushes the pending bits (VP8BitWriterFinish).</summary>
    public void Finish()
    {
        PutBits(0, 9 - _nbBits);
        _nbBits = 0;
        Flush();
    }

    private void Flush()
    {
        int s = 8 + _nbBits;
        int bits = _value >> s;
        _value -= bits << s;
        _nbBits -= 8;
        if ((bits & 0xFF) != 0xFF)
        {
            int pos = _pos;
            EnsureCapacity(_run + 1);
            if ((bits & 0x100) != 0 && pos > 0)
                _buffer[pos - 1]++;   // carry over the pending 0xFF bytes

            if (_run > 0)
            {
                byte value = (bits & 0x100) != 0 ? (byte)0x00 : (byte)0xFF;
                for (; _run > 0; _run--)
                    _buffer[pos++] = value;
            }

            _buffer[pos++] = (byte)bits;
            _pos = pos;
        }
        else
        {
            _run++;   // delay writing 0xFF bytes until a carry is ruled out
        }
    }

    private void EnsureCapacity(int extra)
    {
        long needed = (long)_pos + extra;
        if (needed <= _buffer.Length)
            return;
        if (needed > Array.MaxLength)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, "The VP8 partition is too large to encode.");

        int newSize = (int)Math.Min(Array.MaxLength, Math.Max(2L * _buffer.Length, needed));
        var grown = ArrayPool<byte>.Shared.Rent(newSize);
        _buffer.AsSpan(0, _pos).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = grown;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = [];
        if (buffer.Length > 0)
            ArrayPool<byte>.Shared.Return(buffer);
    }
}
