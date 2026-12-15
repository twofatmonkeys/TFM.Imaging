// The inverse transforms follow RFC 9649 section 3.5; the predictor dispatch per block run and the
// Select and Average2 formulations follow libwebp's src/dsp/lossless.c (BSD-3-Clause, see
// THIRD-PARTY-NOTICES.txt).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossless;

internal enum Vp8LTransformType
{
    Predictor = 0,
    CrossColour = 1,
    SubtractGreen = 2,
    ColourIndexing = 3
}

/// <summary>
/// One transform read from a VP8L stream. <see cref="Width"/> is the image width the inverse
/// transform produces; for colour indexing the width it reads is narrower when pixels are bundled.
/// </summary>
internal struct Vp8LTransform
{
    public Vp8LTransformType Type;
    public int Bits;
    public int Width;

    /// <summary>The predictor or colour transform sub-image, or the palette expanded to 2^(8 >> Bits) entries.</summary>
    public uint[]? Data;
    public int DataLength;

    /// <summary>For colour indexing: the number of colours the stream declares.</summary>
    public int Colours;
}

/// <summary>
/// The inverse VP8L transforms, applied in place over whole rows of ARGB pixels (alpha in bits
/// 31 to 24, then red, green, blue). Each dispatches on its mode once per block run, not per pixel.
/// </summary>
internal static class Vp8LTransforms
{
    private const uint Black = 0xFF000000;

    public static int SubSampleSize(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddGreen(Span<uint> pixels, bool vectorised)
    {
        int i = 0;
        if (vectorised)
        {
            // Green, copied into the red and blue positions of its own pixel, is added to the
            // pixel as bytes, which keeps each channel's carry to itself.
            ref uint first = ref MemoryMarshal.GetReference(pixels);
            if (Vector256.IsHardwareAccelerated)
            {
                for (int last = pixels.Length - Vector256<uint>.Count; i <= last; i += Vector256<uint>.Count)
                {
                    var argb = Vector256.LoadUnsafe(ref first, (nuint)i);
                    var green = (argb >> 8) & Vector256.Create(0xFFu);
                    (argb.AsByte() + (green | (green << 16)).AsByte()).AsUInt32().StoreUnsafe(ref first, (nuint)i);
                }
            }

            for (int last = pixels.Length - Vector128<uint>.Count; i <= last; i += Vector128<uint>.Count)
            {
                var argb = Vector128.LoadUnsafe(ref first, (nuint)i);
                var green = (argb >> 8) & Vector128.Create(0xFFu);
                (argb.AsByte() + (green | (green << 16)).AsByte()).AsUInt32().StoreUnsafe(ref first, (nuint)i);
            }
        }

        for (; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint green = (argb >> 8) & 0xFF;
            uint redBlue = (argb & 0x00FF00FF) + ((green << 16) | green);
            pixels[i] = (argb & 0xFF00FF00) | (redBlue & 0x00FF00FF);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CrossColour(Span<uint> pixels, int width, int height, int bits, ReadOnlySpan<uint> multipliers, bool vectorised)
    {
        int tilesPerRow = SubSampleSize(width, bits);
        int tileWidth = 1 << bits;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * width, width);
            var tiles = multipliers.Slice((y >> bits) * tilesPerRow, tilesPerRow);
            for (int t = 0, x = 0; x < width; t++, x += tileWidth)
            {
                uint m = tiles[t];
                int greenToRed = (sbyte)m;
                int greenToBlue = (sbyte)(m >> 8);
                int redToBlue = (sbyte)(m >> 16);
                var run = row.Slice(x, Math.Min(tileWidth, width - x));
                int i = vectorised ? CrossColourRun(run, greenToRed, greenToBlue, redToBlue) : 0;
                for (; i < run.Length; i++)
                {
                    uint argb = run[i];
                    int green = (sbyte)(argb >> 8);
                    int red = (int)(argb >> 16) & 0xFF;
                    int blue = (int)argb & 0xFF;
                    red = (red + ((greenToRed * green) >> 5)) & 0xFF;
                    blue += (greenToBlue * green) >> 5;
                    blue += (redToBlue * (sbyte)red) >> 5;
                    run[i] = (argb & 0xFF00FF00) | ((uint)red << 16) | ((uint)blue & 0xFF);
                }
            }
        }
    }

    /// <summary>
    /// The pixels of one tile, a vector at a time, with the arithmetic of the scalar loop in
    /// 32-bit lanes. Returns how many pixels it handled, leaving a tail shorter than a vector.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CrossColourRun(Span<uint> run, int greenToRed, int greenToBlue, int redToBlue)
    {
        ref uint first = ref MemoryMarshal.GetReference(run);
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var toRed = Vector256.Create(greenToRed);
            var toBlue = Vector256.Create(greenToBlue);
            var redToBlues = Vector256.Create(redToBlue);
            var low = Vector256.Create(0xFF);
            for (int last = run.Length - Vector256<uint>.Count; i <= last; i += Vector256<uint>.Count)
            {
                var argb = Vector256.LoadUnsafe(ref first, (nuint)i).AsInt32();
                var green = (argb << 16) >> 24;
                var red = ((argb >> 16) + ((toRed * green) >> 5)) & low;
                var blue = argb + ((toBlue * green) >> 5) + ((redToBlues * ((red << 24) >> 24)) >> 5);
                ((argb & Vector256.Create(unchecked((int)0xFF00FF00))) | (red << 16) | (blue & low)).AsUInt32().StoreUnsafe(ref first, (nuint)i);
            }
        }

        {
            var toRed = Vector128.Create(greenToRed);
            var toBlue = Vector128.Create(greenToBlue);
            var redToBlues = Vector128.Create(redToBlue);
            var low = Vector128.Create(0xFF);
            for (int last = run.Length - Vector128<uint>.Count; i <= last; i += Vector128<uint>.Count)
            {
                var argb = Vector128.LoadUnsafe(ref first, (nuint)i).AsInt32();
                var green = (argb << 16) >> 24;
                var red = ((argb >> 16) + ((toRed * green) >> 5)) & low;
                var blue = argb + ((toBlue * green) >> 5) + ((redToBlues * ((red << 24) >> 24)) >> 5);
                ((argb & Vector128.Create(unchecked((int)0xFF00FF00))) | (red << 16) | (blue & low)).AsUInt32().StoreUnsafe(ref first, (nuint)i);
            }
        }

        return i;
    }

    /// <summary>
    /// Undoes the predictor transform in place. Works because each pixel needs only its own
    /// residual and pixels before it in scan order, which are already final. That includes the
    /// top-right neighbour of a pixel in the last column: by the spec it is the first pixel of the
    /// current row, which is exactly what sits one row back and one column on in a packed buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Predictor(Span<uint> pixels, int width, int height, int bits, ReadOnlySpan<uint> modes, bool vectorised)
    {
        // The first row predicts from the left, after black for its first pixel.
        pixels[0] = Add(pixels[0], Black);
        for (int x = 1; x < width; x++)
            pixels[x] = Add(pixels[x], pixels[x - 1]);

        int tilesPerRow = SubSampleSize(width, bits);
        int tileWidth = 1 << bits;
        int mask = tileWidth - 1;
        for (int y = 1; y < height; y++)
        {
            int start = y * width;
            // The first column predicts from the top.
            pixels[start] = Add(pixels[start], pixels[start - width]);

            var tiles = modes.Slice((y >> bits) * tilesPerRow, tilesPerRow);
            int x = 1;
            while (x < width)
            {
                int end = Math.Min((x & ~mask) + tileWidth, width);
                PredictRun((int)(tiles[x >> bits] >> 8) & 0xF, pixels, start + x, end - x, width, vectorised);
                x = end;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PredictRun(int mode, Span<uint> p, int start, int count, int width, bool vectorised)
    {
        int end = start + count;
        switch (mode)
        {
            case 1:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], p[i - 1]);
                break;
            case 2:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], p[i - width]);
                break;
            case 3:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], p[i - width + 1]);
                break;
            case 4:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], p[i - width - 1]);
                break;
            case 5:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(Average2(p[i - 1], p[i - width + 1]), p[i - width]));
                break;
            case 6:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(p[i - 1], p[i - width - 1]));
                break;
            case 7:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(p[i - 1], p[i - width]));
                break;
            case 8:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(p[i - width - 1], p[i - width]));
                break;
            case 9:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(p[i - width], p[i - width + 1]));
                break;
            case 10:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Average2(Average2(p[i - 1], p[i - width - 1]), Average2(p[i - width], p[i - width + 1])));
                break;
            case 11:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Select(p[i - width], p[i - 1], p[i - width - 1]));
                break;
            case 12:
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], ClampAddSubtractFull(p[i - 1], p[i - width], p[i - width - 1]));
                break;
            case 13:
            {
                int i = vectorised ? PredictHalfRun(p, start, end, width) : start;
                for (; i < end; i++)
                    p[i] = Add(p[i], ClampAddSubtractHalf(Average2(p[i - 1], p[i - width]), p[i - width - 1]));
                break;
            }
            default:
                // Mode 0, and 14 and 15, which the format leaves undefined and libwebp treats as 0.
                for (int i = start; i < end; i++)
                    p[i] = Add(p[i], Black);
                break;
        }
    }

    /// <summary>
    /// Predictor 13 with the four channels of a pixel in 16-bit lanes, so one pixel costs one
    /// pass through the arithmetic instead of four. A pixel still waits for the one to its left.
    /// Returns the first index not handled: each step loads four pixels, so the last three
    /// pixels of the buffer are left to the scalar loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int PredictHalfRun(Span<uint> p, int start, int end, int width)
    {
        int stop = Math.Min(end, p.Length - 3);
        if (start >= stop)
            return start;

        ref uint first = ref MemoryMarshal.GetReference(p);
        var zero = Vector128<short>.Zero;
        var low = Vector128.Create((short)0xFF);
        var left = Channels(ref first, start - 1);
        var topLeft = Channels(ref first, start - width - 1);
        int i = start;
        for (; i < stop; i++)
        {
            var top = Channels(ref first, i - width);
            var average = (left + top) >> 1;

            // Half the distance from the top-left pixel, rounded towards zero as the scalar
            // division does: an arithmetic shift rounds down, so negatives get one added first.
            var distance = average - topLeft;
            var half = (distance - (distance >> 15)) >> 1;
            var predicted = Vector128.Min(Vector128.Max(average + half, zero), low);
            left = (Channels(ref first, i) + predicted) & low;
            Unsafe.Add(ref first, i) = Vector128.Narrow(left, left).AsUInt32().ToScalar();
            topLeft = top;
        }

        return i;
    }

    /// <summary>The four channels of the pixel at <paramref name="at"/> in the low four lanes; the rest belong to the next pixel and are ignored.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Channels(ref uint first, int at) =>
        Vector128.WidenLower(Vector128.LoadUnsafe(ref first, (nuint)at).AsByte()).AsInt16();

    /// <summary>
    /// Replaces palette indices (in green, <paramref name="bits"/> bundled per pixel) with colours.
    /// The bundled pixels sit packed at the start of the buffer, so rows are expanded from the
    /// last backwards, right to left, which never overwrites a packed pixel still to be read.
    /// </summary>
    public static void ColourIndexing(Span<uint> pixels, int width, int height, int bits, ReadOnlySpan<uint> palette)
    {
        if (bits == 0)
        {
            var all = pixels[..(width * height)];
            for (int i = 0; i < all.Length; i++)
                all[i] = palette[(int)(all[i] >> 8) & 0xFF];
            return;
        }

        int packedWidth = SubSampleSize(width, bits);
        int bitsPerPixel = 8 >> bits;
        int pixelsPerByte = 1 << bits;
        int indexMask = (1 << bitsPerPixel) - 1;
        for (int y = height - 1; y >= 0; y--)
        {
            int packedRow = y * packedWidth;
            int outRow = y * width;
            for (int k = packedWidth - 1; k >= 0; k--)
            {
                int packed = (int)(pixels[packedRow + k] >> 8) & 0xFF;
                int first = k * pixelsPerByte;
                for (int x = Math.Min(first + pixelsPerByte, width) - 1; x >= first; x--)
                    pixels[outRow + x] = palette[(packed >> ((x - first) * bitsPerPixel)) & indexMask];
            }
        }
    }

    /// <summary>Adds two pixels channel by channel, modulo 256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Add(uint a, uint b)
    {
        uint alphaGreen = (a & 0xFF00FF00) + (b & 0xFF00FF00);
        uint redBlue = (a & 0x00FF00FF) + (b & 0x00FF00FF);
        return (alphaGreen & 0xFF00FF00) | (redBlue & 0x00FF00FF);
    }

    /// <summary>The per channel floor of the mean.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFE) >> 1) + (a & b);

    /// <summary>Picks top or left, whichever is nearer to left + top - top-left in Manhattan distance; a tie picks top.</summary>
    internal static uint Select(uint top, uint left, uint topLeft)
    {
        int topMinusLeft =
            Sub3((int)(top >> 24), (int)(left >> 24), (int)(topLeft >> 24)) +
            Sub3((int)(top >> 16) & 0xFF, (int)(left >> 16) & 0xFF, (int)(topLeft >> 16) & 0xFF) +
            Sub3((int)(top >> 8) & 0xFF, (int)(left >> 8) & 0xFF, (int)(topLeft >> 8) & 0xFF) +
            Sub3((int)top & 0xFF, (int)left & 0xFF, (int)topLeft & 0xFF);
        return topMinusLeft <= 0 ? top : left;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sub3(int a, int b, int c) => Math.Abs(b - c) - Math.Abs(a - c);

    internal static uint ClampAddSubtractFull(uint a, uint b, uint c) =>
        ((uint)Clamp((int)(a >> 24) + (int)(b >> 24) - (int)(c >> 24)) << 24) |
        ((uint)Clamp((int)((a >> 16) & 0xFF) + (int)((b >> 16) & 0xFF) - (int)((c >> 16) & 0xFF)) << 16) |
        ((uint)Clamp((int)((a >> 8) & 0xFF) + (int)((b >> 8) & 0xFF) - (int)((c >> 8) & 0xFF)) << 8) |
        (uint)Clamp((int)(a & 0xFF) + (int)(b & 0xFF) - (int)(c & 0xFF));

    internal static uint ClampAddSubtractHalf(uint average, uint c) =>
        ((uint)Half((int)(average >> 24), (int)(c >> 24)) << 24) |
        ((uint)Half((int)(average >> 16) & 0xFF, (int)(c >> 16) & 0xFF) << 16) |
        ((uint)Half((int)(average >> 8) & 0xFF, (int)(c >> 8) & 0xFF) << 8) |
        (uint)Half((int)average & 0xFF, (int)c & 0xFF);

    // Division truncates towards zero, as in the C reference.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Half(int a, int b) => Clamp(a + (a - b) / 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
}
