// Ported from libwebp 1.6.0 src/enc/picture_csp_enc.c (ImportYUVAFromRGBA, the non-sharp path
// without dithering or alpha) and src/dsp/yuv.h, src/dsp/yuv.c (VP8RGBToY/U/V).
// Copyright 2014 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// libwebp's default RGB to YUV 4:2:0 conversion for lossy encoding: BT.601 limited range with
/// 16-bit fixed point coefficients, and chroma averaged over 2x2 pixels in a gamma compressed
/// (0.8 power) linear space, which keeps colour edges from darkening.
/// </summary>
internal static class Vp8EncoderYuv
{
    private const int YuvFix = 16;
    private const int YuvHalf = 1 << (YuvFix - 1);
    private const int GammaTabFix = 7;
    private const int GammaTabScale = 1 << GammaTabFix;
    private const int GammaTabRounder = GammaTabScale >> 1;

    /// <summary>
    /// Converts packed RGB rows to the Y plane (stride <paramref name="width"/>) and the U and V
    /// planes (stride (width + 1) / 2, (height + 1) / 2 rows).
    /// </summary>
    public static void Convert(ReadOnlySpan<byte> rgb, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v)
    {
        int uvWidth = (width + 1) >> 1;
        ushort[] rented = ArrayPool<ushort>.Shared.Rent(4 * uvWidth);
        try
        {
            Convert(rgb, width, height, y, u, v, rented.AsSpan(0, 4 * uvWidth));
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(rented);
        }
    }

    private static void Convert(ReadOnlySpan<byte> rgb, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v, Span<ushort> tmp)
    {
        int rgbStride = 3 * width;
        int uvWidth = (width + 1) >> 1;
        int row = 0;
        for (; row + 1 < height; row += 2)
        {
            var top = rgb.Slice(row * rgbStride, rgbStride);
            var bottom = rgb.Slice((row + 1) * rgbStride, rgbStride);
            ConvertRowToY(top, y.Slice(row * width, width));
            ConvertRowToY(bottom, y.Slice((row + 1) * width, width));
            AccumulateRgb(top, bottom, tmp, width);
            ConvertRowsToUv(tmp, u.Slice((row >> 1) * uvWidth, uvWidth), v.Slice((row >> 1) * uvWidth, uvWidth));
        }

        if (row < height)
        {
            // The extra last row averages with itself (libwebp's rgb_stride = 0).
            var last = rgb.Slice(row * rgbStride, rgbStride);
            ConvertRowToY(last, y.Slice(row * width, width));
            AccumulateRgb(last, last, tmp, width);
            ConvertRowsToUv(tmp, u.Slice((row >> 1) * uvWidth, uvWidth), v.Slice((row >> 1) * uvWidth, uvWidth));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RgbToY(int r, int g, int b) => (16839 * r + 33059 * g + 6420 * b + YuvHalf + (16 << YuvFix)) >> YuvFix;

    // r, g and b are four times the 8-bit scale here, so the rounding and the offset are too.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RgbToU(int r, int g, int b) => ClipUv(-9719 * r - 19081 * g + 28800 * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RgbToV(int r, int g, int b) => ClipUv(28800 * r - 24116 * g - 4684 * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClipUv(int uv)
    {
        uv = (uv + (YuvHalf << 2) + (128 << (YuvFix + 2))) >> (YuvFix + 2);
        return (uv & ~0xFF) == 0 ? uv : uv < 0 ? 0 : 255;
    }

    private static void ConvertRowToY(ReadOnlySpan<byte> rgb, Span<byte> y)
    {
        for (int i = 0, j = 0; i < y.Length; i++, j += 3)
            y[i] = (byte)RgbToY(rgb[j], rgb[j + 1], rgb[j + 2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GammaToLinear(byte v) => Vp8EncoderTables.GammaToLinear[v];

    // Interpolates the linear to gamma table; the result is in 4x 8-bit scale.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LinearToGamma(int baseValue, int shift)
    {
        int v = baseValue << shift;
        int tabPos = v >> (GammaTabFix + 2);
        int x = v & ((GammaTabScale << 2) - 1);
        var table = Vp8EncoderTables.LinearToGamma;
        int y = table[tabPos + 1] * x + table[tabPos] * ((GammaTabScale << 2) - x);
        return (y + GammaTabRounder) >> GammaTabFix;
    }

    // Averages each 2x2 block of the two rows into 4 values per output (R, G, B, unused), as
    // libwebp's AccumulateRGB; an odd last column averages its two samples, counted twice.
    private static void AccumulateRgb(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, Span<ushort> dst, int width)
    {
        int i = 0, j = 0;
        for (; i < (width >> 1); i++, j += 6)
        {
            for (int c = 0; c < 3; c++)
            {
                dst[4 * i + c] = (ushort)LinearToGamma(
                    GammaToLinear(top[j + c]) + GammaToLinear(top[j + 3 + c]) +
                    GammaToLinear(bottom[j + c]) + GammaToLinear(bottom[j + 3 + c]), 0);
            }
        }

        if ((width & 1) != 0)
        {
            for (int c = 0; c < 3; c++)
                dst[4 * i + c] = (ushort)LinearToGamma(GammaToLinear(top[j + c]) + GammaToLinear(bottom[j + c]), 1);
        }
    }

    private static void ConvertRowsToUv(ReadOnlySpan<ushort> rgb, Span<byte> u, Span<byte> v)
    {
        for (int i = 0; i < u.Length; i++)
        {
            int r = rgb[4 * i], g = rgb[4 * i + 1], b = rgb[4 * i + 2];
            u[i] = (byte)RgbToU(r, g, b);
            v[i] = (byte)RgbToV(r, g, b);
        }
    }
}
