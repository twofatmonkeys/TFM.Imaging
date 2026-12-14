// Ported from libwebp src/utils/bit_reader_utils.c and bit_reader_inl_utils.h.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The VP8 boolean entropy decoder (RFC 6386 section 7), structured exactly like libwebp's
/// VP8BitReader so that its end of data behaviour, which decides whether a damaged stream is
/// reported as truncated, matches libwebp bit for bit.
/// </summary>
/// <remarks>
/// Reads past the end of the partition yield zero bits once and set <see cref="Eof"/>; callers
/// check it at the same points libwebp does (after each header section, each row of modes, each
/// macroblock of tokens). The decoder never indexes outside its span, so damaged data can only
/// produce wrong values, never an exception.
/// </remarks>
internal ref struct Vp8BoolDecoder
{
    // libwebp's BITS on 64-bit targets: up to 56 bits are cached ahead in _value.
    private const int CacheBits = 56;

    private readonly ReadOnlySpan<byte> _data;
    private readonly int _loadLimit;
    private int _pos;
    private ulong _value;
    private uint _range;   // range - 1, in [126, 254]
    private int _bits;     // number of valid bits left in _value, minus 8

    public Vp8BoolDecoder(ReadOnlySpan<byte> data)
    {
        _data = data;
        // A whole 8-byte read is possible while at least 8 bytes remain.
        _loadLimit = data.Length >= sizeof(ulong) ? data.Length - sizeof(ulong) + 1 : 0;
        _pos = 0;
        _value = 0;
        _range = 255 - 1;
        _bits = -8;
        Eof = false;
        LoadNewBytes();
    }

    /// <summary>Rebuilds a decoder parked with <see cref="Save"/>, over the same data.</summary>
    public Vp8BoolDecoder(ReadOnlySpan<byte> data, in Vp8BoolDecoderState state)
    {
        _data = data;
        _loadLimit = data.Length >= sizeof(ulong) ? data.Length - sizeof(ulong) + 1 : 0;
        _pos = state.Position;
        _value = state.Value;
        _range = state.Range;
        _bits = state.Bits;
        Eof = state.Eof;
    }

    /// <summary>True once the decoder has needed bytes beyond the end of its data.</summary>
    public bool Eof { get; private set; }

    public readonly Vp8BoolDecoderState Save() => new(_pos, _value, _range, _bits, Eof);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetBit(int probability)
    {
        uint range = _range;
        if (_bits < 0)
            LoadNewBytes();

        int pos = _bits;
        uint split = (range * (uint)probability) >> 8;
        uint value = (uint)(_value >> pos);
        int bit;
        if (value > split)
        {
            range -= split;
            _value -= (ulong)(split + 1) << pos;
            bit = 1;
        }
        else
        {
            range = split + 1;
            bit = 0;
        }

        int shift = 7 ^ BitOperations.Log2(range);
        range <<= shift;
        _bits -= shift;
        _range = range - 1;
        return bit;
    }

    /// <summary>
    /// Returns <paramref name="v"/> or its negation, reading the sign at probability one half.
    /// libwebp's branch free form of GetBit(0x80): the range is always renormalised by exactly
    /// one bit here because it never returns to 255 after the first read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSigned(int v)
    {
        if (_bits < 0)
            LoadNewBytes();

        int pos = _bits;
        uint split = _range >> 1;
        uint value = (uint)(_value >> pos);
        int mask = (int)(split - value) >> 31;   // -1 when the bit is 1, else 0
        _bits -= 1;
        _range = (uint)((int)_range + mask) | 1;
        _value -= (ulong)((split + 1) & (uint)mask) << pos;
        return (v ^ mask) - mask;
    }

    /// <summary>Reads an unsigned literal of <paramref name="bits"/> bits, most significant first.</summary>
    public int GetValue(int bits)
    {
        int v = 0;
        while (bits-- > 0)
            v |= GetBit(0x80) << bits;
        return v;
    }

    /// <summary>Reads a magnitude of <paramref name="bits"/> bits followed by a sign bit.</summary>
    public int GetSignedValue(int bits)
    {
        int value = GetValue(bits);
        return GetBit(0x80) != 0 ? -value : value;
    }

    private void LoadNewBytes()
    {
        if (_pos < _loadLimit)
        {
            // Big endian 8-byte read, keeping the first 7 bytes: libwebp's BSwap64 and >> 8.
            ulong bits = BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(_pos)) >> (64 - CacheBits);
            _pos += CacheBits >> 3;
            _value = bits | (_value << CacheBits);
            _bits += CacheBits;
        }
        else
        {
            LoadFinalBytes();
        }
    }

    private void LoadFinalBytes()
    {
        if (_pos < _data.Length)
        {
            _bits += 8;
            _value = _data[_pos++] | (_value << 8);
        }
        else if (!Eof)
        {
            _value <<= 8;
            _bits += 8;
            Eof = true;
        }
        else
        {
            // Keeps shift amounts in range while a caller finishes the macroblock it is on.
            _bits = 0;
        }
    }
}

/// <summary>
/// The position of a token partition's decoder between macroblock rows. Partitions are used in
/// turn, one per row, so each is parked here while the others run.
/// </summary>
internal readonly record struct Vp8BoolDecoderState(int Position, ulong Value, uint Range, int Bits, bool Eof);
