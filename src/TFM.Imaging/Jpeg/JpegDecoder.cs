using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Decodes JPEG samples: baseline, extended sequential and progressive Huffman coded frames, 8
/// bits per sample, 1, 3 or 4 components, any sampling factors from 1 to 4 whose ratios are whole,
/// restart intervals, and reduced-size decoding at 1/2, 1/4 and 1/8 through scaled IDCTs.
/// </summary>
/// <remarks>
/// <para>
/// Built to give libjpeg-turbo's output exactly (its accurate integer IDCT, fancy upsampling and
/// colour conversion, which are what Pillow and most libraries use by default), so it is tested
/// sample for sample against libjpeg-turbo.
/// </para>
/// <para>
/// A single scan holding every component is decoded a row of MCUs at a time straight into the
/// component planes. Otherwise (progressive, or sequential with a scan per component) the
/// coefficients are kept until the last scan, at 2 bytes per sample, counted against
/// <see cref="ImageDecodeOptions.MaxDecodedBytes"/> before anything is allocated.
/// </para>
/// <para>
/// Departures from libjpeg, all on damaged files: a missing Huffman table, a code not in its
/// table, a wrong restart marker and data that ends before EOI are <see cref="ImagingErrorKind.Corrupt"/>
/// rather than patched over. Scan data that stops at a marker is filled with zeros, as libjpeg does.
/// </para>
/// </remarks>
internal sealed class JpegDecoder
{
    private const int MaxTables = 4;

    /// <summary>Zigzag position to natural position, padded with 63 so a run past the end of a damaged block lands on the last coefficient, as libjpeg's table does.</summary>
    internal static ReadOnlySpan<byte> NaturalOrder =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55,
        62, 63,
        63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63
    ];

    /// <summary>Natural position to zigzag position: the inverse of <see cref="NaturalOrder"/>.</summary>
    private static ReadOnlySpan<byte> ZigzagOrder =>
    [
        0, 1, 5, 6, 14, 15, 27, 28, 2, 4, 7, 13, 16, 26, 29, 42,
        3, 8, 12, 17, 25, 30, 41, 43, 9, 11, 18, 24, 31, 40, 44, 53,
        10, 19, 23, 32, 39, 45, 52, 54, 20, 22, 33, 38, 46, 51, 55, 60,
        21, 34, 37, 47, 50, 56, 59, 61, 35, 36, 48, 49, 57, 58, 62, 63
    ];

    private readonly ReadOnlyMemory<byte> _data;
    private readonly ImageDecodeOptions _options;
    private readonly ushort[][] _quant = new ushort[MaxTables][];
    private readonly JpegHuffmanTable?[] _dcTables = new JpegHuffmanTable?[MaxTables];
    private readonly JpegHuffmanTable?[] _acTables = new JpegHuffmanTable?[MaxTables];
    private int _restartInterval;
    private bool _jfif;
    private int _adobeTransform = -1;

    private JpegFrame? _frame;
    private bool _progressive;
    private int _eobRun;

    private JpegDecoder(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        _data = data;
        _options = options;
    }

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options, Resolution resolution, ExifData? exif)
    {
        var decoder = new JpegDecoder(data, options);
        try
        {
            decoder.ReadAll();
            return JpegOutput.Build(decoder._frame!, decoder.ColourSpace(), resolution, exif);
        }
        finally
        {
            decoder._frame?.Dispose();
        }
    }

    /// <summary>Walks every segment and scan up to EOI.</summary>
    private void ReadAll()
    {
        var span = _data.Span;
        int pos = 2;
        bool scanned = false;
        while (true)
        {
            while (pos < span.Length && span[pos] != 0xFF)
                pos++;
            while (pos < span.Length && span[pos] == 0xFF)
                pos++;
            if (pos >= span.Length)
                throw Corrupt(scanned ? "The JPEG ends before its end of image marker." : "The JPEG ends before its first scan.");

            byte marker = span[pos++];
            if (marker is 0x00 or 0x01 or >= 0xD0 and <= 0xD7)
                continue;
            if (marker == 0xD9)
            {
                if (!scanned)
                    throw Corrupt("The JPEG ends before its first scan.");
                break;
            }

            if (pos + 2 > span.Length)
                throw Corrupt("A JPEG segment is truncated.");
            int length = BinaryPrimitives.ReadUInt16BigEndian(span[pos..]);
            if (length < 2 || pos + length > span.Length)
                throw Corrupt($"A JPEG segment (marker 0x{marker:X2}) is truncated.");
            var payload = span.Slice(pos + 2, length - 2);
            pos += length;

            switch (marker)
            {
                case 0xC0:
                case 0xC1:
                case 0xC2:
                    if (_frame is not null)
                        throw Corrupt("The JPEG has more than one frame header.");
                    _progressive = marker == 0xC2;
                    _frame = JpegFrame.Read(payload, _options);
                    break;
                case 0xC4:
                    ReadHuffmanTables(payload);
                    break;
                case 0xDB:
                    ReadQuantTables(payload);
                    break;
                case 0xDD:
                    if (payload.Length < 2)
                        throw Corrupt("The JPEG restart interval segment is truncated.");
                    _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(payload);
                    break;
                case 0xE0:
                    if (payload.Length >= 14 && payload.StartsWith("JFIF\0"u8))
                        _jfif = true;
                    break;
                case 0xEE:
                    if (payload.Length >= 12 && payload.StartsWith("Adobe"u8) && _adobeTransform < 0)
                        _adobeTransform = payload[11];
                    break;
                case 0xDA:
                    if (_frame is null)
                        throw Corrupt("The JPEG has a scan before its frame header.");
                    pos = ReadScan(payload, pos);
                    scanned = true;
                    break;
            }
        }

        if (_frame!.Coefficients)
        {
            _frame.TransformStoredBlocks();
        }
        else
        {
            // A component no scan covered would otherwise show whatever the pooled buffer last
            // held; libjpeg leaves it mid grey.
            foreach (var component in _frame.Components)
            {
                if (component.Quant is null)
                    component.Plane!.Span.Fill(128);
            }
        }
    }

    private void ReadQuantTables(ReadOnlySpan<byte> payload)
    {
        while (payload.Length > 0)
        {
            int precision = payload[0] >> 4, id = payload[0] & 15;
            int size = precision == 0 ? 64 : 128;
            if (id >= MaxTables || precision > 1 || payload.Length < 1 + size)
                throw Corrupt("A JPEG quantisation table is not valid.");

            var table = new ushort[64];
            for (int i = 0; i < 64; i++)
            {
                table[NaturalOrder[i]] = precision == 0
                    ? payload[1 + i]
                    : BinaryPrimitives.ReadUInt16BigEndian(payload[(1 + 2 * i)..]);
            }

            _quant[id] = table;
            payload = payload[(1 + size)..];
        }
    }

    private void ReadHuffmanTables(ReadOnlySpan<byte> payload)
    {
        while (payload.Length > 0)
        {
            if (payload.Length < 17)
                throw Corrupt("A JPEG Huffman table is truncated.");

            int tableClass = payload[0] >> 4, id = payload[0] & 15;
            if (tableClass > 1 || id >= MaxTables)
                throw Corrupt("A JPEG Huffman table has an invalid class or number.");

            var counts = payload.Slice(1, 16);
            int total = 0;
            foreach (byte count in counts)
                total += count;
            if (total > 256 || payload.Length < 17 + total)
                throw Corrupt("A JPEG Huffman table is truncated or has too many symbols.");

            var table = JpegHuffmanTable.Build(counts, payload.Slice(17, total));
            if (tableClass == 0)
                _dcTables[id] = table;
            else
                _acTables[id] = table;
            payload = payload[(17 + total)..];
        }
    }

    /// <summary>
    /// The colour space libjpeg assumes (jdapimin.c, default_decompress_parms): a JFIF marker or
    /// component IDs 1, 2, 3 mean YCbCr, an Adobe marker's transform decides, IDs 'R', 'G', 'B' mean
    /// RGB; four components are YCCK only when an Adobe marker says so.
    /// </summary>
    private JpegColourSpace ColourSpace()
    {
        var frame = _frame!;
        switch (frame.Components.Length)
        {
            case 1:
                return JpegColourSpace.Grey;
            case 3:
                if (_jfif)
                    return JpegColourSpace.YCbCr;
                if (_adobeTransform >= 0)
                    return _adobeTransform == 0 ? JpegColourSpace.Rgb : JpegColourSpace.YCbCr;
                var c = frame.Components;
                return c[0].Id == 'R' && c[1].Id == 'G' && c[2].Id == 'B' ? JpegColourSpace.Rgb : JpegColourSpace.YCbCr;
            default:
                if (_adobeTransform < 0)
                    return JpegColourSpace.Cmyk;
                return _adobeTransform == 0 ? JpegColourSpace.InvertedCmyk : JpegColourSpace.InvertedYcck;
        }
    }

    /// <summary>Reads a scan header and decodes its data. Returns the position after the data.</summary>
    private int ReadScan(ReadOnlySpan<byte> header, int dataStart)
    {
        var frame = _frame!;
        if (header.Length < 1)
            throw Corrupt("The JPEG scan header is truncated.");
        int count = header[0];
        if (count is < 1 or > 4 || header.Length < 1 + 2 * count + 3)
            throw Corrupt("The JPEG scan header is truncated or names too many components.");

        var components = new JpegComponent[count];
        for (int i = 0; i < count; i++)
        {
            int id = header[1 + 2 * i];
            int tables = header[2 + 2 * i];
            var component = Array.Find(frame.Components, c => c.Id == id)
                ?? throw Corrupt($"The JPEG scan names component {id}, which the frame does not have.");
            if (Array.IndexOf(components, component) >= 0)
                throw Corrupt("The JPEG scan names a component twice.");
            component.DcTable = tables >> 4;
            component.AcTable = tables & 15;
            components[i] = component;
        }

        int ss = header[1 + 2 * count];
        int se = header[2 + 2 * count];
        int ah = header[3 + 2 * count] >> 4;
        int al = header[3 + 2 * count] & 15;

        var kind = ScanKind.Sequential;
        if (_progressive)
        {
            bool dc = ss == 0;
            bool bad = dc ? se != 0 : se < ss || se > 63 || count != 1;
            if (bad || (ah != 0 && al != ah - 1) || al > 13)
                throw Corrupt($"The JPEG progressive scan parameters (Ss {ss}, Se {se}, Ah {ah}, Al {al}) are not valid.");
            kind = (dc, ah != 0) switch
            {
                (true, false) => ScanKind.DcFirst,
                (true, true) => ScanKind.DcRefine,
                (false, false) => ScanKind.AcFirst,
                _ => ScanKind.AcRefine
            };
        }

        foreach (var component in components)
        {
            if (_quant[component.QuantTable] is null)
                throw Corrupt($"The JPEG uses quantisation table {component.QuantTable}, which it does not define.");
            bool needsDc = kind is ScanKind.Sequential or ScanKind.DcFirst;
            bool needsAc = kind is ScanKind.Sequential or ScanKind.AcFirst or ScanKind.AcRefine;
            if ((needsDc && (component.DcTable >= MaxTables || _dcTables[component.DcTable] is null)) ||
                (needsAc && (component.AcTable >= MaxTables || _acTables[component.AcTable] is null)))
                throw Corrupt("The JPEG scan uses a Huffman table it does not define.");
        }

        // libjpeg fixes a component's quantisation table at the first scan that includes it; a DQT
        // segment between scans only affects components not seen yet.
        foreach (var component in components)
            component.Quant ??= _quant[component.QuantTable];

        // Each sequential scan completes its components, so it decodes straight to samples; a
        // progressive frame keeps coefficients until the last scan.
        if (!frame.Allocated)
            frame.Allocate(_options, keepCoefficients: _progressive);

        var bits = new JpegBitReader(_data.Span, dataStart);
        DecodeScan(ref bits, components, kind, ss, se, al);
        bits.CheckNotPastEnd();
        return bits.Position;
    }

    private enum ScanKind
    {
        Sequential,
        DcFirst,
        DcRefine,
        AcFirst,
        AcRefine
    }

    private void DecodeScan(ref JpegBitReader bits, JpegComponent[] components, ScanKind kind, int ss, int se, int al)
    {
        var frame = _frame!;
        foreach (var component in components)
            component.DcPrediction = 0;
        _eobRun = 0;

        Span<short> scratch = stackalloc short[64];
        int restartsLeft = _restartInterval;
        int nextRestart = 0;

        // One component in a scan is never interleaved: its MCU is one block, in raster order over
        // the blocks the component really has.
        bool single = components.Length == 1;
        int mcusAcross = single ? components[0].WidthInBlocks : frame.McusAcross;
        int mcusDown = single ? components[0].HeightInBlocks : frame.McusDown;
        long totalMcus = (long)mcusAcross * mcusDown;
        long mcu = 0;

        for (int my = 0; my < mcusDown; my++)
        {
            for (int mx = 0; mx < mcusAcross; mx++, mcu++)
            {
                if (_restartInterval > 0)
                {
                    if (restartsLeft == 0)
                    {
                        bits.Restart(nextRestart++);
                        foreach (var component in components)
                            component.DcPrediction = 0;
                        _eobRun = 0;
                        restartsLeft = _restartInterval;
                    }

                    restartsLeft--;
                }

                // Once the data has run out, libjpeg decodes nothing more in this restart
                // interval: sequential blocks come out with no coefficients (mid grey), and
                // progressive ones keep what earlier scans gave them.
                bool insufficient = bits.Insufficient;
                foreach (var component in components)
                {
                    int across = single ? 1 : component.H;
                    int down = single ? 1 : component.V;
                    for (int v = 0; v < down; v++)
                    {
                        for (int h = 0; h < across; h++)
                        {
                            int bx = single ? mx : mx * component.H + h;
                            int by = single ? my : my * component.V + v;
                            if (!insufficient)
                            {
                                DecodeBlock(ref bits, component, kind, ss, se, al, bx, by, scratch);
                            }
                            else if (kind == ScanKind.Sequential)
                            {
                                scratch.Clear();
                                frame.TransformBlock(component, scratch, bx, by);
                            }
                        }
                    }
                }

                if (mcu + 1 < totalMcus)
                    bits.CheckNotPastEnd();
            }

        }
    }

    private void DecodeBlock(ref JpegBitReader bits, JpegComponent component, ScanKind kind, int ss, int se, int al, int bx, int by, scoped Span<short> scratch)
    {
        var frame = _frame!;
        Span<short> block = frame.Coefficients ? component.Block(bx, by) : scratch;
        switch (kind)
        {
            case ScanKind.Sequential:
                block.Clear();
                DecodeSequential(ref bits, component, block);
                frame.TransformBlock(component, block, bx, by);
                break;
            case ScanKind.DcFirst:
            {
                int s = _dcTables[component.DcTable]!.Decode(ref bits);
                int diff = bits.Receive(s);
                component.DcPrediction += diff;
                block[0] = (short)(component.DcPrediction << al);
                break;
            }
            case ScanKind.DcRefine:
                if (bits.Bit())
                    block[0] |= (short)(1 << al);
                break;
            case ScanKind.AcFirst:
                DecodeAcFirst(ref bits, _acTables[component.AcTable]!, block, ss, se, al);
                break;
            default:
                DecodeAcRefine(ref bits, _acTables[component.AcTable]!, block, ss, se, al);
                break;
        }
    }

    private void DecodeSequential(ref JpegBitReader bits, JpegComponent component, scoped Span<short> block)
    {
        int s = _dcTables[component.DcTable]!.Decode(ref bits);
        component.DcPrediction += bits.Receive(s);
        block[0] = (short)component.DcPrediction;

        var ac = _acTables[component.AcTable]!;
        var natural = NaturalOrder;
        for (int k = 1; k < 64; k++)
        {
            int rs = ac.Decode(ref bits);
            int r = rs >> 4;
            s = rs & 15;
            if (s != 0)
            {
                k += r;
                block[natural[k]] = (short)bits.Receive(s);
            }
            else
            {
                if (r != 15)
                    break;
                k += 15;
            }
        }
    }

    private void DecodeAcFirst(ref JpegBitReader bits, JpegHuffmanTable ac, scoped Span<short> block, int ss, int se, int al)
    {
        if (_eobRun > 0)
        {
            _eobRun--;
            return;
        }

        var natural = NaturalOrder;
        for (int k = ss; k <= se; k++)
        {
            int rs = ac.Decode(ref bits);
            int r = rs >> 4;
            int s = rs & 15;
            if (s != 0)
            {
                k += r;
                block[natural[k]] = (short)(bits.Receive(s) << al);
            }
            else if (r == 15)
            {
                k += 15;
            }
            else
            {
                _eobRun = 1 << r;
                if (r != 0)
                    _eobRun += bits.Bits(r);
                _eobRun--;
                break;
            }
        }
    }

    /// <summary>Successive approximation refinement of AC coefficients: jdphuff.c, decode_mcu_AC_refine.</summary>
    private void DecodeAcRefine(ref JpegBitReader bits, JpegHuffmanTable ac, scoped Span<short> block, int ss, int se, int al)
    {
        var natural = NaturalOrder;
        int p1 = 1 << al;
        int m1 = -1 << al;
        int k = ss;

        // The band's coefficients that are already non-zero, a bit for each zigzag position.
        // Those take a correction bit and the rest are counted as zeros, so the walks below step
        // from one set bit to the next instead of looking at every coefficient. A coefficient
        // this scan places is always behind the position the walk goes on from, so the bits
        // need no update.
        ulong known = NonZero(block, Vector128.IsHardwareAccelerated) & (~0UL << ss) & (~0UL >> (63 - se));

        if (_eobRun == 0)
        {
            for (; k <= se; k++)
            {
                int rs = ac.Decode(ref bits);
                int r = rs >> 4;
                int s = rs & 15;
                if (s != 0)
                {
                    // Only a magnitude of 1 is valid here; libjpeg warns and carries on, as this does.
                    s = bits.Bit() ? p1 : m1;
                }
                else if (r != 15)
                {
                    _eobRun = 1 << r;
                    if (r != 0)
                        _eobRun += bits.Bits(r);
                    break;
                }

                // Pass over coefficients already non-zero, adding a correction bit to each, and r
                // zero coefficients, to reach where the new one goes.
                do
                {
                    // The zeros from here to the next non-zero coefficient, or to the band's end.
                    ulong rest = known >> k;
                    int zeros = rest != 0 ? BitOperations.TrailingZeroCount(rest) : se - k + 1;
                    if (r < zeros)
                    {
                        k += r;
                        break;
                    }

                    k += zeros;
                    r -= zeros;
                    if (k > se)
                        break;

                    int at = natural[k];
                    if (bits.Bit() && (block[at] & p1) == 0)
                        block[at] = (short)(block[at] >= 0 ? block[at] + p1 : block[at] + m1);
                    k++;
                }
                while (k <= se);

                if (s != 0)
                    block[natural[k]] = (short)s;
            }
        }

        if (_eobRun > 0)
        {
            // The rest of the band is in an end-of-band run: only correction bits remain, one
            // for each coefficient already non-zero.
            for (ulong rest = k <= se ? known >> k : 0; rest != 0; rest &= rest - 1)
            {
                int at = natural[k + BitOperations.TrailingZeroCount(rest)];
                if (bits.Bit() && (block[at] & p1) == 0)
                    block[at] = (short)(block[at] >= 0 ? block[at] + p1 : block[at] + m1);
            }

            _eobRun--;
        }
    }

    /// <summary>
    /// Which of a block's 64 coefficients are non-zero: bit k is the coefficient at zigzag
    /// position k. <paramref name="vectorised"/> is for tests; production passes
    /// <see cref="Vector128.IsHardwareAccelerated"/>.
    /// </summary>
    internal static ulong NonZero(ReadOnlySpan<short> block, bool vectorised)
    {
        // By natural position first, eight coefficients a step.
        ulong present = 0;
        if (vectorised)
        {
            for (int i = 0; i < 64; i += 8)
            {
                uint zero = Vector128.Equals(Vector128.Create<short>(block.Slice(i, 8)), Vector128<short>.Zero).ExtractMostSignificantBits();
                present |= (ulong)(zero ^ 0xFF) << i;
            }
        }
        else
        {
            for (int i = 0; i < 64; i++)
            {
                if (block[i] != 0)
                    present |= 1UL << i;
            }
        }

        var zigzag = ZigzagOrder;
        ulong mask = 0;
        for (; present != 0; present &= present - 1)
            mask |= 1UL << zigzag[BitOperations.TrailingZeroCount(present)];
        return mask;
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Jpeg, message);
}

/// <summary>The colour space of a JPEG's components, and for four components whether they are stored inverted.</summary>
internal enum JpegColourSpace
{
    Grey,
    YCbCr,
    Rgb,
    Cmyk,
    InvertedCmyk,
    InvertedYcck
}

/// <summary>One frame component: its sampling, its plane of samples, and its coefficients when they are kept.</summary>
internal sealed class JpegComponent
{
    public int Id;
    public int H;
    public int V;
    public int QuantTable;

    /// <summary>The quantisation table, in natural order, as it stood at the first scan holding this component.</summary>
    public ushort[]? Quant;
    public int DcTable;
    public int AcTable;
    public int DcPrediction;

    /// <summary>Blocks the component really has across and down (libjpeg's width_in_blocks, height_in_blocks).</summary>
    public int WidthInBlocks;
    public int HeightInBlocks;

    /// <summary>Blocks across and down when padded to whole MCUs; the plane and coefficient store are this big.</summary>
    public int BlocksAcross;
    public int BlocksDown;

    /// <summary>The IDCT output size of one block: 8, 4, 2 or 1.</summary>
    public int BlockSize;

    /// <summary>The component's real size at <see cref="BlockSize"/> (libjpeg's downsampled_width, downsampled_height).</summary>
    public int Width;
    public int Height;

    public PooledBuffer? Plane;
    public int PlaneStride;
    public short[]? Store;

    public Span<short> Block(int bx, int by) => Store.AsSpan((by * BlocksAcross + bx) * 64, 64);
}

/// <summary>A frame: its components, MCU layout, output scale and buffers.</summary>
internal sealed class JpegFrame : IDisposable
{
    private JpegFrame(int width, int height, JpegComponent[] components)
    {
        Width = width;
        Height = height;
        Components = components;
    }

    public int Width { get; }
    public int Height { get; }
    public JpegComponent[] Components { get; }
    public int MaxH { get; private set; }
    public int MaxV { get; private set; }
    public int McusAcross { get; private set; }
    public int McusDown { get; private set; }

    /// <summary>The smallest IDCT size, which sets the output scale: 8 for full size, 4, 2 or 1.</summary>
    public int Scale { get; private set; } = 8;
    public int OutputWidth => (int)(((long)Width * Scale + 7) / 8);
    public int OutputHeight => (int)(((long)Height * Scale + 7) / 8);

    public bool Allocated { get; private set; }
    public bool Coefficients { get; private set; }

    public static JpegFrame Read(ReadOnlySpan<byte> payload, ImageDecodeOptions options)
    {
        // The header reader has already checked the precision, size and component count.
        int height = BinaryPrimitives.ReadUInt16BigEndian(payload[1..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(payload[3..]);
        int count = payload[5];
        var components = new JpegComponent[count];
        for (int i = 0; i < count; i++)
        {
            var c = payload.Slice(6 + 3 * i, 3);
            int h = c[1] >> 4, v = c[1] & 15;
            if (h is < 1 or > 4 || v is < 1 or > 4)
                throw ImagingException.Corrupt(ImageFormat.Jpeg, $"A JPEG component has sampling factors {h} x {v}; 1 to 4 are valid.");
            if (c[2] >= 4)
                throw ImagingException.Corrupt(ImageFormat.Jpeg, $"A JPEG component uses quantisation table {c[2]}; 0 to 3 are valid.");
            int id = c[0];
            if (Array.Exists(components, x => x is not null && x.Id == id))
                throw ImagingException.Corrupt(ImageFormat.Jpeg, "Two JPEG components have the same ID.");
            components[i] = new JpegComponent { Id = id, H = h, V = v, QuantTable = c[2] };
        }

        var frame = new JpegFrame(width, height, components);
        frame.Layout(options);
        return frame;
    }

    /// <summary>
    /// The MCU grid, the output scale and each component's IDCT size, as libjpeg-turbo chooses
    /// them (jdmaster.c, jpeg_core_output_dimensions): a component sampled more coarsely than the
    /// largest gets a larger IDCT instead of upsampling, where its ratio allows.
    /// </summary>
    private void Layout(ImageDecodeOptions options)
    {
        MaxH = Components.Max(c => c.H);
        MaxV = Components.Max(c => c.V);
        McusAcross = (Width + 8 * MaxH - 1) / (8 * MaxH);
        McusDown = (Height + 8 * MaxV - 1) / (8 * MaxV);

        if (options.TargetSize is { } target)
        {
            foreach (int scale in (ReadOnlySpan<int>)[1, 2, 4])
            {
                if (((long)Width * scale + 7) / 8 >= target.Width && ((long)Height * scale + 7) / 8 >= target.Height)
                {
                    Scale = scale;
                    break;
                }
            }
        }

        foreach (var c in Components)
        {
            int size = Scale;
            while (size < 8 && MaxH * Scale % (c.H * size * 2) == 0 && MaxV * Scale % (c.V * size * 2) == 0)
                size *= 2;

            c.BlockSize = size;
            c.WidthInBlocks = (int)(((long)Width * c.H + 8 * MaxH - 1) / (8 * MaxH));
            c.HeightInBlocks = (int)(((long)Height * c.V + 8 * MaxV - 1) / (8 * MaxV));
            c.BlocksAcross = Components.Length == 1 ? c.WidthInBlocks : McusAcross * c.H;
            c.BlocksDown = Components.Length == 1 ? c.HeightInBlocks : McusDown * c.V;
            c.Width = (int)(((long)Width * c.H * size + 8 * MaxH - 1) / (8 * MaxH));
            c.Height = (int)(((long)Height * c.V * size + 8 * MaxV - 1) / (8 * MaxV));
            c.PlaneStride = c.BlocksAcross * size;
        }
    }

    /// <summary>
    /// Allocates the planes, and the coefficient store when scans must be combined, once the total
    /// with the output is known to be within <see cref="ImageDecodeOptions.MaxDecodedBytes"/>.
    /// </summary>
    public void Allocate(ImageDecodeOptions options, bool keepCoefficients)
    {
        long planes = 0, store = 0;
        foreach (var c in Components)
        {
            long plane = (long)c.PlaneStride * c.BlocksDown * c.BlockSize;
            long coefficients = (long)c.BlocksAcross * c.BlocksDown * 64;
            if (plane > Array.MaxLength || (keepCoefficients && coefficients > Array.MaxLength))
                throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The JPEG is {Width} x {Height}, more than one buffer can hold.");
            planes += plane;
            store += coefficients * 2;
        }

        long output = (long)OutputWidth * OutputHeight * Components.Length;
        long total = planes + output + (keepCoefficients ? store : 0);
        if (total > options.MaxDecodedBytes)
            throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The JPEG would need {total:N0} bytes to decode, more than the {options.MaxDecodedBytes:N0} allowed.");
        if (output > Array.MaxLength)
            throw ImagingException.LimitExceeded(ImageFormat.Jpeg, $"The JPEG is {Width} x {Height}, more than one buffer can hold.");

        Coefficients = keepCoefficients;
        foreach (var c in Components)
        {
            c.Plane = PooledBuffer.Rent(c.PlaneStride * c.BlocksDown * c.BlockSize);
            if (keepCoefficients)
            {
                c.Store = ArrayPool<short>.Shared.Rent(c.BlocksAcross * c.BlocksDown * 64);
                Array.Clear(c.Store, 0, c.BlocksAcross * c.BlocksDown * 64);
            }
        }

        Allocated = true;
    }

    /// <summary>Runs the component's IDCT on one block into its place in the plane.</summary>
    public void TransformBlock(JpegComponent c, ReadOnlySpan<short> block, int bx, int by)
    {
        int size = c.BlockSize;
        var quant = c.Quant!;
        var target = c.Plane!.Span[(by * size * c.PlaneStride + bx * size)..];
        switch (size)
        {
            case 8:
                JpegIdct.Idct8x8(block, quant, target, c.PlaneStride);
                break;
            case 4:
                JpegIdct.Idct4x4(block, quant, target, c.PlaneStride);
                break;
            case 2:
                JpegIdct.Idct2x2(block, quant, target, c.PlaneStride);
                break;
            default:
                JpegIdct.Idct1x1(block, quant, target);
                break;
        }
    }

    /// <summary>
    /// After the last scan of a frame whose coefficients were kept: every real block to samples.
    /// A component no scan included has no table and stays as allocated, as libjpeg leaves it
    /// zero; its blocks are then all zero coefficients, which is mid grey.
    /// </summary>
    public void TransformStoredBlocks()
    {
        foreach (var c in Components)
        {
            c.Quant ??= new ushort[64];
            for (int by = 0; by < c.HeightInBlocks; by++)
            {
                for (int bx = 0; bx < c.WidthInBlocks; bx++)
                    TransformBlock(c, c.Block(bx, by), bx, by);
            }
        }
    }


    public void Dispose()
    {
        foreach (var c in Components)
        {
            c.Plane?.Dispose();
            c.Plane = null;
            if (c.Store is not null)
                ArrayPool<short>.Shared.Return(c.Store);
            c.Store = null;
        }
    }
}
