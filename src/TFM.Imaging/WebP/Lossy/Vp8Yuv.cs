// Ported from libwebp src/dsp/upsampling.c and src/dsp/yuv.h.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Runtime.CompilerServices;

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
    /// Converts one pair of output rows, libwebp's UpsampleRgbLinePair. <paramref name="topU"/> and
    /// <paramref name="topV"/> are the chroma row above the pair's boundary and
    /// <paramref name="curU"/>, <paramref name="curV"/> the one below; the top row leans 3:1 towards
    /// the first and the bottom row 3:1 towards the second. Pass an empty
    /// <paramref name="bottomY"/> to produce the top row only, as at the image's top and bottom.
    /// </summary>
    public static void UpsampleLinePair(
        ReadOnlySpan<byte> topY, ReadOnlySpan<byte> bottomY,
        ReadOnlySpan<byte> topU, ReadOnlySpan<byte> topV,
        ReadOnlySpan<byte> curU, ReadOnlySpan<byte> curV,
        Span<byte> topDst, Span<byte> bottomDst, int len)
    {
        bool bottom = !bottomY.IsEmpty;
        int lastPixelPair = (len - 1) >> 1;
        int tlU = topU[0], tlV = topV[0];   // top-left sample
        int lU = curU[0], lV = curV[0];     // left sample

        ToRgb(topY[0], (3 * tlU + lU + 2) >> 2, (3 * tlV + lV + 2) >> 2, topDst, 0);
        if (bottom)
            ToRgb(bottomY[0], (3 * lU + tlU + 2) >> 2, (3 * lV + tlV + 2) >> 2, bottomDst, 0);

        for (int x = 1; x <= lastPixelPair; x++)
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
