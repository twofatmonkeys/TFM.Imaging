// Ported from libwebp src/dsp/upsampling.c and src/dsp/yuv.h.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// YUV 4:2:0 to RGB conversion exactly as libwebp's default output path: the "fancy" upsampler,
/// which interpolates chroma bilinearly (9-3-3-1 weights) between the four nearest chroma samples,
/// and libwebp's 14-bit fixed point BT.601 conversion.
/// </summary>
internal static class Vp8Yuv
{
    // libwebp's YUV_FIX2: the conversion keeps 6 fractional bits before the final clip.
    private const int Fix2 = 6;
    private const int Mask2 = (256 << Fix2) - 1;

    // _mm_mulhi_epu16 emulation, as libwebp's MultHi.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MultHi(int v, int coeff) => (v * coeff) >> 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clip8(int v) => (v & ~Mask2) == 0 ? (byte)(v >> Fix2) : v < 0 ? (byte)0 : (byte)255;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ToRgb(int y, int u, int v, Span<byte> rgb, int at)
    {
        int luma = MultHi(y, 19077);
        rgb[at] = Clip8(luma + MultHi(v, 26149) - 14234);
        rgb[at + 1] = Clip8(luma - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
        rgb[at + 2] = Clip8(luma + MultHi(u, 33050) - 17685);
    }

    /// <summary>
    /// The chroma of sixteen pixels of the top and of the bottom row of a pair, in pixel order,
    /// from the nine samples of each chroma row starting at <paramref name="at"/>: the vector form
    /// of the loop body below, for one plane.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpsampleChroma(ReadOnlySpan<byte> top, ReadOnlySpan<byte> cur, int at, out Vector128<byte> topRow, out Vector128<byte> bottomRow)
    {
        var tl = Widen8(top, at);
        var t = Widen8(top, at + 1);
        var l = Widen8(cur, at);
        var c = Widen8(cur, at + 1);

        var avg = tl + t + l + c + Vector128.Create((ushort)8);
        var tPlusL = t + l;
        var tlPlusC = tl + c;
        var diag12 = (avg + tPlusL + tPlusL) >> 3;
        var diag03 = (avg + tlPlusC + tlPlusC) >> 3;

        // Each pair gives the pixel left of it then the pixel right of it; narrowing puts the
        // eight left values before the eight right ones, and the shuffle interleaves them.
        topRow = Vector128.Shuffle(Vector128.Narrow((diag12 + tl) >> 1, (diag03 + t) >> 1),
            Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15));
        bottomRow = Vector128.Shuffle(Vector128.Narrow((diag03 + l) >> 1, (diag12 + c) >> 1),
            Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Widen8(ReadOnlySpan<byte> samples, int at) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(samples.Slice(at, 8))).AsByte());

    /// <summary>Converts sixteen pixels and writes their 48 bytes of RGB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ToRgb16(ReadOnlySpan<byte> y, Vector128<byte> u, Vector128<byte> v, Span<byte> rgb)
    {
        var luma = Vector128.Create<byte>(y);
        ToRgb8(Vector128.WidenLower(luma), Vector128.WidenLower(u), Vector128.WidenLower(v), out var r0, out var g0, out var b0);
        ToRgb8(Vector128.WidenUpper(luma), Vector128.WidenUpper(u), Vector128.WidenUpper(v), out var r1, out var g1, out var b1);
        var r = Vector128.Narrow(r0, r1);
        var g = Vector128.Narrow(g0, g1);
        var b = Vector128.Narrow(b0, b1);

        // Interleave the three planes of sixteen into RGB triples. An index with its top bit set
        // gives zero, so each third of the output is the OR of one shuffle per plane.
        (Vector128.Shuffle(r, Vector128.Create((byte)0, 0x80, 0x80, 1, 0x80, 0x80, 2, 0x80, 0x80, 3, 0x80, 0x80, 4, 0x80, 0x80, 5))
            | Vector128.Shuffle(g, Vector128.Create((byte)0x80, 0, 0x80, 0x80, 1, 0x80, 0x80, 2, 0x80, 0x80, 3, 0x80, 0x80, 4, 0x80, 0x80))
            | Vector128.Shuffle(b, Vector128.Create((byte)0x80, 0x80, 0, 0x80, 0x80, 1, 0x80, 0x80, 2, 0x80, 0x80, 3, 0x80, 0x80, 4, 0x80)))
            .CopyTo(rgb);
        (Vector128.Shuffle(r, Vector128.Create((byte)0x80, 0x80, 6, 0x80, 0x80, 7, 0x80, 0x80, 8, 0x80, 0x80, 9, 0x80, 0x80, 10, 0x80))
            | Vector128.Shuffle(g, Vector128.Create((byte)5, 0x80, 0x80, 6, 0x80, 0x80, 7, 0x80, 0x80, 8, 0x80, 0x80, 9, 0x80, 0x80, 10))
            | Vector128.Shuffle(b, Vector128.Create((byte)0x80, 5, 0x80, 0x80, 6, 0x80, 0x80, 7, 0x80, 0x80, 8, 0x80, 0x80, 9, 0x80, 0x80)))
            .CopyTo(rgb[16..]);
        (Vector128.Shuffle(r, Vector128.Create((byte)0x80, 11, 0x80, 0x80, 12, 0x80, 0x80, 13, 0x80, 0x80, 14, 0x80, 0x80, 15, 0x80, 0x80))
            | Vector128.Shuffle(g, Vector128.Create((byte)0x80, 0x80, 11, 0x80, 0x80, 12, 0x80, 0x80, 13, 0x80, 0x80, 14, 0x80, 0x80, 15, 0x80))
            | Vector128.Shuffle(b, Vector128.Create((byte)10, 0x80, 0x80, 11, 0x80, 0x80, 12, 0x80, 0x80, 13, 0x80, 0x80, 14, 0x80, 0x80, 15)))
            .CopyTo(rgb[32..]);
    }

    /// <summary>
    /// <see cref="ToRgb"/> for eight pixels in unsigned 16-bit lanes. Each sum stays below 65536,
    /// and subtracting through a maximum floors a negative result at zero, which is what the
    /// scalar clip does with it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToRgb8(Vector128<ushort> y, Vector128<ushort> u, Vector128<ushort> v,
        out Vector128<ushort> r, out Vector128<ushort> g, out Vector128<ushort> b)
    {
        var luma = MultHi(y, 19077);
        var white = Vector128.Create((ushort)255);

        var offset = Vector128.Create((ushort)14234);
        r = Vector128.Min((Vector128.Max(luma + MultHi(v, 26149), offset) - offset) >> Fix2, white);

        var minus = MultHi(u, 6419) + MultHi(v, 13320);
        g = Vector128.Min((Vector128.Max(luma + Vector128.Create((ushort)8708), minus) - minus) >> Fix2, white);

        offset = Vector128.Create((ushort)17685);
        b = Vector128.Min((Vector128.Max(luma + MultHi(u, 33050), offset) - offset) >> Fix2, white);
    }

    /// <summary>
    /// (v * coeff) >> 8 without leaving 16 bits: the coefficient's high byte times v is a whole
    /// number of 256ths, so only its low byte's product needs the shift.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MultHi(Vector128<ushort> v, int coeff) =>
        v * Vector128.Create((ushort)(coeff >> 8)) + ((v * Vector128.Create((ushort)(coeff & 0xFF))) >> 8);

    /// <summary>
    /// Converts one pair of output rows, libwebp's UpsampleRgbLinePair. <paramref name="topU"/> and
    /// <paramref name="topV"/> are the chroma row above the pair's boundary and
    /// <paramref name="curU"/>, <paramref name="curV"/> the one below; the top row leans 3:1 towards
    /// the first and the bottom row 3:1 towards the second. Pass an empty
    /// <paramref name="bottomY"/> to produce the top row only, as at the image's top and bottom.
    /// <paramref name="vectorised"/> converts sixteen pixels a step where a row is long enough.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void UpsampleLinePair(
        ReadOnlySpan<byte> topY, ReadOnlySpan<byte> bottomY,
        ReadOnlySpan<byte> topU, ReadOnlySpan<byte> topV,
        ReadOnlySpan<byte> curU, ReadOnlySpan<byte> curV,
        Span<byte> topDst, Span<byte> bottomDst, int len, bool vectorised)
    {
        bool bottom = !bottomY.IsEmpty;
        int lastPixelPair = (len - 1) >> 1;
        int tlU = topU[0], tlV = topV[0];   // top-left sample
        int lU = curU[0], lV = curV[0];     // left sample

        ToRgb(topY[0], (3 * tlU + lU + 2) >> 2, (3 * tlV + lV + 2) >> 2, topDst, 0);
        if (bottom)
            ToRgb(bottomY[0], (3 * lU + tlU + 2) >> 2, (3 * lV + tlV + 2) >> 2, bottomDst, 0);

        int x = 1;
        if (vectorised)
        {
            // Eight chroma pairs, so sixteen pixels of each row, per step.
            for (; x + 7 <= lastPixelPair; x += 8)
            {
                UpsampleChroma(topU, curU, x - 1, out var topRowU, out var bottomRowU);
                UpsampleChroma(topV, curV, x - 1, out var topRowV, out var bottomRowV);
                ToRgb16(topY.Slice(2 * x - 1, 16), topRowU, topRowV, topDst.Slice(3 * (2 * x - 1), 48));
                if (bottom)
                    ToRgb16(bottomY.Slice(2 * x - 1, 16), bottomRowU, bottomRowV, bottomDst.Slice(3 * (2 * x - 1), 48));
            }

            tlU = topU[x - 1];
            tlV = topV[x - 1];
            lU = curU[x - 1];
            lV = curV[x - 1];
        }

        for (; x <= lastPixelPair; x++)
        {
            int tU = topU[x], tV = topV[x];   // top sample
            int u = curU[x], v = curV[x];     // sample

            // libwebp packs U and V into one 32-bit word; the lanes never carry into each other,
            // so computing them separately gives the same values.
            int avgU = tlU + tU + lU + u + 8;
            int avgV = tlV + tV + lV + v + 8;
            int diag12U = (avgU + 2 * (tU + lU)) >> 3;
            int diag12V = (avgV + 2 * (tV + lV)) >> 3;
            int diag03U = (avgU + 2 * (tlU + u)) >> 3;
            int diag03V = (avgV + 2 * (tlV + v)) >> 3;

            int left = 3 * (2 * x - 1);
            ToRgb(topY[2 * x - 1], (diag12U + tlU) >> 1, (diag12V + tlV) >> 1, topDst, left);
            ToRgb(topY[2 * x], (diag03U + tU) >> 1, (diag03V + tV) >> 1, topDst, left + 3);
            if (bottom)
            {
                ToRgb(bottomY[2 * x - 1], (diag03U + lU) >> 1, (diag03V + lV) >> 1, bottomDst, left);
                ToRgb(bottomY[2 * x], (diag12U + u) >> 1, (diag12V + v) >> 1, bottomDst, left + 3);
            }

            tlU = tU;
            tlV = tV;
            lU = u;
            lV = v;
        }

        if ((len & 1) == 0)
        {
            int last = 3 * (len - 1);
            ToRgb(topY[len - 1], (3 * tlU + lU + 2) >> 2, (3 * tlV + lV + 2) >> 2, topDst, last);
            if (bottom)
                ToRgb(bottomY[len - 1], (3 * lU + tlU + 2) >> 2, (3 * lV + tlV + 2) >> 2, bottomDst, last);
        }
    }
}
