// Ported from libwebp 1.6.0 src/enc/picture_csp_enc.c (ImportYUVAFromRGBA, the non-sharp path
// without dithering), src/enc/picture_tools_enc.c (WebPCleanupTransparentArea, the YUV branch)
// and src/dsp/yuv.h, src/dsp/yuv.c (VP8RGBToY/U/V).
// Copyright 2014 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// libwebp's default RGB to YUV 4:2:0 conversion for lossy encoding: BT.601 limited range with
/// 16-bit fixed point coefficients, and chroma averaged over 2x2 pixels in a gamma compressed
/// (0.8 power) linear space, which keeps colour edges from darkening. With an alpha plane, the
/// average of a 2x2 block that is partly transparent is weighted by alpha, so the colour hidden
/// under transparent pixels does not bleed into the visible ones, and, as libwebp does unless
/// asked for <c>exact</c>, fully transparent areas are flattened so they cost few bits.
/// </summary>
internal static class Vp8EncoderYuv
{
    private const int YuvFix = 16;
    private const int YuvHalf = 1 << (YuvFix - 1);
    private const int GammaTabFix = 7;
    private const int GammaTabScale = 1 << GammaTabFix;
    private const int GammaTabRounder = GammaTabScale >> 1;

    // libwebp's kAlphaFix: its kInvAlpha[a] is (1 << AlphaFix) / a, rounded down, for every a.
    private const int AlphaFix = 19;

    // The side of the blocks WebPCleanupTransparentArea works in (its SIZE).
    private const int CleanupBlock = 8;

    /// <summary>
    /// Converts packed RGB rows to the Y plane (stride <paramref name="width"/>) and the U and V
    /// planes (stride (width + 1) / 2, (height + 1) / 2 rows).
    /// </summary>
    public static void Convert(ReadOnlySpan<byte> rgb, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v)
        => Convert(rgb, [], width, height, y, u, v);

    /// <summary>
    /// As the other overload, with the image's alpha plane (stride <paramref name="width"/>), or
    /// an empty span for an opaque image: chroma is averaged weighted by alpha wherever a 2x2
    /// block is partly transparent, and transparent areas are then cleaned up
    /// (<see cref="CleanupTransparentArea"/>). This is the order libwebp's WebPEncode follows for
    /// a picture handed over as ARGB with <c>exact</c> off: convert, then clean up the YUV planes.
    /// </summary>
    public static void Convert(ReadOnlySpan<byte> rgb, ReadOnlySpan<byte> alpha, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v)
    {
        int uvWidth = (width + 1) >> 1;
        ushort[] rented = ArrayPool<ushort>.Shared.Rent(4 * uvWidth);
        try
        {
            Convert(rgb, alpha, width, height, y, u, v, rented.AsSpan(0, 4 * uvWidth));
            if (!alpha.IsEmpty)
                CleanupTransparentArea(alpha, width, height, y, u, v);
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(rented);
        }
    }

    private static void Convert(ReadOnlySpan<byte> rgb, ReadOnlySpan<byte> alpha, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v, Span<ushort> tmp)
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

            // Opaque rows take the plain average, which is also what the weighted form gives a
            // block whose four alphas are 255 (libwebp's rows_have_alpha).
            if (alpha.IsEmpty || !alpha.Slice(row * width, 2 * width).ContainsAnyExcept((byte)255))
                AccumulateRgb(top, bottom, tmp, width);
            else
                AccumulateRgba(top, bottom, alpha.Slice(row * width, width), alpha.Slice((row + 1) * width, width), tmp, width);
            ConvertRowsToUv(tmp, u.Slice((row >> 1) * uvWidth, uvWidth), v.Slice((row >> 1) * uvWidth, uvWidth));
        }

        if (row < height)
        {
            // The extra last row averages with itself (libwebp's rgb_stride = 0).
            var last = rgb.Slice(row * rgbStride, rgbStride);
            ConvertRowToY(last, y.Slice(row * width, width));
            if (alpha.IsEmpty || !alpha.Slice(row * width, width).ContainsAnyExcept((byte)255))
                AccumulateRgb(last, last, tmp, width);
            else
                AccumulateRgba(last, last, alpha.Slice(row * width, width), alpha.Slice(row * width, width), tmp, width);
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

    // libwebp's AccumulateRGBA: as AccumulateRgb where a block's alphas are all 0 or all 255, and
    // otherwise each sample weighted by its alpha (LinearToGammaWeighted). The fourth value of an
    // output is the summed alpha, which nothing reads.
    private static void AccumulateRgba(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, ReadOnlySpan<byte> alphaTop, ReadOnlySpan<byte> alphaBottom, Span<ushort> dst, int width)
    {
        int i = 0, j = 0;
        for (; i < (width >> 1); i++, j += 6)
        {
            uint a0 = alphaTop[2 * i], a1 = alphaTop[2 * i + 1], a2 = alphaBottom[2 * i], a3 = alphaBottom[2 * i + 1];
            uint a = a0 + a1 + a2 + a3;
            if (a is 4 * 0xFF or 0)
            {
                for (int c = 0; c < 3; c++)
                {
                    dst[4 * i + c] = (ushort)LinearToGamma(
                        GammaToLinear(top[j + c]) + GammaToLinear(top[j + 3 + c]) +
                        GammaToLinear(bottom[j + c]) + GammaToLinear(bottom[j + 3 + c]), 0);
                }
            }
            else
            {
                uint inverse = (1u << AlphaFix) / a;
                for (int c = 0; c < 3; c++)
                {
                    uint sum = a0 * (uint)GammaToLinear(top[j + c]) + a1 * (uint)GammaToLinear(top[j + 3 + c]) +
                        a2 * (uint)GammaToLinear(bottom[j + c]) + a3 * (uint)GammaToLinear(bottom[j + 3 + c]);
                    dst[4 * i + c] = (ushort)LinearToGamma(DivideByAlpha(sum, inverse), 0);
                }
            }

            dst[4 * i + 3] = (ushort)a;
        }

        if ((width & 1) != 0)
        {
            // The last column counts its two samples twice, as libwebp's step of 0 does.
            uint a0 = alphaTop[2 * i], a2 = alphaBottom[2 * i];
            uint a = 2 * (a0 + a2);
            if (a is 4 * 0xFF or 0)
            {
                for (int c = 0; c < 3; c++)
                    dst[4 * i + c] = (ushort)LinearToGamma(GammaToLinear(top[j + c]) + GammaToLinear(bottom[j + c]), 1);
            }
            else
            {
                uint inverse = (1u << AlphaFix) / a;
                for (int c = 0; c < 3; c++)
                {
                    uint sum = 2 * (a0 * (uint)GammaToLinear(top[j + c]) + a2 * (uint)GammaToLinear(bottom[j + c]));
                    dst[4 * i + c] = (ushort)LinearToGamma(DivideByAlpha(sum, inverse), 0);
                }
            }

            dst[4 * i + 3] = (ushort)a;
        }
    }

    // libwebp's DIVIDE_BY_ALPHA with its inverse table: four times sum / a, in 32 bits, which
    // equals the true quotient for almost every pair and must stay as it is where it does not.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DivideByAlpha(uint sum, uint inverse) => (int)((sum * inverse) >> (AlphaFix - 2));

    /// <summary>
    /// libwebp's WebPCleanupTransparentArea for YUV planes, which it applies before coding unless
    /// <c>exact</c> is set. In 8x8 blocks (and the part blocks at the right and bottom): the luma
    /// of the transparent pixels of a partly transparent block becomes the mean luma of its
    /// visible pixels; a fully transparent whole block is flattened, luma and chroma, to the
    /// top-left sample of the first block of its run along the row, so a transparent area is one
    /// flat colour.
    /// </summary>
    internal static void CleanupTransparentArea(ReadOnlySpan<byte> alpha, int width, int height, Span<byte> y, Span<byte> u, Span<byte> v)
    {
        const int size = CleanupBlock, half = CleanupBlock / 2;
        int uvStride = (width + 1) >> 1;
        int row = 0;
        byte flatY = 0, flatU = 0, flatV = 0;
        for (; row + size <= height; row += size)
        {
            int offset = row * width, uvOffset = (row >> 1) * uvStride;
            bool needReset = true;
            int x = 0;
            for (; x + size <= width; x += size)
            {
                if (SmoothenBlock(alpha, y, offset + x, width, size, size))
                {
                    if (needReset)
                    {
                        flatY = y[offset + x];
                        flatU = u[uvOffset + (x >> 1)];
                        flatV = v[uvOffset + (x >> 1)];
                        needReset = false;
                    }

                    for (int k = 0; k < size; k++)
                        y.Slice(offset + k * width + x, size).Fill(flatY);
                    for (int k = 0; k < half; k++)
                    {
                        u.Slice(uvOffset + k * uvStride + (x >> 1), half).Fill(flatU);
                        v.Slice(uvOffset + k * uvStride + (x >> 1), half).Fill(flatV);
                    }
                }
                else
                {
                    needReset = true;
                }
            }

            if (x < width)
                SmoothenBlock(alpha, y, offset + x, width, width - x, size);
        }

        if (row < height)
        {
            int offset = row * width;
            int x = 0;
            for (; x + size <= width; x += size)
                SmoothenBlock(alpha, y, offset + x, width, size, height - row);
            if (x < width)
                SmoothenBlock(alpha, y, offset + x, width, width - x, height - row);
        }
    }

    // libwebp's SmoothenBlock: gives the transparent pixels of a block the mean luma of the
    // others; true when every pixel is transparent, and then nothing is changed.
    private static bool SmoothenBlock(ReadOnlySpan<byte> alpha, Span<byte> luma, int offset, int stride, int width, int height)
    {
        int sum = 0, count = 0;
        for (int row = 0; row < height; row++)
        {
            var a = alpha.Slice(offset + row * stride, width);
            var l = luma.Slice(offset + row * stride, width);
            for (int x = 0; x < a.Length; x++)
            {
                if (a[x] != 0)
                {
                    count++;
                    sum += l[x];
                }
            }
        }

        if (count > 0 && count < width * height)
        {
            byte mean = (byte)(sum / count);
            for (int row = 0; row < height; row++)
            {
                var a = alpha.Slice(offset + row * stride, width);
                var l = luma.Slice(offset + row * stride, width);
                for (int x = 0; x < a.Length; x++)
                {
                    if (a[x] == 0)
                        l[x] = mean;
                }
            }
        }

        return count == 0;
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
