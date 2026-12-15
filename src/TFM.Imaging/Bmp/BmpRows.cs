using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.Bmp;

/// <summary>
/// Uncompressed BMP rows into PDF rows: palette rows copied, 24-bit BGR and 32-bit BGRA swapped
/// to RGB, and any other channel layout read through its bit masks.
/// </summary>
internal static class BmpRows
{
    /// <summary>
    /// Decodes every row whose pixels are all in <paramref name="source"/>, and marks the rest as
    /// skipped, with their pixels and alpha zeroed. <c>alpha</c> is the alpha plane, top row
    /// first, or empty when the image has no alpha mask.
    /// </summary>
    public static void Decode(ReadOnlySpan<byte> source, in BmpHeader header, Span<byte> pixels, int stride, Span<byte> alpha, BmpCoverage coverage)
    {
        int width = header.Width, height = header.Height, bits = header.BitsPerPixel;

        // Rows are padded to 4 bytes; the last row's padding is often missing, and is not needed.
        long sourceStride = ((long)width * bits + 31) / 32 * 4;
        long rowBytes = ((long)width * bits + 7) / 8;
        int present = source.Length < rowBytes ? 0 : (int)Math.Min(height, (source.Length - rowBytes) / sourceStride + 1);

        var layout = LayoutOf(header);
        Span<byte> tables = stackalloc byte[4 * 256];
        var channels = layout == Layout.Masked ? Channels.For(header, tables) : default;

        for (int y = 0; y < present; y++)
        {
            var row = source.Slice((int)(y * sourceStride), (int)rowBytes);
            int outRow = header.TopDown ? y : height - 1 - y;
            var output = pixels.Slice(outRow * stride, stride);
            var rowAlpha = alpha.IsEmpty ? [] : alpha.Slice(outRow * width, width);

            switch (layout)
            {
                case Layout.Indexed:
                    row.CopyTo(output);
                    break;
                case Layout.Bgr24:
                    BgrToRgb(row, output, width);
                    break;
                case Layout.Bgra32:
                    BgraToRgb(row, output, rowAlpha, width);
                    break;
                default:
                    if (bits == 16)
                        Masked16(row, output, rowAlpha, width, channels, tables);
                    else
                        Masked32(row, output, rowAlpha, width, channels, tables);
                    break;
            }
        }

        if (present < height)
        {
            for (int y = present; y < height; y++)
            {
                int outRow = header.TopDown ? y : height - 1 - y;
                pixels.Slice(outRow * stride, stride).Clear();
                if (!alpha.IsEmpty)
                    alpha.Slice(outRow * width, width).Clear();
            }

            coverage.Skip((long)present * width, (long)height * width);
        }
    }

    private enum Layout
    {
        Indexed,
        Bgr24,
        Bgra32,
        Masked
    }

    private static Layout LayoutOf(in BmpHeader header)
    {
        if (header.IsIndexed)
            return Layout.Indexed;
        if (header.BitsPerPixel == 24)
            return Layout.Bgr24;
        if (header.BitsPerPixel == 32 && header.RedMask == 0x00FF0000 && header.GreenMask == 0x0000FF00 &&
            header.BlueMask == 0x000000FF && header.AlphaMask is 0 or 0xFF000000)
            return Layout.Bgra32;
        return Layout.Masked;
    }

    internal static void BgrToRgb(ReadOnlySpan<byte> row, Span<byte> output, int width) =>
        BgrToRgb(row, output, width, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void BgrToRgb(ReadOnlySpan<byte> row, Span<byte> output, int width, bool vectorised)
    {
        int length = width * 3;
        row = row[..length];
        output = output[..length];
        int i = 0;
        if (vectorised)
        {
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref byte target = ref MemoryMarshal.GetReference(output);

            // Five pixels a step: 16 bytes loaded and stored, 15 of them final. The 16th is the
            // next pixel's blue, which the next step or the scalar tail writes again.
            for (; i + 16 <= length; i += 15)
            {
                Vector128.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)i),
                    Vector128.Create((byte)2, 1, 0, 5, 4, 3, 8, 7, 6, 11, 10, 9, 14, 13, 12, 15)).StoreUnsafe(ref target, (nuint)i);
            }
        }

        for (; i < length; i += 3)
        {
            output[i] = row[i + 2];
            output[i + 1] = row[i + 1];
            output[i + 2] = row[i];
        }
    }

    /// <summary>Blue, green, red, alpha (or unused) to RGB, with the fourth byte to alpha when asked for.</summary>
    internal static void BgraToRgb(ReadOnlySpan<byte> row, Span<byte> output, Span<byte> alpha, int width) =>
        BgraToRgb(row, output, alpha, width, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector paths switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void BgraToRgb(ReadOnlySpan<byte> row, Span<byte> output, Span<byte> alpha, int width, bool vectorised)
    {
        row = row[..(width * 4)];
        output = output[..(width * 3)];
        int x = 0;
        if (vectorised)
        {
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref byte target = ref MemoryMarshal.GetReference(output);

            // Four pixels a step: 16 bytes in, 12 out. The store writes 16, so the loop stops while
            // there is room; the 4 extra bytes are written again by the next step or the tail.
            for (; 3 * x + 16 <= output.Length; x += 4)
            {
                Vector128.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(4 * x)),
                    Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80)).StoreUnsafe(ref target, (nuint)(3 * x));
            }
        }

        for (int s = 4 * x, o = 3 * x; x < width; x++, s += 4, o += 3)
        {
            output[o] = row[s + 2];
            output[o + 1] = row[s + 1];
            output[o + 2] = row[s];
        }

        if (!alpha.IsEmpty)
            AlphaOfBgra(row, alpha[..width], vectorised);
    }

    private static void AlphaOfBgra(ReadOnlySpan<byte> row, Span<byte> alpha, bool vectorised)
    {
        int x = 0;
        if (vectorised)
        {
            ref byte source = ref MemoryMarshal.GetReference(row);
            ref byte target = ref MemoryMarshal.GetReference(alpha);

            // Sixteen pixels a step: each quarter of the 64 bytes gives 4 alpha bytes to its own
            // quarter of one vector.
            for (; x + 16 <= alpha.Length; x += 16)
            {
                nuint at = (nuint)(4 * x);
                (Vector128.Shuffle(Vector128.LoadUnsafe(ref source, at),
                     Vector128.Create((byte)3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
                 Vector128.Shuffle(Vector128.LoadUnsafe(ref source, at + 16),
                     Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
                 Vector128.Shuffle(Vector128.LoadUnsafe(ref source, at + 32),
                     Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80)) |
                 Vector128.Shuffle(Vector128.LoadUnsafe(ref source, at + 48),
                     Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 7, 11, 15)))
                    .StoreUnsafe(ref target, (nuint)x);
            }
        }

        for (int s = 4 * x + 3; x < alpha.Length; x++, s += 4)
            alpha[x] = row[s];
    }

    private static void Masked16(ReadOnlySpan<byte> row, Span<byte> output, Span<byte> alpha, int width, in Channels c, ReadOnlySpan<byte> tables)
    {
        var red = tables[..256];
        var green = tables[256..512];
        var blue = tables[512..768];
        var alphaTable = tables[768..];
        for (int x = 0, o = 0; x < width; x++, o += 3)
        {
            uint v = BinaryPrimitives.ReadUInt16LittleEndian(row[(2 * x)..]);
            output[o] = red[(int)((v >> c.RedShift) & c.RedMask)];
            output[o + 1] = green[(int)((v >> c.GreenShift) & c.GreenMask)];
            output[o + 2] = blue[(int)((v >> c.BlueShift) & c.BlueMask)];
        }

        for (int x = 0; x < alpha.Length; x++)
        {
            uint v = BinaryPrimitives.ReadUInt16LittleEndian(row[(2 * x)..]);
            alpha[x] = alphaTable[(int)((v >> c.AlphaShift) & c.AlphaMask)];
        }
    }

    private static void Masked32(ReadOnlySpan<byte> row, Span<byte> output, Span<byte> alpha, int width, in Channels c, ReadOnlySpan<byte> tables)
    {
        var red = tables[..256];
        var green = tables[256..512];
        var blue = tables[512..768];
        var alphaTable = tables[768..];
        for (int x = 0, o = 0; x < width; x++, o += 3)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(row[(4 * x)..]);
            output[o] = red[(int)((v >> c.RedShift) & c.RedMask)];
            output[o + 1] = green[(int)((v >> c.GreenShift) & c.GreenMask)];
            output[o + 2] = blue[(int)((v >> c.BlueShift) & c.BlueMask)];
        }

        for (int x = 0; x < alpha.Length; x++)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(row[(4 * x)..]);
            alpha[x] = alphaTable[(int)((v >> c.AlphaShift) & c.AlphaMask)];
        }
    }

    /// <summary>
    /// Where each channel's top 8 (or fewer) bits sit, and a 256-entry table per channel, in
    /// <c>tables</c>, that scales a value of that many bits to 0 to 255.
    /// </summary>
    private readonly record struct Channels(
        int RedShift, uint RedMask, int GreenShift, uint GreenMask,
        int BlueShift, uint BlueMask, int AlphaShift, uint AlphaMask)
    {
        public static Channels For(in BmpHeader header, Span<byte> tables)
        {
            var (rs, rm) = Channel(header.RedMask, tables[..256]);
            var (gs, gm) = Channel(header.GreenMask, tables[256..512]);
            var (bs, bm) = Channel(header.BlueMask, tables[512..768]);
            var (@as, am) = Channel(header.AlphaMask, tables[768..]);
            return new Channels(rs, rm, gs, gm, bs, bm, @as, am);
        }

        private static (int Shift, uint Mask) Channel(uint mask, Span<byte> table)
        {
            table.Clear();
            if (mask == 0)
                return (0, 0);

            int shift = BitOperations.TrailingZeroCount(mask);
            int bits = BitOperations.PopCount(mask);
            if (bits > 8)
            {
                shift += bits - 8;
                bits = 8;
            }

            int max = (1 << bits) - 1;
            for (int i = 0; i <= max; i++)
                table[i] = (byte)((i * 255 + max / 2) / max);
            return (shift, (uint)max);
        }
    }
}
