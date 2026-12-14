using System.Buffers;
using System.Buffers.Binary;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Gif;

/// <summary>Where the first frame sits on the canvas, and how much of it is on the canvas.</summary>
internal readonly record struct GifLayout(int CanvasWidth, int CanvasHeight, int Left, int Top, int FrameWidth, int FrameHeight)
{
    /// <summary>Frame columns that land on the canvas, counted from the frame's left edge.</summary>
    public int VisibleWidth => Left >= CanvasWidth ? 0 : Math.Min(FrameWidth, CanvasWidth - Left);

    /// <summary>Frame rows that land on the canvas, counted from the frame's top edge.</summary>
    public int VisibleRows => Top >= CanvasHeight ? 0 : Math.Min(FrameHeight, CanvasHeight - Top);

    /// <summary>Whether some of the canvas is not covered by the frame.</summary>
    public bool HasOutside => Left != 0 || Top != 0 || VisibleWidth != CanvasWidth || VisibleRows != CanvasHeight;
}

/// <summary>
/// Decodes the first frame of a GIF87a or GIF89a file to indexed rows at the smallest PDF depth
/// that holds its colour table, with a colour key, or rarely an alpha plane, for transparency.
/// </summary>
/// <remarks>
/// <para>
/// The output is the logical screen, showing the first frame as a browser does before any
/// animation runs: canvas outside the frame is transparent. A frame larger than the screen or
/// placed off it is clipped; a 0 x 0 screen takes the frame's size.
/// </para>
/// <para>
/// Damage after the image data has started is tolerated as browsers tolerate it, so a document
/// still renders: data that stops early, a missing end code or terminator, and a code that is not
/// in the table all end decoding there, and the remaining pixels take the transparent index if
/// the frame has one, else index 0. A broken header, a truncated colour table or descriptor, and
/// a file with no image are <see cref="ImagingErrorKind.Corrupt"/>.
/// </para>
/// <para>
/// An index past the colour table is kept, not clamped, and the palette is padded with black to
/// cover it. That cannot be known until the data is decoded, so the frame is decoded at the depth
/// its table needs, and only when a row turns out to hold such an index is it decoded again at the
/// depth that index needs. Well formed files never pay for that.
/// </para>
/// </remarks>
internal static class GifDecoder
{
    private const int ScreenDescriptorEnd = 13;
    private const byte ImageSeparator = 0x2C;
    private const byte ExtensionIntroducer = 0x21;
    private const byte Trailer = 0x3B;
    private const byte GraphicControlLabel = 0xF9;

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var span = data.Span;
        if (span.Length < ScreenDescriptorEnd || !(span.StartsWith("GIF87a"u8) || span.StartsWith("GIF89a"u8)))
            throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF header or logical screen descriptor is truncated.");

        int screenWidth = BinaryPrimitives.ReadUInt16LittleEndian(span[6..]);
        int screenHeight = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
        byte screenFlags = span[10];
        int pos = ScreenDescriptorEnd;

        int globalTable = -1, globalEntries = 0;
        if ((screenFlags & 0x80) != 0)
        {
            globalEntries = 2 << (screenFlags & 7);
            if (pos + 3 * globalEntries > span.Length)
                throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF global colour table is truncated.");
            globalTable = pos;
            pos += 3 * globalEntries;
        }

        var frame = FindFirstFrame(span, pos, globalTable, globalEntries);

        // A 0 x 0 logical screen is broken but common enough that browsers show the frame alone.
        var layout = screenWidth == 0 || screenHeight == 0
            ? new GifLayout(frame.Width, frame.Height, 0, 0, frame.Width, frame.Height)
            : new GifLayout(screenWidth, screenHeight, frame.Left, frame.Top, frame.Width, frame.Height);

        return DecodeFrame(span, frame, layout, options);
    }

    private static Frame FindFirstFrame(ReadOnlySpan<byte> span, int pos, int globalTable, int globalEntries)
    {
        // A Graphic Control Extension applies to the image that follows it; the last one before
        // the first image wins, whatever other extensions lie between, as in browsers.
        int transparent = -1;
        while (true)
        {
            if (pos >= span.Length)
                throw NoImage();

            byte introducer = span[pos++];
            switch (introducer)
            {
                case ImageSeparator:
                    return ReadImageDescriptor(span, pos, globalTable, globalEntries, transparent);

                case ExtensionIntroducer:
                    if (pos >= span.Length)
                        throw NoImage();
                    byte label = span[pos++];
                    if (label == GraphicControlLabel)
                        transparent = ReadTransparentIndex(span, pos);
                    pos = SkipSubBlocks(span, pos);
                    break;

                case Trailer:
                    throw NoImage();

                case 0:
                    // Stray padding between blocks, which some writers leave.
                    break;

                default:
                    throw ImagingException.Corrupt(ImageFormat.Gif, $"The GIF has an unknown block (0x{introducer:X2}) before its first image.");
            }
        }
    }

    private static int ReadTransparentIndex(ReadOnlySpan<byte> span, int pos)
    {
        // Block size (4), flags, delay (2), transparent index. Bit 0 of the flags says whether
        // the index is used. A short or truncated block is ignored rather than rejected.
        if (pos + 5 > span.Length || span[pos] < 4)
            return -1;
        return (span[pos + 1] & 1) != 0 ? span[pos + 4] : -1;
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> span, int pos)
    {
        // Every pass moves pos forward by at least one byte, so this ends on any input.
        while (true)
        {
            if (pos >= span.Length)
                throw NoImage();
            int size = span[pos++];
            if (size == 0)
                return pos;
            pos += size;
        }
    }

    private static Frame ReadImageDescriptor(ReadOnlySpan<byte> span, int pos, int globalTable, int globalEntries, int transparent)
    {
        if (pos + 9 > span.Length)
            throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF image descriptor is truncated.");

        int left = BinaryPrimitives.ReadUInt16LittleEndian(span[pos..]);
        int top = BinaryPrimitives.ReadUInt16LittleEndian(span[(pos + 2)..]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(span[(pos + 4)..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(span[(pos + 6)..]);
        byte flags = span[pos + 8];
        pos += 9;

        int table = globalTable, entries = globalEntries;
        if ((flags & 0x80) != 0)
        {
            entries = 2 << (flags & 7);
            if (pos + 3 * entries > span.Length)
                throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF local colour table is truncated.");
            table = pos;
            pos += 3 * entries;
        }

        if (pos >= span.Length)
            throw ImagingException.Corrupt(ImageFormat.Gif, "The GIF ends before its image data.");

        // 2 to 8: one more bit than the literals need, so a 1-bit image uses 2. Larger values
        // would give indices a byte cannot hold; smaller ones are not valid GIF.
        int minCodeSize = span[pos++];
        if (minCodeSize is < 2 or > 8)
            throw ImagingException.Corrupt(ImageFormat.Gif, $"The GIF image has an LZW minimum code size of {minCodeSize}; 2 to 8 are valid.");

        return new Frame(left, top, width, height, (flags & 0x40) != 0, table, entries, minCodeSize, pos, transparent);
    }

    private static DecodedImage DecodeFrame(ReadOnlySpan<byte> span, in Frame frame, in GifLayout layout, ImageDecodeOptions options)
    {
        // Without a colour table, browsers show the indices as a grey ramp of 2^(code size) steps.
        int tableEntries = frame.Table >= 0 ? frame.TableEntries : 1 << frame.MinCodeSize;
        int transparent = frame.Transparent;
        int fill = transparent >= 0 ? transparent : 0;
        bool hasOutside = layout.HasOutside;
        bool hasPixels = layout.VisibleWidth > 0 && layout.VisibleRows > 0;

        // Literals above the table are only possible when the code size allows more indices than
        // the table has, or the fill value is itself past the table.
        bool checkBeyond = hasPixels && ((1 << frame.MinCodeSize) > tableEntries || fill >= tableEntries);

        var plan = Plan.For(tableEntries - 1, transparent, hasOutside);
        EnsureWithinLimits(options, layout, plan);

        var prefixArray = ArrayPool<ushort>.Shared.Rent(GifLzwDecoder.MaxCodes);
        var lengthArray = ArrayPool<ushort>.Shared.Rent(GifLzwDecoder.MaxCodes);
        using var suffix = PooledBuffer.Rent(GifLzwDecoder.MaxCodes);
        using var row = PooledBuffer.Rent(hasPixels ? frame.Width + GifLzwDecoder.MaxStringLength : 0);
        using var canvasRow = PooledBuffer.Rent(hasOutside ? layout.CanvasWidth : 0);
        PooledBuffer? pixels = null;
        PooledBuffer? alpha = null;
        try
        {
            var tables = new LzwTables(prefixArray, lengthArray, suffix);
            pixels = DecodePass(span, frame, layout, plan, checkBeyond, tableEntries, fill, tables, row, canvasRow,
                out bool beyond, out int maxBeyond);

            if (beyond)
            {
                var final = Plan.For(Math.Max(tableEntries - 1, maxBeyond), transparent, hasOutside);
                if (final.Depth != plan.Depth || final.OutsideValue != plan.OutsideValue)
                {
                    EnsureWithinLimits(options, layout, final);
                    pixels.Dispose();
                    pixels = null;
                    pixels = DecodePass(span, frame, layout, final, false, tableEntries, fill, tables, row, canvasRow, out _, out _);
                }

                plan = final;
            }

            if (plan.Alpha)
                alpha = BuildAlpha(layout);

            var palette = BuildPalette(span, frame, tableEntries, plan.Count);
            ColourKey? key = null;
            if (transparent >= 0)
            {
                // An index past everything written was never used, and a key outside the
                // sample range would not be a valid PDF /Mask, so it is left out.
                if (transparent < plan.Count)
                    key = new ColourKey(transparent, transparent);
            }
            else if (hasOutside && !plan.Alpha)
            {
                key = new ColourKey(plan.OutsideValue, plan.OutsideValue);
            }

            var image = new DecodedImage(ImageFormat.Gif, layout.CanvasWidth, layout.CanvasHeight, ColourModel.Indexed,
                plan.Depth, pixels, alpha, palette, key);
            pixels = null;
            alpha = null;
            return image;
        }
        finally
        {
            pixels?.Dispose();
            alpha?.Dispose();
            ArrayPool<ushort>.Shared.Return(prefixArray);
            ArrayPool<ushort>.Shared.Return(lengthArray);
        }
    }

    private static PooledBuffer DecodePass(ReadOnlySpan<byte> span, in Frame frame, in GifLayout layout, in Plan plan,
        bool checkBeyond, int tableEntries, int fill, in LzwTables tables, PooledBuffer row, PooledBuffer canvasRow,
        out bool beyond, out int maxBeyond)
    {
        int stride = (layout.CanvasWidth * plan.Depth + 7) / 8;
        var pixels = PooledBuffer.Rent(stride * layout.CanvasHeight);
        try
        {
            var output = pixels.Span;
            if (layout.HasOutside)
            {
                // Every row starts as the outside index; the frame's rows overwrite their part.
                var outsideRow = canvasRow.Span;
                outsideRow.Fill((byte)plan.OutsideValue);
                var first = output[..stride];
                GifRowWriter.Pack(outsideRow, first, plan.Depth);
                for (int y = 1; y < layout.CanvasHeight; y++)
                    first.CopyTo(output.Slice(y * stride, stride));
            }

            beyond = false;
            maxBeyond = 0;
            if (layout.VisibleWidth == 0 || layout.VisibleRows == 0)
                return pixels;

            var packRow = layout.HasOutside && plan.Depth < 8 ? canvasRow.Span : [];
            var writer = new GifRowWriter(output, stride, plan.Depth, packRow, layout, frame.Interlaced, checkBeyond, tableEntries);
            var rowSpan = row.Span;
            int x = GifLzwDecoder.Decode(span, frame.DataStart, frame.MinCodeSize, rowSpan, frame.Width, ref writer,
                tables.Prefix, tables.Length, tables.Suffix);

            if (!writer.Done)
            {
                // The data stopped short: finish the current row, then fill the rows not reached.
                int visible = layout.VisibleWidth;
                if (x < visible)
                    rowSpan[x..visible].Fill((byte)fill);
                writer.Write(rowSpan);
                rowSpan[..visible].Fill((byte)fill);
                while (!writer.Done)
                    writer.Write(rowSpan);
            }

            beyond = writer.Beyond;
            maxBeyond = writer.MaxBeyond;
            return pixels;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    private static void EnsureWithinLimits(ImageDecodeOptions options, in GifLayout layout, in Plan plan)
    {
        options.EnsureWithinLimits(ImageFormat.Gif, layout.CanvasWidth, layout.CanvasHeight, plan.Depth + (plan.Alpha ? 8 : 0));

        // The options may allow more than one array can hold; each plane is a single buffer.
        long plane = (long)layout.CanvasWidth * layout.CanvasHeight;
        if (plane > Array.MaxLength)
            throw ImagingException.LimitExceeded(ImageFormat.Gif, $"The image is {layout.CanvasWidth} x {layout.CanvasHeight}, more than one buffer can hold.");
    }

    private static PooledBuffer BuildAlpha(in GifLayout layout)
    {
        var alpha = PooledBuffer.RentCleared(layout.CanvasWidth * layout.CanvasHeight);
        var span = alpha.Span;
        int rows = layout.VisibleWidth > 0 ? layout.VisibleRows : 0;
        for (int y = 0; y < rows; y++)
            span.Slice((layout.Top + y) * layout.CanvasWidth + layout.Left, layout.VisibleWidth).Fill(255);
        return alpha;
    }

    private static byte[] BuildPalette(ReadOnlySpan<byte> span, in Frame frame, int tableEntries, int count)
    {
        // Entries past the table (indices the data used beyond it, and the outside entry) are black.
        var palette = new byte[count * 3];
        if (frame.Table >= 0)
        {
            span.Slice(frame.Table, tableEntries * 3).CopyTo(palette);
        }
        else
        {
            for (int i = 0; i < tableEntries; i++)
                palette[3 * i] = palette[3 * i + 1] = palette[3 * i + 2] = (byte)(i * 255 / (tableEntries - 1));
        }

        return palette;
    }

    private static ImagingException NoImage() =>
        ImagingException.Corrupt(ImageFormat.Gif, "The GIF ends before its first image.");

    /// <summary>The first image's descriptor. <see cref="Table"/> is -1 when there is no colour table.</summary>
    private readonly record struct Frame(int Left, int Top, int Width, int Height, bool Interlaced,
        int Table, int TableEntries, int MinCodeSize, int DataStart, int Transparent);

    private readonly ref struct LzwTables(ushort[] prefix, ushort[] length, PooledBuffer suffix)
    {
        public Span<ushort> Prefix { get; } = prefix.AsSpan(0, GifLzwDecoder.MaxCodes);
        public Span<ushort> Length { get; } = length.AsSpan(0, GifLzwDecoder.MaxCodes);
        public Span<byte> Suffix { get; } = suffix.Span;
    }

    /// <summary>
    /// The palette size, depth and outside index for a frame whose highest index is
    /// <c>frameMax</c>. Canvas outside the frame takes the transparent index when there is one;
    /// otherwise one more palette entry, keyed out; or, when the palette is already full, an
    /// alpha plane with the indices left as they are.
    /// </summary>
    private readonly record struct Plan(int Count, int Depth, int OutsideValue, bool Alpha)
    {
        public static Plan For(int frameMax, int transparent, bool hasOutside)
        {
            int count = frameMax + 1;
            int outsideValue = 0;
            bool alpha = false;
            if (hasOutside)
            {
                if (transparent >= 0)
                {
                    outsideValue = transparent;
                    count = Math.Max(count, transparent + 1);
                }
                else if (count < 256)
                {
                    outsideValue = count++;
                }
                else
                {
                    alpha = true;
                }
            }

            return new Plan(count, DepthFor(count), outsideValue, alpha);
        }

        private static int DepthFor(int count) => count switch
        {
            <= 2 => 1,
            <= 4 => 2,
            <= 16 => 4,
            _ => 8
        };
    }
}
