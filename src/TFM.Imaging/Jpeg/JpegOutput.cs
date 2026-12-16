using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Turns decoded component planes into output rows: upsampling as libjpeg-turbo's jdsample.c
/// does (fancy, triangle-filtered upsampling for 2:1 ratios, replication otherwise), then colour
/// conversion as jdcolor.c does, with its fixed-point tables.
/// </summary>
internal static class JpegOutput
{
    private const int ScaleBits = 16;
    private const int OneHalf = 1 << (ScaleBits - 1);

    // jdcolor.c, build_ycc_rgb_table: Cr to R, Cb to B, and the two parts of G, per sample value.
    private static readonly int[] CrToR = new int[256];
    private static readonly int[] CbToB = new int[256];
    private static readonly int[] CrToG = new int[256];
    private static readonly int[] CbToG = new int[256];

    static JpegOutput()
    {
        for (int i = 0, x = -128; i < 256; i++, x++)
        {
            CrToR[i] = (91881 * x + OneHalf) >> ScaleBits;   // FIX(1.40200)
            CbToB[i] = (116130 * x + OneHalf) >> ScaleBits;  // FIX(1.77200)
            CrToG[i] = -46802 * x;                            // -FIX(0.71414)
            CbToG[i] = -22554 * x + OneHalf;                  // -FIX(0.34414), with the rounding
        }
    }

    private enum Upsampling
    {
        None,
        H2V1Fancy,
        H1V2Fancy,
        H2V2Fancy,
        Replicate
    }

    public static DecodedImage Build(JpegFrame frame, JpegColourSpace space, Resolution resolution, ExifData? exif)
    {
        int width = frame.OutputWidth, height = frame.OutputHeight, count = frame.Components.Length;
        var components = frame.Components;
        var methods = new Upsampling[count];
        var hExpand = new int[count];
        var vExpand = new int[count];
        int rowLength = 0;
        for (int c = 0; c < count; c++)
        {
            (methods[c], hExpand[c], vExpand[c]) = Choose(frame, components[c]);
            rowLength = Math.Max(rowLength, components[c].Width * hExpand[c]);
        }

        var pixels = PooledBuffer.Rent(width * height * count);
        try
        {
            using var rows = PooledBuffer.Rent(rowLength * count);
            using var sums = PooledBuffer.Rent(rowLength * sizeof(int));
            var colSums = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(sums.Span);
            var output = pixels.Span;
            for (int y = 0; y < height; y++)
            {
                var a = rows.Span[..rowLength];
                var b = count > 1 ? rows.Span.Slice(rowLength, rowLength) : default;
                var c2 = count > 2 ? rows.Span.Slice(2 * rowLength, rowLength) : default;
                var d = count > 3 ? rows.Span.Slice(3 * rowLength, rowLength) : default;

                var r0 = Row(components[0], methods[0], hExpand[0], vExpand[0], y, a, colSums);
                var target = output.Slice(y * width * count, width * count);
                switch (count)
                {
                    case 1:
                        r0[..width].CopyTo(target);
                        break;
                    case 3:
                    {
                        var r1 = Row(components[1], methods[1], hExpand[1], vExpand[1], y, b, colSums);
                        var r2 = Row(components[2], methods[2], hExpand[2], vExpand[2], y, c2, colSums);
                        if (space == JpegColourSpace.Rgb)
                            Interleave(r0, r1, r2, target, width);
                        else
                            YccToRgb(r0, r1, r2, target, width, 3);
                        break;
                    }
                    default:
                    {
                        var r1 = Row(components[1], methods[1], hExpand[1], vExpand[1], y, b, colSums);
                        var r2 = Row(components[2], methods[2], hExpand[2], vExpand[2], y, c2, colSums);
                        var r3 = Row(components[3], methods[3], hExpand[3], vExpand[3], y, d, colSums);
                        FourComponents(r0, r1, r2, r3, target, width, space);
                        break;
                    }
                }
            }

            var colour = count switch
            {
                1 => ColourModel.Grey,
                3 => ColourModel.Rgb,
                _ => ColourModel.Cmyk
            };
            var image = new DecodedImage(ImageFormat.Jpeg, width, height, colour, 8, pixels, resolution: resolution, exif: exif);
            pixels = null;
            return image;
        }
        finally
        {
            pixels?.Dispose();
        }
    }

    /// <summary>
    /// The upsampling libjpeg-turbo picks for a component (jdsample.c, jinit_upsampler). Fancy
    /// upsampling is off at 1/8 size, and the 2:1 horizontal cases need more than 2 columns.
    /// </summary>
    private static (Upsampling Method, int HExpand, int VExpand) Choose(JpegFrame frame, JpegComponent c)
    {
        int hIn = c.H * c.BlockSize / frame.Scale;
        int vIn = c.V * c.BlockSize / frame.Scale;
        int hOut = frame.MaxH, vOut = frame.MaxV;
        bool fancy = frame.Scale > 1;

        if (hOut % hIn != 0 || vOut % vIn != 0)
            throw ImagingException.Unsupported(ImageFormat.Jpeg, "The JPEG's sampling factors are not whole multiples of each other.");

        int hExpand = hOut / hIn, vExpand = vOut / vIn;
        if (hExpand == 1 && vExpand == 1)
            return (Upsampling.None, 1, 1);
        if (hExpand == 2 && vExpand == 1)
            return (fancy && c.Width > 2 ? Upsampling.H2V1Fancy : Upsampling.Replicate, 2, 1);
        if (hExpand == 1 && vExpand == 2 && fancy)
            return (Upsampling.H1V2Fancy, 1, 2);
        if (hExpand == 2 && vExpand == 2)
            return (fancy && c.Width > 2 ? Upsampling.H2V2Fancy : Upsampling.Replicate, 2, 2);
        return (Upsampling.Replicate, hExpand, vExpand);
    }

    /// <summary>
    /// Output row <paramref name="y"/> of a component at full resolution. Rows above the first and
    /// below the last repeat them, as libjpeg's context rows do.
    /// </summary>
    private static ReadOnlySpan<byte> Row(JpegComponent c, Upsampling method, int hExpand, int vExpand, int y,
        Span<byte> scratch, Span<int> colSums)
    {
        var plane = c.Plane!.Span;
        int stride = c.PlaneStride, w = c.Width, last = c.Height - 1;

        switch (method)
        {
            case Upsampling.None:
                return plane.Slice(y * stride, w);

            case Upsampling.H2V1Fancy:
            {
                var input = plane.Slice(y * stride, w);
                for (int x = 0; x < w; x++)
                {
                    int here = input[x] * 3;
                    scratch[2 * x] = (byte)((here + input[Math.Max(x - 1, 0)] + 1) >> 2);
                    scratch[2 * x + 1] = (byte)((here + input[Math.Min(x + 1, w - 1)] + 2) >> 2);
                }

                return scratch;
            }

            case Upsampling.H1V2Fancy:
            {
                int iy = y >> 1;
                bool below = (y & 1) != 0;
                var input = plane.Slice(iy * stride, w);
                var near = plane.Slice((below ? Math.Min(iy + 1, last) : Math.Max(iy - 1, 0)) * stride, w);
                int bias = below ? 2 : 1;
                for (int x = 0; x < w; x++)
                    scratch[x] = (byte)((input[x] * 3 + near[x] + bias) >> 2);
                return scratch;
            }

            case Upsampling.H2V2Fancy:
            {
                int iy = y >> 1;
                bool below = (y & 1) != 0;
                var input = plane.Slice(iy * stride, w);
                var near = plane.Slice((below ? Math.Min(iy + 1, last) : Math.Max(iy - 1, 0)) * stride, w);
                for (int x = 0; x < w; x++)
                    colSums[x] = input[x] * 3 + near[x];
                for (int x = 0; x < w; x++)
                {
                    int here = colSums[x] * 3;
                    scratch[2 * x] = (byte)((here + colSums[Math.Max(x - 1, 0)] + 8) >> 4);
                    scratch[2 * x + 1] = (byte)((here + colSums[Math.Min(x + 1, w - 1)] + 7) >> 4);
                }

                return scratch;
            }

            default:
            {
                var input = plane.Slice(y / vExpand * stride, w);
                for (int x = 0, o = 0; x < w; x++)
                {
                    byte value = input[x];
                    for (int e = 0; e < hExpand; e++)
                        scratch[o++] = value;
                }

                return scratch;
            }
        }
    }

    private static void Interleave(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, Span<byte> target, int width)
    {
        for (int x = 0, o = 0; x < width; x++, o += 3)
        {
            target[o] = r[x];
            target[o + 1] = g[x];
            target[o + 2] = b[x];
        }
    }

    /// <summary>jdcolor.c, ycc_rgb_convert: writes R, G, B every <paramref name="step"/> bytes.</summary>
    private static void YccToRgb(ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, Span<byte> target, int width, int step) =>
        YccToRgb(y, cb, cr, target, width, step, Vector128.IsHardwareAccelerated);

    /// <summary>
    /// As above, with the vector path switched off when <paramref name="vectorised"/> is false,
    /// for tests. The vector path works out what the tables hold (each is one multiply, a rounding
    /// term and a shift) for eight pixels a step, or four on 128-bit hardware. With a step of 4 it
    /// writes zero to the fourth byte of each pixel, which the caller fills afterwards.
    /// </summary>
    internal static void YccToRgb(ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, Span<byte> target, int width, int step, bool vectorised)
    {
        int x = 0;
        if (vectorised)
        {
            y = y[..width];
            cb = cb[..width];
            cr = cr[..width];
            target = target[..(width * step)];
            if (Vector256.IsHardwareAccelerated)
            {
                // A step stores whole vectors: 32 bytes for 8 pixels of 4, 16 bytes twice for 8 pixels of 3.
                for (; x + 8 <= width && x * step + (step == 4 ? 32 : 28) <= target.Length; x += 8)
                {
                    var luma = Widen8(y, x);
                    var blue = Widen8(cb, x) - Vector256.Create(128);
                    var red = Widen8(cr, x) - Vector256.Create(128);
                    var half = Vector256.Create(OneHalf);
                    var zero = Vector256<int>.Zero;
                    var white = Vector256.Create(255);
                    var r = Vector256.Min(Vector256.Max(luma + ((red * 91881 + half) >> ScaleBits), zero), white);
                    var g = Vector256.Min(Vector256.Max(luma + ((blue * -22554 + red * -46802 + half) >> ScaleBits), zero), white);
                    var b = Vector256.Min(Vector256.Max(luma + ((blue * 116130 + half) >> ScaleBits), zero), white);
                    var pixels = (r | g << 8 | b << 16).AsByte();
                    if (step == 4)
                    {
                        pixels.CopyTo(target.Slice(4 * x, 32));
                    }
                    else
                    {
                        Vector128.Shuffle(pixels.GetLower(), Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)).CopyTo(target.Slice(3 * x, 16));
                        Vector128.Shuffle(pixels.GetUpper(), Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)).CopyTo(target.Slice(3 * x + 12, 16));
                    }
                }
            }

            for (; x + 4 <= width && x * step + 16 <= target.Length; x += 4)
            {
                var luma = Widen4(y, x);
                var blue = Widen4(cb, x) - Vector128.Create(128);
                var red = Widen4(cr, x) - Vector128.Create(128);
                var half = Vector128.Create(OneHalf);
                var zero = Vector128<int>.Zero;
                var white = Vector128.Create(255);
                var r = Vector128.Min(Vector128.Max(luma + ((red * 91881 + half) >> ScaleBits), zero), white);
                var g = Vector128.Min(Vector128.Max(luma + ((blue * -22554 + red * -46802 + half) >> ScaleBits), zero), white);
                var b = Vector128.Min(Vector128.Max(luma + ((blue * 116130 + half) >> ScaleBits), zero), white);
                var pixels = (r | g << 8 | b << 16).AsByte();
                if (step == 4)
                    pixels.CopyTo(target.Slice(4 * x, 16));
                else
                    Vector128.Shuffle(pixels, Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)).CopyTo(target.Slice(3 * x, 16));
            }
        }

        for (int o = x * step; x < width; x++, o += step)
        {
            int luma = y[x], blue = cb[x], red = cr[x];
            target[o] = Clamp(luma + CrToR[red]);
            target[o + 1] = Clamp(luma + ((CbToG[blue] + CrToG[red]) >> ScaleBits));
            target[o + 2] = Clamp(luma + CbToB[blue]);
        }
    }

    /// <summary>
    /// Four components to CMYK with 0 as no ink. YCCK is converted as libjpeg's ycck_cmyk_convert
    /// does (C = 255 - R and so on, K as stored), then, being Adobe's inverted form, inverted:
    /// which leaves C, M and Y as the converted R, G and B, and K inverted.
    /// </summary>
    private static void FourComponents(ReadOnlySpan<byte> c0, ReadOnlySpan<byte> c1, ReadOnlySpan<byte> c2, ReadOnlySpan<byte> c3,
        Span<byte> target, int width, JpegColourSpace space)
    {
        switch (space)
        {
            case JpegColourSpace.InvertedYcck:
                YccToRgb(c0, c1, c2, target, width, 4);
                for (int x = 0; x < width; x++)
                    target[4 * x + 3] = (byte)(255 - c3[x]);
                break;
            case JpegColourSpace.InvertedCmyk:
                for (int x = 0, o = 0; x < width; x++, o += 4)
                {
                    target[o] = (byte)(255 - c0[x]);
                    target[o + 1] = (byte)(255 - c1[x]);
                    target[o + 2] = (byte)(255 - c2[x]);
                    target[o + 3] = (byte)(255 - c3[x]);
                }
                break;
            default:
                for (int x = 0, o = 0; x < width; x++, o += 4)
                {
                    target[o] = c0[x];
                    target[o + 1] = c1[x];
                    target[o + 2] = c2[x];
                    target[o + 3] = c3[x];
                }
                break;
        }
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen8(ReadOnlySpan<byte> samples, int at) =>
        Vector256.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(samples.Slice(at, 8))).AsByte()).ToVector256Unsafe()).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Widen4(ReadOnlySpan<byte> samples, int at) =>
        Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(MemoryMarshal.Read<uint>(samples.Slice(at, 4))).AsByte())).AsInt32();
}
