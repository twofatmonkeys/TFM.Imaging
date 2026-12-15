using System.Runtime.CompilerServices;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Png;

/// <summary>
/// Inflates, unfilters and converts a PNG's image data into the layout <see cref="PngLayout"/>
/// chose, a row at a time, so the only buffers the size of the image are the output planes.
/// </summary>
internal static class PngPixels
{
    private const ImageFormat Format = ImageFormat.Png;

    /// <summary>The inflate buffer holds at least one whole row and otherwise this much, to keep each zlib call worthwhile.</summary>
    private const int InflateChunk = 64 * 1024;

    // Adam7: the first column and row of each pass, and the step between them.
    private static ReadOnlySpan<byte> PassX => [0, 4, 0, 2, 0, 1, 0];
    private static ReadOnlySpan<byte> PassY => [0, 0, 4, 0, 2, 0, 1];
    private static ReadOnlySpan<byte> StepX => [8, 8, 4, 4, 2, 2, 1];
    private static ReadOnlySpan<byte> StepY => [8, 8, 8, 4, 4, 2, 2];

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, PngFile file, PngLayout layout, ImageDecodeOptions options)
    {
        var header = file.Header;
        int width = header.Width, height = header.Height;
        int outputBits = DecodedImage.ComponentsOf(layout.Colour) * layout.BitsPerComponent;
        long stride = ((long)width * outputBits + 7) / 8;
        long rowBytes = header.RowBytes(width);
        bool hasAlpha = layout.Alpha != AlphaKind.None;
        bool rowBuffers = header.Interlaced || layout.Rows != RowKind.Copy;

        long rawTotal = RawLength(header);
        long inflateBuffer = Math.Min(rawTotal, Math.Max(rowBytes + 1, InflateChunk));
        long pixelBytes = stride * height;
        long alphaBytes = hasAlpha ? (long)width * height : 0;
        long total = pixelBytes + alphaBytes + inflateBuffer
            + (rowBuffers ? 2 * rowBytes : 0)
            + (header.Interlaced ? stride + (hasAlpha ? width : 0) : 0);

        if (total > options.MaxDecodedBytes)
            throw ImagingException.LimitExceeded(Format, $"The PNG would need {total:N0} bytes to decode, more than the {options.MaxDecodedBytes:N0} allowed.");
        if (pixelBytes > Array.MaxLength || alphaBytes > Array.MaxLength || inflateBuffer > Array.MaxLength || 2 * rowBytes > Array.MaxLength)
            throw ImagingException.LimitExceeded(Format, "The PNG is too large for one buffer.");

        PngDecoder.CheckZlibStart(data.Span, file.Idat);

        PooledBuffer? pixels = null, alpha = null;
        try
        {
            // Interlaced images are written pixel by pixel across passes, so clear them to keep the
            // padding bits at the end of each row defined.
            pixels = header.Interlaced ? PooledBuffer.RentCleared((int)pixelBytes) : PooledBuffer.Rent((int)pixelBytes);
            alpha = hasAlpha ? PooledBuffer.Rent((int)alphaBytes) : null;

            using (var rows = new InflatedRows(data, file.Idat, rawTotal, (int)inflateBuffer))
            {
                var context = new RowContext(header, layout, (int)stride);
                if (header.Interlaced)
                    DecodeInterlaced(rows, context, pixels.Span, alpha is null ? [] : alpha.Span);
                else
                    DecodeSequential(rows, context, pixels.Span, alpha is null ? [] : alpha.Span);
            }

            // An alpha plane in which every pixel is opaque carries nothing.
            if (alpha is not null && alpha.Span.IndexOfAnyExcept((byte)255) < 0)
            {
                alpha.Dispose();
                alpha = null;
            }

            return new DecodedImage(Format, width, height, layout.Colour, layout.BitsPerComponent, pixels, alpha,
                layout.Palette, alpha is null && layout.Alpha == AlphaKind.None ? layout.ColourKey : null,
                resolution: file.Resolution, exif: file.Exif);
        }
        catch
        {
            pixels?.Dispose();
            alpha?.Dispose();
            throw;
        }
    }

    /// <summary>The inflated size of the image data: every row of every pass, each with its filter type byte.</summary>
    private static long RawLength(PngHeader header)
    {
        if (!header.Interlaced)
            return (header.RowBytes(header.Width) + 1) * header.Height;

        long total = 0;
        for (int pass = 0; pass < 7; pass++)
        {
            var (passWidth, passHeight) = PassSize(header, pass);
            if (passWidth > 0 && passHeight > 0)
                total += (header.RowBytes(passWidth) + 1) * passHeight;
        }
        return total;
    }

    private static (int Width, int Height) PassSize(PngHeader header, int pass) =>
        ((header.Width - PassX[pass] + StepX[pass] - 1) / StepX[pass],
         (header.Height - PassY[pass] + StepY[pass] - 1) / StepY[pass]);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeSequential(InflatedRows rows, RowContext context, Span<byte> pixels, Span<byte> alpha)
    {
        var header = context.Header;
        int width = header.Width, stride = context.Stride;
        int rowBytes = (int)header.RowBytes(width);
        int bpp = header.FilterBytes;

        if (context.Layout.Rows == RowKind.Copy)
        {
            // The unfiltered row is the output row, so unfilter straight into the output, using
            // the output row above as the previous row.
            for (int y = 0; y < header.Height; y++)
            {
                var row = rows.Next(rowBytes + 1);
                var output = pixels.Slice(y * stride, stride);
                var previous = y == 0 ? ReadOnlySpan<byte>.Empty : pixels.Slice((y - 1) * stride, stride);
                PngFilter.Unfilter(row[0], row[1..], previous, output, bpp);
                if (!alpha.IsEmpty)
                    context.PaletteAlphaRow(output, alpha.Slice(y * width, width), width);
            }
            return;
        }

        using var buffers = PooledBuffer.Rent(2 * rowBytes);
        var current = buffers.Span[..rowBytes];
        var previousRow = buffers.Span[rowBytes..];
        for (int y = 0; y < header.Height; y++)
        {
            var row = rows.Next(rowBytes + 1);
            PngFilter.Unfilter(row[0], row[1..], y == 0 ? [] : previousRow, current, bpp);
            context.Convert(current, pixels.Slice(y * stride, stride), alpha.IsEmpty ? [] : alpha.Slice(y * width, width), width);

            var swap = current;
            current = previousRow;
            previousRow = swap;
        }
    }

    private static void DecodeInterlaced(InflatedRows rows, RowContext context, Span<byte> pixels, Span<byte> alpha)
    {
        var header = context.Header;
        int width = header.Width, stride = context.Stride;
        int fullRowBytes = (int)header.RowBytes(width);
        int bpp = header.FilterBytes;
        bool copy = context.Layout.Rows == RowKind.Copy;
        bool hasAlpha = !alpha.IsEmpty;

        // Two rows at the file's depth for unfiltering, then one pass row at the output depth and
        // one of alpha to scatter from. No pass row is wider than a full row.
        using var buffers = PooledBuffer.Rent(2 * fullRowBytes + stride + (hasAlpha ? width : 0));
        var all = buffers.Span;
        var first = all[..fullRowBytes];
        var second = all.Slice(fullRowBytes, fullRowBytes);
        var passPixelsAll = all.Slice(2 * fullRowBytes, stride);
        var passAlphaAll = hasAlpha ? all.Slice(2 * fullRowBytes + stride, width) : [];
        int outputBits = DecodedImage.ComponentsOf(context.Layout.Colour) * context.Layout.BitsPerComponent;

        for (int pass = 0; pass < 7; pass++)
        {
            var (passWidth, passHeight) = PassSize(header, pass);
            if (passWidth <= 0 || passHeight <= 0)
                continue;

            int rowBytes = (int)header.RowBytes(passWidth);
            int passStride = (passWidth * outputBits + 7) / 8;
            var current = first[..rowBytes];
            var previous = second[..rowBytes];
            var passAlpha = hasAlpha ? passAlphaAll[..passWidth] : [];
            int x0 = PassX[pass], dx = StepX[pass];

            for (int j = 0; j < passHeight; j++)
            {
                var row = rows.Next(rowBytes + 1);
                PngFilter.Unfilter(row[0], row[1..], j == 0 ? [] : previous, current, bpp);

                ReadOnlySpan<byte> passPixels = current;
                if (copy)
                {
                    if (hasAlpha)
                        context.PaletteAlphaRow(current, passAlpha, passWidth);
                }
                else
                {
                    context.Convert(current, passPixelsAll[..passStride], passAlpha, passWidth);
                    passPixels = passPixelsAll[..passStride];
                }

                int y = PassY[pass] + j * StepY[pass];
                Scatter(passPixels, pixels.Slice(y * stride, stride), passWidth, x0, dx, outputBits);
                if (hasAlpha)
                {
                    var alphaRow = alpha.Slice(y * width, width);
                    for (int i = 0, x = x0; i < passWidth; i++, x += dx)
                        alphaRow[x] = passAlpha[i];
                }

                var swap = current;
                current = previous;
                previous = swap;
            }
        }
    }

    /// <summary>Writes the pixels of one pass row to every <paramref name="dx"/>th pixel of an output row.</summary>
    private static void Scatter(ReadOnlySpan<byte> pass, Span<byte> output, int count, int x0, int dx, int bitsPerPixel)
    {
        switch (bitsPerPixel)
        {
            case 8:
                for (int i = 0, x = x0; i < count; i++, x += dx)
                    output[x] = pass[i];
                break;
            case 24:
                for (int i = 0, x = x0 * 3, step = dx * 3; i < count; i++, x += step)
                {
                    output[x] = pass[3 * i];
                    output[x + 1] = pass[3 * i + 1];
                    output[x + 2] = pass[3 * i + 2];
                }
                break;
            default:
            {
                // 1, 2 or 4 bits: samples are packed most significant first.
                int mask = (1 << bitsPerPixel) - 1;
                for (int i = 0, x = x0; i < count; i++, x += dx)
                {
                    int from = i * bitsPerPixel;
                    int sample = (pass[from >> 3] >> (8 - bitsPerPixel - (from & 7))) & mask;
                    int to = x * bitsPerPixel;
                    int shift = 8 - bitsPerPixel - (to & 7);
                    output[to >> 3] = (byte)((output[to >> 3] & ~(mask << shift)) | (sample << shift));
                }
                break;
            }
        }
    }

    /// <summary>What row conversion needs, resolved once per image.</summary>
    private readonly struct RowContext(PngHeader header, PngLayout layout, int stride)
    {
        public PngHeader Header { get; } = header;

        public PngLayout Layout { get; } = layout;

        public int Stride { get; } = stride;

        /// <summary>Turns one unfiltered row at the file's depth into output samples and, where the layout has one, alpha.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Convert(ReadOnlySpan<byte> raw, Span<byte> output, Span<byte> alpha, int width)
        {
            switch (Layout.Rows)
            {
                case RowKind.Copy:
                    raw.CopyTo(output);
                    if (!alpha.IsEmpty)
                        PaletteAlphaRow(raw, alpha, width);
                    break;

                case RowKind.Grey16:
                    raw = raw[..(2 * width)];
                    output = output[..width];
                    if (alpha.IsEmpty)
                    {
                        for (int i = 0; i < output.Length; i++)
                            output[i] = raw[2 * i];
                    }
                    else
                    {
                        int key = Layout.Key16![0];
                        alpha = alpha[..width];
                        for (int i = 0; i < output.Length; i++)
                        {
                            output[i] = raw[2 * i];
                            alpha[i] = (raw[2 * i] << 8 | raw[2 * i + 1]) == key ? (byte)0 : (byte)255;
                        }
                    }
                    break;

                case RowKind.Rgb16:
                    raw = raw[..(6 * width)];
                    output = output[..(3 * width)];
                    if (alpha.IsEmpty)
                    {
                        for (int i = 0, s = 0; i < output.Length; i++, s += 2)
                            output[i] = raw[s];
                    }
                    else
                    {
                        var key = Layout.Key16!;
                        int r = key[0], g = key[1], b = key[2];
                        alpha = alpha[..width];
                        for (int p = 0; p < alpha.Length; p++)
                        {
                            int s = 6 * p, o = 3 * p;
                            output[o] = raw[s];
                            output[o + 1] = raw[s + 2];
                            output[o + 2] = raw[s + 4];
                            bool keyed = (raw[s] << 8 | raw[s + 1]) == r && (raw[s + 2] << 8 | raw[s + 3]) == g && (raw[s + 4] << 8 | raw[s + 5]) == b;
                            alpha[p] = keyed ? (byte)0 : (byte)255;
                        }
                    }
                    break;

                case RowKind.GreyAlpha8:
                    SplitAlpha(raw[..(2 * width)], output[..width], alpha[..width], 2, 1);
                    break;

                case RowKind.GreyAlpha16:
                    SplitAlpha(raw[..(4 * width)], output[..width], alpha[..width], 4, 1);
                    break;

                case RowKind.Rgba8:
                    SplitAlpha(raw[..(4 * width)], output[..(3 * width)], alpha[..width], 4, 3);
                    break;

                case RowKind.Rgba16:
                    SplitAlpha(raw[..(8 * width)], output[..(3 * width)], alpha[..width], 8, 3);
                    break;
            }
        }

        /// <summary>
        /// Separates interleaved colour and alpha. Each pixel is <paramref name="pixelBytes"/> long
        /// with <paramref name="colours"/> samples then alpha, at 8 bits or (when the pixel is twice
        /// as long as its samples) 16 bits, of which the high byte is kept.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void SplitAlpha(ReadOnlySpan<byte> raw, Span<byte> output, Span<byte> alpha, int pixelBytes, int colours)
        {
            int sampleBytes = pixelBytes / (colours + 1);
            switch (colours, sampleBytes)
            {
                case (1, 1):
                    for (int p = 0; p < alpha.Length; p++)
                    {
                        output[p] = raw[2 * p];
                        alpha[p] = raw[2 * p + 1];
                    }
                    break;
                case (1, 2):
                    for (int p = 0; p < alpha.Length; p++)
                    {
                        output[p] = raw[4 * p];
                        alpha[p] = raw[4 * p + 2];
                    }
                    break;
                case (3, 1):
                    SplitRgba8(raw, output, alpha, Vector128.IsHardwareAccelerated);
                    break;
                default:
                    for (int p = 0; p < alpha.Length; p++)
                    {
                        int s = 8 * p, o = 3 * p;
                        output[o] = raw[s];
                        output[o + 1] = raw[s + 2];
                        output[o + 2] = raw[s + 4];
                        alpha[p] = raw[s + 6];
                    }
                    break;
            }
        }

        /// <summary>Looks up the tRNS alpha of each palette index in a row.</summary>
        public void PaletteAlphaRow(ReadOnlySpan<byte> indices, Span<byte> alpha, int width)
        {
            var table = Layout.PaletteAlpha!;
            int depth = Header.BitDepth;
            alpha = alpha[..width];
            if (depth == 8)
            {
                indices = indices[..width];
                for (int i = 0; i < alpha.Length; i++)
                    alpha[i] = table[indices[i]];
                return;
            }

            int mask = (1 << depth) - 1;
            for (int i = 0; i < alpha.Length; i++)
            {
                int bit = i * depth;
                alpha[i] = table[(indices[bit >> 3] >> (8 - depth - (bit & 7))) & mask];
            }
        }
    }

    /// <summary>
    /// Separates a row of 8-bit RGBA into RGB and alpha, one pixel per byte of <paramref name="alpha"/>.
    /// <paramref name="vectorised"/> is off only in tests, to compare the two paths.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void SplitRgba8(ReadOnlySpan<byte> raw, Span<byte> output, Span<byte> alpha, bool vectorised)
    {
        raw = raw[..(4 * alpha.Length)];
        output = output[..(3 * alpha.Length)];
        int p = 0;
        if (vectorised)
        {
            // Four pixels a step. The colour store is a whole vector, 12 bytes of colour and 4 of
            // scratch that the next step overwrites, so the steps stop while 16 bytes still fit.
            ref byte source = ref MemoryMarshal.GetReference(raw);
            ref byte colour = ref MemoryMarshal.GetReference(output);
            for (int last = alpha.Length - 6; p <= last; p += 4)
            {
                var pixels = Vector128.LoadUnsafe(ref source, (nuint)(4 * p));
                Vector128.Shuffle(pixels, Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)).StoreUnsafe(ref colour, (nuint)(3 * p));
                MemoryMarshal.Write(alpha[p..], Vector128.Shuffle(pixels, Vector128.Create((byte)3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)).AsUInt32().ToScalar());
            }
        }

        for (; p < alpha.Length; p++)
        {
            int s = 4 * p, o = 3 * p;
            output[o] = raw[s];
            output[o + 1] = raw[s + 1];
            output[o + 2] = raw[s + 2];
            alpha[p] = raw[s + 3];
        }
    }

    /// <summary>
    /// Hands out whole filtered rows from the zlib stream. Inflates no more than the image needs,
    /// so a stream that would expand without bound (a zlib bomb) costs at most the image's size.
    /// </summary>
    private sealed class InflatedRows : IDisposable
    {
        private readonly ZLibStream _zlib;
        private readonly PooledBuffer _buffer;
        private long _remaining;
        private int _start;
        private int _end;

        public InflatedRows(ReadOnlyMemory<byte> data, List<Segment> segments, long total, int capacity)
        {
            _zlib = new ZLibStream(new IdatStream(data, segments), CompressionMode.Decompress);
            _buffer = PooledBuffer.Rent(capacity);
            _remaining = total;
        }

        /// <summary>The next <paramref name="length"/> inflated bytes, valid until the next call.</summary>
        public ReadOnlySpan<byte> Next(int length)
        {
            if (_end - _start < length)
                Fill(length);

            var row = _buffer.Span.Slice(_start, length);
            _start += length;
            return row;
        }

        private void Fill(int length)
        {
            var span = _buffer.Span;
            int held = _end - _start;
            span.Slice(_start, held).CopyTo(span);
            _start = 0;
            _end = held;

            try
            {
                while (_end < length)
                {
                    int want = (int)Math.Min(span.Length - _end, _remaining);
                    int read = want > 0 ? _zlib.Read(span.Slice(_end, want)) : 0;
                    if (read == 0)
                        throw ImagingException.Corrupt(Format, "The PNG image data ends before the last row.");
                    _end += read;
                    _remaining -= read;
                }
            }
            catch (InvalidDataException e)
            {
                throw ImagingException.Corrupt(Format, "The PNG image data is not a valid zlib stream.", e);
            }
        }

        public void Dispose()
        {
            _zlib.Dispose();
            _buffer.Dispose();
        }
    }

    /// <summary>
    /// The IDAT payloads read in sequence, straight from the file, so the compressed data is never
    /// joined into one buffer.
    /// </summary>
    private sealed class IdatStream(ReadOnlyMemory<byte> data, List<Segment> segments) : Stream
    {
        private int _segment;
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            while (_segment < segments.Count)
            {
                var segment = segments[_segment];
                int left = segment.Length - _offset;
                if (left == 0)
                {
                    _segment++;
                    _offset = 0;
                    continue;
                }

                int n = Math.Min(left, buffer.Length);
                data.Span.Slice(segment.Offset + _offset, n).CopyTo(buffer);
                _offset += n;
                return n;
            }

            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
