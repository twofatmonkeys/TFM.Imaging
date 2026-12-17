using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Writes baseline JPEG the way libjpeg-turbo does with its defaults (what Pillow, SkiaSharp and
/// most libraries produce): JFIF, the Annex K quantisation tables scaled by the IJG quality
/// formula, the standard Huffman tables, YCbCr at 4:2:0 or 4:4:4 or one grey component. The colour
/// conversion (jccolor.c), downsampling (jcsample.c), edge handling and dummy blocks (jcprepct.c,
/// jccoefct.c), forward DCT and quantiser (<see cref="JpegFdct"/>), Huffman coding (jchuff.c) and
/// marker order (jcmarker.c) follow libjpeg-turbo, so the file is byte for byte what it writes.
/// Metadata is written only when the options carry some, by <see cref="JpegMetadata.Write"/>, after
/// the JFIF segment; without, the file has none.
/// </summary>
internal static class JpegEncoder
{
    /// <summary>The Annex K luminance table, natural order.</summary>
    private static ReadOnlySpan<byte> LuminanceQuant =>
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56,
        14, 17, 22, 29, 51, 87, 80, 62, 18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];

    /// <summary>The Annex K chrominance table, natural order.</summary>
    private static ReadOnlySpan<byte> ChrominanceQuant =>
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99,
        47, 66, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    ];

    // The Annex K Huffman tables (jstdhuff.c): code counts per length, then symbols.
    private static ReadOnlySpan<byte> DcLuminanceBits => [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<byte> DcLuminanceValues => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static ReadOnlySpan<byte> DcChrominanceBits => [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<byte> DcChrominanceValues => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static ReadOnlySpan<byte> AcLuminanceBits => [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D];

    private static ReadOnlySpan<byte> AcLuminanceValues =>
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
        0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
        0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    private static ReadOnlySpan<byte> AcChrominanceBits => [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];

    private static ReadOnlySpan<byte> AcChrominanceValues =>
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
        0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
        0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    // Code and length per symbol of each standard table, as HuffmanCodes packs them.
    private static readonly uint[] DcLuminanceCodes = HuffmanCodes(DcLuminanceBits, DcLuminanceValues);
    private static readonly uint[] DcChrominanceCodes = HuffmanCodes(DcChrominanceBits, DcChrominanceValues);
    private static readonly uint[] AcLuminanceCodes = HuffmanCodes(AcLuminanceBits, AcLuminanceValues);
    private static readonly uint[] AcChrominanceCodes = HuffmanCodes(AcChrominanceBits, AcChrominanceValues);

    private sealed class Component(int id, int h, int v, int table)
    {
        public int Id { get; } = id;
        public int H { get; } = h;
        public int V { get; } = v;
        public int Table { get; } = table;
        public int WidthInBlocks { get; set; }
        public int HeightInBlocks { get; set; }
        public int LastDc { get; set; }
    }

    public static void Encode(PixelImage image, JpegEncodeOptions options, Stream destination)
    {
        if (image.Width > 65535 || image.Height > 65535)
            throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"JPEG holds at most 65,535 pixels a side; the image is {image.Width} x {image.Height}.");

        using var flattened = image.Layout == PixelLayout.Rgba8 ? image.Flatten(options.Background) : null;
        var source = flattened ?? image;
        bool grey = source.Layout == PixelLayout.Grey8;
        bool subsample = !grey && options.Subsampling == JpegSubsampling.Chroma420;

        Component[] components = grey
            ? [new Component(1, 1, 1, 0)]
            : [new Component(1, subsample ? 2 : 1, subsample ? 2 : 1, 0), new Component(2, 1, 1, 1), new Component(3, 1, 1, 1)];

        int maxH = components[0].H, maxV = components[0].V;
        int width = source.Width, height = source.Height;
        foreach (var c in components)
        {
            c.WidthInBlocks = (width * c.H + 8 * maxH - 1) / (8 * maxH);
            c.HeightInBlocks = (height * c.V + 8 * maxV - 1) / (8 * maxV);
        }

        Span<byte> luminance = stackalloc byte[64];
        Span<byte> chrominance = stackalloc byte[64];
        ScaleTable(LuminanceQuant, options.Quality, luminance);
        ScaleTable(ChrominanceQuant, options.Quality, chrominance);

        var writer = new JpegWriter(destination);
        try
        {
            WriteHeaders(ref writer, components, width, height, luminance, chrominance, grey, options.Metadata);

            Span<uint> divisors = stackalloc uint[2 * JpegFdct.DivisorsLength];
            JpegFdct.Divisors(luminance, divisors[..JpegFdct.DivisorsLength]);
            JpegFdct.Divisors(chrominance, divisors[JpegFdct.DivisorsLength..]);

            EncodeScan(ref writer, source, components, maxH, maxV, divisors);

            writer.FlushBits();
            writer.WriteMarker(0xD9);
            writer.Flush();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>jcparam.c: jpeg_quality_scaling and jpeg_add_quant_table with force_baseline.</summary>
    private static void ScaleTable(ReadOnlySpan<byte> basic, int quality, Span<byte> table)
    {
        int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        for (int i = 0; i < 64; i++)
            table[i] = (byte)Math.Clamp((basic[i] * scale + 50) / 100, 1, 255);
    }

    /// <summary>Per symbol, from canonical code counts: the code in the low 16 bits, its length above them.</summary>
    private static uint[] HuffmanCodes(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        var codes = new uint[256];
        uint code = 0;
        int k = 0;
        for (uint length = 1; length <= 16; length++)
        {
            for (int i = 0; i < bits[(int)length - 1]; i++)
                codes[values[k++]] = length << 16 | code++;
            code <<= 1;
        }

        return codes;
    }

    /// <summary>jcmarker.c order: SOI, JFIF APP0, a DQT per table, SOF0, a DHT per table, SOS.</summary>
    private static void WriteHeaders(ref JpegWriter writer, Component[] components, int width, int height,
        ReadOnlySpan<byte> luminance, ReadOnlySpan<byte> chrominance, bool grey, ImageMetadata? metadata)
    {
        writer.WriteMarker(0xD8);

        writer.WriteMarker(0xE0);
        writer.WriteBytes([0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);

        // Metadata segments go straight after JFIF's, where readers look for them.
        if (metadata is not null && !metadata.IsEmpty)
        {
            using var segments = new Internal.PooledStream(4096);
            JpegMetadata.Write(segments, metadata);
            writer.WriteBytes(segments.Written);
        }

        WriteQuantTable(ref writer, 0, luminance);
        if (!grey)
            WriteQuantTable(ref writer, 1, chrominance);

        writer.WriteMarker(0xC0);
        Span<byte> frame = stackalloc byte[8 + 3 * components.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)frame.Length);
        frame[2] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(frame[3..], (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(frame[5..], (ushort)width);
        frame[7] = (byte)components.Length;
        for (int i = 0; i < components.Length; i++)
        {
            frame[8 + 3 * i] = (byte)components[i].Id;
            frame[9 + 3 * i] = (byte)(components[i].H << 4 | components[i].V);
            frame[10 + 3 * i] = (byte)components[i].Table;
        }

        writer.WriteBytes(frame);

        WriteHuffmanTable(ref writer, 0x00, DcLuminanceBits, DcLuminanceValues);
        WriteHuffmanTable(ref writer, 0x10, AcLuminanceBits, AcLuminanceValues);
        if (!grey)
        {
            WriteHuffmanTable(ref writer, 0x01, DcChrominanceBits, DcChrominanceValues);
            WriteHuffmanTable(ref writer, 0x11, AcChrominanceBits, AcChrominanceValues);
        }

        writer.WriteMarker(0xDA);
        Span<byte> scan = stackalloc byte[6 + 2 * components.Length];
        BinaryPrimitives.WriteUInt16BigEndian(scan, (ushort)scan.Length);
        scan[2] = (byte)components.Length;
        for (int i = 0; i < components.Length; i++)
        {
            scan[3 + 2 * i] = (byte)components[i].Id;
            scan[4 + 2 * i] = (byte)(components[i].Table << 4 | components[i].Table);
        }

        scan[^3] = 0;
        scan[^2] = 63;
        scan[^1] = 0;
        writer.WriteBytes(scan);
    }

    private static void WriteQuantTable(ref JpegWriter writer, int id, ReadOnlySpan<byte> table)
    {
        writer.WriteMarker(0xDB);
        Span<byte> segment = stackalloc byte[67];
        BinaryPrimitives.WriteUInt16BigEndian(segment, 67);
        segment[2] = (byte)id;
        var natural = JpegDecoder.NaturalOrder;
        for (int i = 0; i < 64; i++)
            segment[3 + i] = table[natural[i]];
        writer.WriteBytes(segment);
    }

    private static void WriteHuffmanTable(ref JpegWriter writer, int classAndId, ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        writer.WriteMarker(0xC4);
        Span<byte> header = stackalloc byte[3];
        BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)(3 + 16 + values.Length));
        header[2] = (byte)classAndId;
        writer.WriteBytes(header);
        writer.WriteBytes(bits);
        writer.WriteBytes(values);
    }

    /// <summary>
    /// Encodes the image a row of MCUs at a time. Each row group is colour converted with the
    /// image's last column and last row repeated out to whole MCUs (jcprepct.c, jcsample.c), then
    /// downsampled, transformed and coded; blocks past a component's real width or height are
    /// libjpeg's dummy blocks: no AC, and the DC of the block before them in the MCU (jccoefct.c).
    /// </summary>
    private static void EncodeScan(ref JpegWriter writer, PixelImage source, Component[] components, int maxH, int maxV,
        ReadOnlySpan<uint> divisors)
    {
        int width = source.Width, height = source.Height;
        bool single = components.Length == 1;
        bool subsample = maxH == 2;
        int mcusAcross = single ? components[0].WidthInBlocks : (width + 8 * maxH - 1) / (8 * maxH);
        int mcusDown = single ? components[0].HeightInBlocks : (height + 8 * maxV - 1) / (8 * maxV);
        int groupWidth = mcusAcross * 8 * (single ? 1 : maxH);
        int groupRows = 8 * (single ? 1 : maxV);
        int planeSize = groupWidth * groupRows;

        // One row group: a full resolution plane per component, then the two chroma planes at
        // half size both ways when they are subsampled.
        using var buffer = PooledBuffer.Rent(planeSize * components.Length + (subsample ? planeSize / 2 : 0));
        var full = buffer.Span[..(planeSize * components.Length)];
        var halved = buffer.Span[full.Length..];

        Span<int> work = stackalloc int[64];
        Span<short> block = stackalloc short[64]; // in JpegFdct's layout
        bool vectorised = Vector128.IsHardwareAccelerated;
        var pixels = source.Span;
        int stride = source.Stride;

        for (int my = 0; my < mcusDown; my++)
        {
            // Colour convert the row group, repeating the last column and the last row of the image.
            for (int r = 0; r < groupRows; r++)
            {
                int y = my * groupRows + r;
                for (int c = 0; c < components.Length; c++)
                {
                    var row = full.Slice(c * planeSize + r * groupWidth, groupWidth);
                    if (y >= height)
                    {
                        full.Slice(c * planeSize + (r - 1) * groupWidth, groupWidth).CopyTo(row);
                        continue;
                    }

                    if (c == 0)
                    {
                        if (single)
                            pixels.Slice(y * stride, width).CopyTo(row);
                        else
                            RgbToYcc(pixels.Slice(y * stride, width * 3), row[..width], full.Slice(planeSize + r * groupWidth, width), full.Slice(2 * planeSize + r * groupWidth, width), vectorised);
                    }

                    row[width..].Fill(row[width - 1]);
                }
            }

            if (subsample)
            {
                Downsample(full.Slice(planeSize, planeSize), groupWidth, halved[..(planeSize / 4)], vectorised);
                Downsample(full.Slice(2 * planeSize, planeSize), groupWidth, halved[(planeSize / 4)..], vectorised);
            }

            for (int mx = 0; mx < mcusAcross; mx++)
            {
                for (int c = 0; c < components.Length; c++)
                {
                    var comp = components[c];
                    int across = single ? 1 : comp.H, down = single ? 1 : comp.V;
                    int lastColWidth = comp.WidthInBlocks % across == 0 ? across : comp.WidthInBlocks % across;
                    int lastRowHeight = comp.HeightInBlocks % down == 0 ? down : comp.HeightInBlocks % down;
                    int previousDc = 0;
                    var table = divisors.Slice(comp.Table * JpegFdct.DivisorsLength, JpegFdct.DivisorsLength);
                    uint[] dc = comp.Table == 0 ? DcLuminanceCodes : DcChrominanceCodes;
                    uint[] ac = comp.Table == 0 ? AcLuminanceCodes : AcChrominanceCodes;
                    bool half = subsample && c > 0;
                    ReadOnlySpan<byte> samples = half ? halved.Slice((c - 1) * (planeSize / 4), planeSize / 4) : full.Slice(c * planeSize, planeSize);
                    int samplesWidth = half ? groupWidth / 2 : groupWidth;
                    for (int v = 0; v < down; v++)
                    {
                        bool realRow = my < mcusDown - 1 || v < lastRowHeight;
                        int realBlocks = mx < mcusAcross - 1 ? across : lastColWidth;
                        int bottomDc = previousDc;
                        for (int h = 0; h < across; h++)
                        {
                            ulong nonZero = 0;
                            if (realRow && h < realBlocks)
                            {
                                int at = v * 8 * samplesWidth + (mx * across + h) * 8;
                                nonZero = JpegFdct.ForwardQuantise(samples[at..], samplesWidth, table, work, block, vectorised);
                            }
                            else
                            {
                                block.Clear();
                                block[0] = (short)(realRow ? previousDc : bottomDc);
                            }

                            previousDc = block[0];
                            EncodeBlock(ref writer, block, nonZero, comp, dc, ac);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// jccolor.c, rgb_ycc_convert, a row at a time, in its 16-bit fixed point: FIX(0.29900),
    /// FIX(0.58700) and FIX(0.11400) for Y, FIX(0.16874), FIX(0.33126) and FIX(0.5) for Cb,
    /// FIX(0.5), FIX(0.41869) and FIX(0.08131) for Cr. Y rounds to nearest; Cb and Cr add 128 and
    /// round with a half less one, as libjpeg does. <paramref name="vectorised"/> converts four
    /// pixels a step where the row is long enough.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RgbToYcc(ReadOnlySpan<byte> rgb, Span<byte> y, Span<byte> cb, Span<byte> cr, bool vectorised)
    {
        const int half = 1 << 15;
        const int chromaOffset = (128 << 16) + half - 1;
        int x = 0;
        if (vectorised)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                for (; 3 * x + 28 <= rgb.Length; x += 8)
                {
                    var first = Vector128.Create<byte>(rgb.Slice(3 * x, 16));
                    var second = Vector128.Create<byte>(rgb.Slice(3 * x + 12, 16));
                    var red = Vector256.Create(
                        Vector128.Shuffle(first, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 9, 0x80, 0x80, 0x80)),
                        Vector128.Shuffle(second, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 9, 0x80, 0x80, 0x80))).AsInt32();
                    var green = Vector256.Create(
                        Vector128.Shuffle(first, Vector128.Create((byte)1, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80, 7, 0x80, 0x80, 0x80, 10, 0x80, 0x80, 0x80)),
                        Vector128.Shuffle(second, Vector128.Create((byte)1, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80, 7, 0x80, 0x80, 0x80, 10, 0x80, 0x80, 0x80))).AsInt32();
                    var blue = Vector256.Create(
                        Vector128.Shuffle(first, Vector128.Create((byte)2, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 8, 0x80, 0x80, 0x80, 11, 0x80, 0x80, 0x80)),
                        Vector128.Shuffle(second, Vector128.Create((byte)2, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 8, 0x80, 0x80, 0x80, 11, 0x80, 0x80, 0x80))).AsInt32();

                    var luma = (red * 19595 + green * 38470 + blue * 7471 + Vector256.Create(half)) >> 16;
                    var blueDifference = (red * -11059 + green * -21709 + (blue << 15) + Vector256.Create(chromaOffset)) >> 16;
                    var redDifference = ((red << 15) + green * -27439 + blue * -5329 + Vector256.Create(chromaOffset)) >> 16;

                    var packed = (luma | blueDifference << 8 | redDifference << 16).AsByte();
                    var low = Vector128.Shuffle(packed.GetLower(), Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80)).AsUInt32();
                    var high = Vector128.Shuffle(packed.GetUpper(), Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80)).AsUInt32();
                    BinaryPrimitives.WriteUInt64LittleEndian(y.Slice(x, 8), low.GetElement(0) | (ulong)high.GetElement(0) << 32);
                    BinaryPrimitives.WriteUInt64LittleEndian(cb.Slice(x, 8), low.GetElement(1) | (ulong)high.GetElement(1) << 32);
                    BinaryPrimitives.WriteUInt64LittleEndian(cr.Slice(x, 8), low.GetElement(2) | (ulong)high.GetElement(2) << 32);
                }
            }

            // Each sample of four pixels in a 32-bit lane. The load takes 16 bytes for the 12 used.
            for (; 3 * x + 16 <= rgb.Length; x += 4)
            {
                var pixels = Vector128.Create<byte>(rgb.Slice(3 * x, 16));
                var red = Vector128.Shuffle(pixels, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 9, 0x80, 0x80, 0x80)).AsInt32();
                var green = Vector128.Shuffle(pixels, Vector128.Create((byte)1, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80, 7, 0x80, 0x80, 0x80, 10, 0x80, 0x80, 0x80)).AsInt32();
                var blue = Vector128.Shuffle(pixels, Vector128.Create((byte)2, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 8, 0x80, 0x80, 0x80, 11, 0x80, 0x80, 0x80)).AsInt32();

                var luma = (red * 19595 + green * 38470 + blue * 7471 + Vector128.Create(half)) >> 16;
                var blueDifference = (red * -11059 + green * -21709 + (blue << 15) + Vector128.Create(chromaOffset)) >> 16;
                var redDifference = ((red << 15) + green * -27439 + blue * -5329 + Vector128.Create(chromaOffset)) >> 16;

                // Every result is one byte of its lane: gather the four of each plane into a word.
                var planes = Vector128.Shuffle((luma | blueDifference << 8 | redDifference << 16).AsByte(),
                    Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 0x80, 0x80, 0x80, 0x80)).AsUInt32();
                BinaryPrimitives.WriteUInt32LittleEndian(y.Slice(x, 4), planes.GetElement(0));
                BinaryPrimitives.WriteUInt32LittleEndian(cb.Slice(x, 4), planes.GetElement(1));
                BinaryPrimitives.WriteUInt32LittleEndian(cr.Slice(x, 4), planes.GetElement(2));
            }
        }

        for (; x < y.Length; x++)
        {
            int red = rgb[3 * x], green = rgb[3 * x + 1], blue = rgb[3 * x + 2];
            y[x] = (byte)((19595 * red + 38470 * green + 7471 * blue + half) >> 16);
            cb[x] = (byte)((-11059 * red - 21709 * green + 32768 * blue + chromaOffset) >> 16);
            cr[x] = (byte)((32768 * red - 27439 * green - 5329 * blue + chromaOffset) >> 16);
        }
    }

    /// <summary>
    /// jcsample.c, h2v2_downsample: each 2x2 group is averaged with a rounding bias that
    /// alternates 1, 2 along the row. <paramref name="full"/> holds rows of
    /// <paramref name="width"/> samples, <paramref name="halved"/> takes half as many rows of
    /// half the width. <paramref name="vectorised"/> averages eight groups a step.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Downsample(ReadOnlySpan<byte> full, int width, Span<byte> halved, bool vectorised)
    {
        int halfWidth = width / 2;
        for (int y = 0; y < halved.Length / halfWidth; y++)
        {
            var top = full.Slice(2 * y * width, width);
            var bottom = full.Slice((2 * y + 1) * width, width);
            var to = halved.Slice(y * halfWidth, halfWidth);
            int x = 0;
            if (vectorised)
            {
                for (; x + 8 <= to.Length; x += 8)
                {
                    // As 16-bit lanes, each pair of samples is a low and a high byte.
                    var above = Vector128.Create<byte>(top.Slice(2 * x, 16)).AsUInt16();
                    var below = Vector128.Create<byte>(bottom.Slice(2 * x, 16)).AsUInt16();
                    var low = Vector128.Create((ushort)0xFF);
                    var sum = (above & low) + (above >> 8) + (below & low) + (below >> 8) + Vector128.Create((ushort)1, 2, 1, 2, 1, 2, 1, 2);
                    var average = sum >> 2;
                    BinaryPrimitives.WriteUInt64LittleEndian(to.Slice(x, 8), Vector128.Narrow(average, average).AsUInt64().ToScalar());
                }
            }

            for (; x < to.Length; x++)
                to[x] = (byte)((top[2 * x] + top[2 * x + 1] + bottom[2 * x] + bottom[2 * x + 1] + 1 + (x & 1)) >> 2);
        }
    }

    /// <summary>
    /// jchuff.c, encode_one_block, over a block in <see cref="JpegFdct"/>'s layout. Bit i of <paramref name="nonZero"/>
    /// is set where the coefficient at place i of the block is not zero; put in zigzag order, the
    /// mask makes a run of zeros one bit scan instead of a test per coefficient. Each code goes
    /// out with its value bits in one write.
    /// </summary>
    private static void EncodeBlock(ref JpegWriter writer, ReadOnlySpan<short> block, ulong nonZero, Component component, uint[] dc, uint[] ac)
    {
        var zigzag = JpegFdct.LayoutToZigzag;
        var places = JpegFdct.ZigzagToLayout;
        ulong coded = 0;
        for (ulong bits = nonZero; bits != 0; bits &= bits - 1)
            coded |= 1UL << zigzag[BitOperations.TrailingZeroCount(bits)];
        nonZero = coded;

        int diff = block[0] - component.LastDc;
        component.LastDc = block[0];
        int size = Category(diff);
        uint entry = dc[size];
        // A negative value is sent as the low bits of the value less one: value + (value >> 31).
        writer.WriteBits((entry & 0xFFFF) << size | (uint)(diff + (diff >> 31)) & ((1u << size) - 1), (int)(entry >> 16) + size);

        ulong left = nonZero >> 1;
        int k = 1;
        while (left != 0)
        {
            int run = BitOperations.TrailingZeroCount(left);
            k += run;
            left = left >> run >> 1;
            while (run > 15)
            {
                writer.WriteBits(ac[0xF0] & 0xFFFF, (int)(ac[0xF0] >> 16));
                run -= 16;
            }

            int value = block[places[k++]];
            size = Category(value);
            entry = ac[run << 4 | size];
            writer.WriteBits((entry & 0xFFFF) << size | (uint)(value + (value >> 31)) & ((1u << size) - 1), (int)(entry >> 16) + size);
        }

        // End of block, unless the last coefficient is coded.
        if (nonZero >> 63 == 0)
            writer.WriteBits(ac[0] & 0xFFFF, (int)(ac[0] >> 16));
    }

    /// <summary>The bits a value needs: Annex F's category. Branch free; no coefficient is int.MinValue.</summary>
    private static int Category(int value) => 32 - BitOperations.LeadingZeroCount((uint)((value ^ (value >> 31)) - (value >> 31)));
}

/// <summary>Buffers JPEG output: whole marker segments, and entropy coded bits with 0xFF stuffing.</summary>
internal struct JpegWriter : IDisposable
{
    private readonly Stream _destination;
    private readonly byte[] _buffer;
    private int _length;
    private ulong _bits;
    private int _count; // bits held in _bits: under 32 between writes

    public JpegWriter(Stream destination)
    {
        _destination = destination;
        _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    }

    public void WriteMarker(byte marker) => WriteBytes([0xFF, marker]);

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
            Put(b);
    }

    /// <summary>
    /// Writes <paramref name="length"/> bits (at most 32), most significant first.
    /// <paramref name="value"/> must have no bit set above them.
    /// </summary>
    public void WriteBits(uint value, int length)
    {
        _bits = _bits << length | value;
        _count += length;
        if (_count >= 32)
            WriteWord();
    }

    /// <summary>
    /// Moves the oldest 32 bits held to the buffer: in one store, unless one of the four bytes is
    /// 0xFF and needs its stuffed zero.
    /// </summary>
    private void WriteWord()
    {
        _count -= 32;
        uint word = (uint)(_bits >> _count);
        if (_length > _buffer.Length - 8)
            Flush();

        // A byte of the word is 0xFF where the same byte of its complement is zero.
        if (((~word - 0x01010101) & word & 0x80808080) == 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_length), word);
            _length += 4;
            return;
        }

        for (int shift = 24; shift >= 0; shift -= 8)
        {
            byte b = (byte)(word >> shift);
            _buffer[_length++] = b;
            if (b == 0xFF)
                _buffer[_length++] = 0;
        }
    }

    /// <summary>Writes out the bits held, the last byte padded with 1 bits as libjpeg does at the end of a scan.</summary>
    public void FlushBits()
    {
        int pad = -_count & 7;
        _bits = _bits << pad | ((1u << pad) - 1);
        _count += pad;
        while (_count > 0)
        {
            _count -= 8;
            byte b = (byte)(_bits >> _count);
            Put(b);
            if (b == 0xFF)
                Put(0);
        }
    }

    private void Put(byte b)
    {
        if (_length == _buffer.Length)
            Flush();
        _buffer[_length++] = b;
    }

    public void Flush()
    {
        _destination.Write(_buffer.AsSpan(0, _length));
        _length = 0;
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
}
