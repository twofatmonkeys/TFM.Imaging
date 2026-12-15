// Decodes the WebP lossless (VP8L) bitstream of RFC 9649 section 3. The structure (sub-image
// recursion, Huffman group mapping, lazy colour cache insertion, trivial literal shortcuts)
// follows libwebp's src/dec/vp8l_dec.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt).

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TFM.Imaging.Internal;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>
/// A VP8L decoder. Pixels are decoded into a pooled buffer of ARGB words, the inverse transforms
/// run over it in place, and the result is split into the output planes in one pass.
/// </summary>
internal ref struct Vp8LDecoder
{
    /// <summary>The bytes of the header: signature, 14-bit width and height, alpha hint, version.</summary>
    public const int HeaderSize = 5;

    private const byte Signature = 0x2F;
    private const int LiteralCodes = 256;
    private const int LengthCodes = 24;
    private const int DistanceCodes = 40;
    private const int MaxCacheBits = 11;
    private const int MaxAlphabet = LiteralCodes + LengthCodes + (1 << MaxCacheBits);
    private const int CodeLengthCodes = 19;
    private const int CodeLengthRootBits = 7;
    private const int DefaultCodeLength = 8;
    private const int TableEntryBytes = 4;

    /// <summary>The order code length code lengths are stored in, rarest last so trailing ones can be left out.</summary>
    private static ReadOnlySpan<byte> CodeLengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>
    /// The 120 short distance codes of the spec's (xi, yi) table, one byte each: yi (rows up) in
    /// the high nibble, 8 - xi in the low nibble, where xi counts columns to the left.
    /// </summary>
    internal static ReadOnlySpan<byte> DistanceMap =>
    [
        0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a,
        0x26, 0x2a, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a,
        0x25, 0x2b, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b,
        0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45, 0x4b, 0x34, 0x3c, 0x03,
        0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d, 0x44, 0x4c,
        0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
        0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b,
        0x32, 0x3e, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f,
        0x64, 0x6c, 0x42, 0x4e, 0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b,
        0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e, 0x00, 0x74, 0x7c, 0x41,
        0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d, 0x51, 0x5f,
        0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70
    ];

    private Vp8LBitReader _br;
    private readonly long _budget;
    private long _allocated;
    private int[]? _codeLengths;
    private ushort[]? _sorted;
    private HuffmanCode[]? _tables;
    private int _tablesUsed;
    private readonly Vp8LTransform[] _transforms;
    private int _transformCount;

    private Vp8LDecoder(ReadOnlySpan<byte> stream, long budget)
    {
        _br = new Vp8LBitReader(stream);
        _budget = budget;
        _transforms = new Vp8LTransform[4];
    }

    /// <summary>Reads the width and height from a VP8L header, checking its signature and version.</summary>
    public static (int Width, int Height, bool AlphaHint) ReadHeader(ReadOnlySpan<byte> vp8l)
    {
        if (vp8l.Length < HeaderSize)
            throw Corrupt("The lossless bitstream is shorter than its header.");
        if (vp8l[0] != Signature)
            throw Corrupt("The lossless bitstream does not start with its signature.");

        uint bits = (uint)(vp8l[1] | vp8l[2] << 8 | vp8l[3] << 16 | vp8l[4] << 24);
        int width = (int)(bits & 0x3FFF) + 1;
        int height = (int)((bits >> 14) & 0x3FFF) + 1;
        bool alphaHint = ((bits >> 28) & 1) != 0;
        if (bits >> 29 != 0)
            throw Corrupt($"The lossless bitstream has version {bits >> 29}; only 0 is defined.");
        return (width, height, alphaHint);
    }

    /// <summary>
    /// Decodes a whole VP8L bitstream, header included, into an RGB image with an alpha plane when
    /// any pixel is not opaque. With <paramref name="allowIndexed"/>, an image whose last inverse
    /// transform is colour indexing comes back as <see cref="ColourModel.Indexed"/> at its packed
    /// depth instead, which is exactly the same pixels in a third (or less) of the bytes.
    /// <paramref name="budget"/> is the bytes this decode may hold at once for its ARGB and working buffers.
    /// </summary>
    public static DecodedImage DecodeImage(ReadOnlySpan<byte> vp8l, bool allowIndexed, ExifData? exif, long budget)
    {
        var (width, height, _) = ReadHeader(vp8l);
        var decoder = new Vp8LDecoder(vp8l[HeaderSize..], budget);
        try
        {
            var argb = decoder.DecodeArgb(width, height, allowIndexed, out var indexing);
            try
            {
                return indexing.Data is null
                    ? ToRgb(argb, width, height, exif)
                    : ToIndexed(argb, width, height, indexing, exif);
            }
            finally
            {
                decoder.ReturnUInts(argb, width * height);
            }
        }
        finally
        {
            decoder.Dispose();
        }
    }

    /// <summary>
    /// Decodes the headerless VP8L stream of an ALPH chunk, writing each pixel's green channel,
    /// which is where that stream keeps alpha, to <paramref name="alpha"/>.
    /// </summary>
    public static void DecodeGreen(ReadOnlySpan<byte> stream, int width, int height, Span<byte> alpha, long budget)
    {
        var decoder = new Vp8LDecoder(stream, budget);
        try
        {
            var argb = decoder.DecodeArgb(width, height, keepIndices: false, out _);
            ExtractGreen(argb.AsSpan(0, width * height), alpha, Vector128.IsHardwareAccelerated);
            decoder.ReturnUInts(argb, width * height);
        }
        finally
        {
            decoder.Dispose();
        }
    }

    /// <summary>Writes each pixel's green channel as one byte; sixteen pixels a step when <paramref name="vectorised"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ExtractGreen(ReadOnlySpan<uint> argb, Span<byte> green, bool vectorised)
    {
        green = green[..argb.Length];
        int i = 0;
        if (vectorised)
        {
            ref uint source = ref MemoryMarshal.GetReference(argb);
            ref byte target = ref MemoryMarshal.GetReference(green);
            for (int last = argb.Length - 16; i <= last; i += 16)
            {
                // Narrowing keeps the low half of each lane: first green and blue, then, after
                // the shift, green alone.
                var first = Vector128.Narrow(Vector128.LoadUnsafe(ref source, (nuint)i), Vector128.LoadUnsafe(ref source, (nuint)i + 4));
                var second = Vector128.Narrow(Vector128.LoadUnsafe(ref source, (nuint)i + 8), Vector128.LoadUnsafe(ref source, (nuint)i + 12));
                Vector128.Narrow(first >> 8, second >> 8).StoreUnsafe(ref target, (nuint)i);
            }
        }

        for (; i < argb.Length; i++)
            green[i] = (byte)(argb[i] >> 8);
    }

    /// <summary>Returns every pooled working buffer.</summary>
    private void Dispose()
    {
        for (int i = 0; i < _transformCount; i++)
        {
            ref var transform = ref _transforms[i];
            if (transform.Data is not null)
                ReturnUInts(transform.Data, transform.DataLength);
            transform.Data = null;
        }

        _transformCount = 0;
        if (_codeLengths is not null)
            ArrayPool<int>.Shared.Return(_codeLengths);
        if (_sorted is not null)
            ArrayPool<ushort>.Shared.Return(_sorted);
        if (_tables is not null)
            ArrayPool<HuffmanCode>.Shared.Return(_tables);
        _codeLengths = null;
        _sorted = null;
        _tables = null;
    }

    /// <summary>
    /// Decodes the main image and undoes its transforms. With <paramref name="keepIndices"/> and a
    /// colour indexing transform applied last, that transform is left undone and returned in
    /// <paramref name="indexing"/>, so the buffer holds packed palette indices in green.
    /// </summary>
    private uint[] DecodeArgb(int width, int height, bool keepIndices, out Vp8LTransform indexing)
    {
        _codeLengths = ArrayPool<int>.Shared.Rent(MaxAlphabet);
        _sorted = ArrayPool<ushort>.Shared.Rent(MaxAlphabet);

        var pixels = DecodeImageStream(width, height, isLevel0: true);
        try
        {
            int stop = 0;
            indexing = default;
            if (keepIndices && _transformCount > 0 && _transforms[0].Type == Vp8LTransformType.ColourIndexing)
            {
                indexing = _transforms[0];
                stop = 1;
            }

            for (int i = _transformCount - 1; i >= stop; i--)
            {
                ref readonly var t = ref _transforms[i];
                var span = pixels.AsSpan(0, width * height);
                switch (t.Type)
                {
                    case Vp8LTransformType.SubtractGreen:
                        Vp8LTransforms.AddGreen(span[..(t.Width * height)], Vector128.IsHardwareAccelerated);
                        break;
                    case Vp8LTransformType.Predictor:
                        Vp8LTransforms.Predictor(span, t.Width, height, t.Bits, t.Data.AsSpan(0, t.DataLength), Vector128.IsHardwareAccelerated);
                        break;
                    case Vp8LTransformType.CrossColour:
                        Vp8LTransforms.CrossColour(span, t.Width, height, t.Bits, t.Data.AsSpan(0, t.DataLength), Vector128.IsHardwareAccelerated);
                        break;
                    case Vp8LTransformType.ColourIndexing:
                        Vp8LTransforms.ColourIndexing(span, t.Width, height, t.Bits, t.Data.AsSpan(0, t.DataLength));
                        break;
                }
            }

            return pixels;
        }
        catch
        {
            ReturnUInts(pixels, width * height);
            throw;
        }
    }

    /// <summary>
    /// Decodes one entropy-coded image. The main (level 0) image may carry transforms and meta
    /// Huffman codes; it comes back at its coded width (narrower if pixels are bundled) in a buffer
    /// big enough for <paramref name="xsize"/> by <paramref name="ysize"/>, so the colour indexing
    /// transform can expand it in place. Sub-images carry neither.
    /// </summary>
    private uint[] DecodeImageStream(int xsize, int ysize, bool isLevel0)
    {
        int width = xsize;
        if (isLevel0)
        {
            while (_br.ReadBits(1) != 0)
                ReadTransform(ref width, ysize);
        }

        int cacheBits = 0;
        if (_br.ReadBits(1) != 0)
        {
            cacheBits = (int)_br.ReadBits(4);
            if (cacheBits is < 1 or > MaxCacheBits)
                throw Corrupt($"The colour cache size of {cacheBits} bits is outside 1 to {MaxCacheBits}.");
        }

        int tableMark = _tablesUsed;
        uint[]? meta = null;
        int metaLength = 0;
        HuffmanGroup[]? groups = null;
        uint[]? pixels = null;
        int pixelCount = (isLevel0 ? xsize : width) * ysize;
        try
        {
            int metaBits = 0, metaWidth = 0;
            if (isLevel0 && _br.ReadBits(1) != 0)
            {
                metaBits = (int)_br.ReadBits(3) + 2;
                metaWidth = Vp8LTransforms.SubSampleSize(width, metaBits);
                metaLength = metaWidth * Vp8LTransforms.SubSampleSize(ysize, metaBits);
                meta = DecodeImageStream(metaWidth, Vp8LTransforms.SubSampleSize(ysize, metaBits), isLevel0: false);
            }

            groups = ReadHuffmanGroups(meta.AsSpan(0, metaLength), cacheBits, out int groupCount);

            pixels = RentUInts(pixelCount);
            DecodePixels(pixels.AsSpan(0, width * ysize), width, ysize, groups.AsSpan(0, groupCount),
                meta.AsSpan(0, metaLength), metaBits, metaWidth, cacheBits);

            var result = pixels;
            pixels = null;
            return result;
        }
        finally
        {
            if (pixels is not null)
                ReturnUInts(pixels, pixelCount);
            if (meta is not null)
                ReturnUInts(meta, metaLength);
            if (groups is not null)
                ArrayPool<HuffmanGroup>.Shared.Return(groups);

            // This image's Huffman tables are done with once its pixels are decoded.
            _tablesUsed = tableMark;
        }
    }

    private void ReadTransform(ref int width, int height)
    {
        var type = (Vp8LTransformType)_br.ReadBits(2);
        for (int i = 0; i < _transformCount; i++)
        {
            if (_transforms[i].Type == type)
                throw Corrupt($"The {type} transform appears twice.");
        }

        ref var t = ref _transforms[_transformCount++];
        t = new Vp8LTransform { Type = type, Width = width };
        switch (type)
        {
            case Vp8LTransformType.Predictor:
            case Vp8LTransformType.CrossColour:
            {
                t.Bits = (int)_br.ReadBits(3) + 2;
                int w = Vp8LTransforms.SubSampleSize(width, t.Bits);
                int h = Vp8LTransforms.SubSampleSize(height, t.Bits);
                t.Data = DecodeImageStream(w, h, isLevel0: false);
                t.DataLength = w * h;
                break;
            }

            case Vp8LTransformType.ColourIndexing:
            {
                int colours = (int)_br.ReadBits(8) + 1;
                int bits = colours > 16 ? 0 : colours > 4 ? 1 : colours > 2 ? 2 : 3;
                t.Bits = bits;
                t.Colours = colours;
                width = Vp8LTransforms.SubSampleSize(width, bits);

                // The palette is coded as deltas from the previous entry. Entries past the
                // declared colours are transparent black, as the spec defines for out of range
                // indices, so a lookup never needs a bounds test.
                int size = 1 << (8 >> bits);
                t.Data = RentUInts(size);
                t.DataLength = size;
                var deltas = DecodeImageStream(colours, 1, isLevel0: false);
                var palette = t.Data.AsSpan(0, size);
                uint previous = 0;
                for (int i = 0; i < colours; i++)
                {
                    uint d = deltas[i];
                    uint alphaGreen = (previous & 0xFF00FF00) + (d & 0xFF00FF00);
                    uint redBlue = (previous & 0x00FF00FF) + (d & 0x00FF00FF);
                    previous = (alphaGreen & 0xFF00FF00) | (redBlue & 0x00FF00FF);
                    palette[i] = previous;
                }

                palette[colours..].Clear();
                ReturnUInts(deltas, colours);
                break;
            }
        }
    }

    /// <summary>
    /// Reads the Huffman code groups. With an entropy image, its pixels are rewritten to compact
    /// group numbers in the order they first appear, so only groups in use are stored: a stream
    /// can name up to 65,536 groups, but the unused ones are only checked for validity.
    /// </summary>
    private HuffmanGroup[] ReadHuffmanGroups(Span<uint> meta, int cacheBits, out int groupCount)
    {
        int declared = 1;
        int[]? mapping = null;
        groupCount = 1;
        try
        {
            if (!meta.IsEmpty)
            {
                for (int i = 0; i < meta.Length; i++)
                {
                    int group = (int)(meta[i] >> 8) & 0xFFFF;
                    meta[i] = (uint)group;
                    if (group >= declared)
                        declared = group + 1;
                }

                mapping = ArrayPool<int>.Shared.Rent(declared);
                mapping.AsSpan(0, declared).Fill(-1);
                groupCount = 0;
                for (int i = 0; i < meta.Length; i++)
                {
                    ref int mapped = ref mapping[meta[i]];
                    if (mapped < 0)
                        mapped = groupCount++;
                    meta[i] = (uint)mapped;
                }
            }

            var groups = ArrayPool<HuffmanGroup>.Shared.Rent(groupCount);
            try
            {
                int greenAlphabet = LiteralCodes + LengthCodes + (cacheBits > 0 ? 1 << cacheBits : 0);
                for (int i = 0; i < declared; i++)
                {
                    int target = mapping is null ? i : mapping[i];
                    bool store = target >= 0;
                    var group = new HuffmanGroup
                    {
                        Green = ReadHuffmanCode(greenAlphabet, store),
                        Red = ReadHuffmanCode(LiteralCodes, store),
                        Blue = ReadHuffmanCode(LiteralCodes, store),
                        Alpha = ReadHuffmanCode(LiteralCodes, store),
                        Distance = ReadHuffmanCode(DistanceCodes, store)
                    };

                    if (_br.IsOverrun)
                        throw Truncated();
                    if (!store)
                        continue;

                    var tables = _tables.AsSpan();
                    group.IsTrivialLiteral = tables[group.Red].Bits == 0 && tables[group.Blue].Bits == 0 && tables[group.Alpha].Bits == 0;
                    if (group.IsTrivialLiteral)
                    {
                        group.LiteralArb = (uint)tables[group.Alpha].Value << 24 | (uint)tables[group.Red].Value << 16 | tables[group.Blue].Value;
                        if (tables[group.Green].Bits == 0 && tables[group.Green].Value < LiteralCodes)
                        {
                            group.IsTrivialCode = true;
                            group.LiteralArb |= (uint)tables[group.Green].Value << 8;
                        }
                    }

                    groups[target] = group;
                }

                return groups;
            }
            catch
            {
                ArrayPool<HuffmanGroup>.Shared.Return(groups);
                throw;
            }
        }
        finally
        {
            if (mapping is not null)
                ArrayPool<int>.Shared.Return(mapping);
        }
    }

    /// <summary>
    /// Reads one Huffman code and, when <paramref name="store"/> is set, builds its table and
    /// returns the table's offset; otherwise only checks that the code is valid.
    /// </summary>
    private int ReadHuffmanCode(int alphabetSize, bool store)
    {
        var lengths = _codeLengths.AsSpan(0, alphabetSize);
        lengths.Clear();

        if (_br.ReadBits(1) != 0)
        {
            // Simple code: one or two symbols of length 1. A symbol beyond the alphabet (only
            // possible for distances) is dropped, as libwebp does.
            int symbols = (int)_br.ReadBits(1) + 1;
            int first = (int)_br.ReadBits(_br.ReadBits(1) == 0 ? 1 : 8);
            if (first < alphabetSize)
                lengths[first] = 1;
            if (symbols == 2)
            {
                int second = (int)_br.ReadBits(8);
                if (second < alphabetSize)
                    lengths[second] = 1;
            }
        }
        else
        {
            Span<int> codeLengthLengths = stackalloc int[CodeLengthCodes];
            codeLengthLengths.Clear();
            int count = (int)_br.ReadBits(4) + 4;
            for (int i = 0; i < count; i++)
                codeLengthLengths[CodeLengthOrder[i]] = (int)_br.ReadBits(3);
            ReadCodeLengths(codeLengthLengths, lengths);
        }

        if (_br.IsOverrun)
            throw Truncated();

        int size = Vp8LHuffman.Build([], Vp8LHuffman.RootBits, lengths, _sorted);
        if (size == 0)
            throw Corrupt("A Huffman code is incomplete or over-subscribed.");
        if (!store)
            return -1;

        int offset = ReserveTables(size);
        Vp8LHuffman.Build(_tables.AsSpan(offset, size), Vp8LHuffman.RootBits, lengths, _sorted);
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReadCodeLengths(scoped ReadOnlySpan<int> codeLengthLengths, Span<int> lengths)
    {
        Span<HuffmanCode> table = stackalloc HuffmanCode[1 << CodeLengthRootBits];
        Span<ushort> sorted = stackalloc ushort[CodeLengthCodes];
        if (Vp8LHuffman.Build(table, CodeLengthRootBits, codeLengthLengths, sorted) == 0)
            throw Corrupt("A Huffman code length code is incomplete or over-subscribed.");

        int maxSymbol = lengths.Length;
        if (_br.ReadBits(1) != 0)
        {
            int lengthBits = 2 + 2 * (int)_br.ReadBits(3);
            maxSymbol = 2 + (int)_br.ReadBits(lengthBits);
            if (maxSymbol > lengths.Length)
                throw Corrupt("A Huffman code declares more code lengths than its alphabet has symbols.");
        }

        int symbol = 0;
        int previous = DefaultCodeLength;
        while (symbol < lengths.Length && maxSymbol-- > 0)
        {
            _br.Ensure(16);
            var entry = table[(int)(_br.Peek() & ((1 << CodeLengthRootBits) - 1))];
            _br.Skip(entry.Bits);
            int code = entry.Value;
            if (code < 16)
            {
                lengths[symbol++] = code;
                if (code != 0)
                    previous = code;
                continue;
            }

            // 16 repeats the previous non-zero length 3 to 6 times; 17 and 18 write runs of zeros.
            int repeat = code switch
            {
                16 => 3 + (int)_br.ReadBits(2),
                17 => 3 + (int)_br.ReadBits(3),
                _ => 11 + (int)_br.ReadBits(7)
            };
            if (symbol + repeat > lengths.Length)
                throw Corrupt("A Huffman code length run passes the end of its alphabet.");
            lengths.Slice(symbol, repeat).Fill(code == 16 ? previous : 0);
            symbol += repeat;
        }
    }

    /// <summary>The LZ77 decode loop: literals, backward references and colour cache hits.</summary>
    private void DecodePixels(Span<uint> data, int width, int height, ReadOnlySpan<HuffmanGroup> groups,
        ReadOnlySpan<uint> meta, int metaBits, int metaWidth, int cacheBits)
    {
        ReadOnlySpan<HuffmanCode> tables = _tables.AsSpan(0, _tablesUsed);
        int total = width * height;

        // Without an entropy image every pixel uses group 0; -1 makes the refetch test below
        // fire only at the start of a row, which is cheap and keeps one code path.
        int mask = meta.IsEmpty ? -1 : (1 << metaBits) - 1;

        uint[]? cacheArray = null;
        int cacheSize = 0;
        int cacheShift = 32 - cacheBits;
        try
        {
            if (cacheBits > 0)
            {
                cacheSize = 1 << cacheBits;
                cacheArray = RentUInts(cacheSize);
                cacheArray.AsSpan(0, cacheSize).Clear();
            }

            var cache = cacheArray.AsSpan(0, cacheSize);

            // The loop works on a copy of the bit reader. Every call on it is inlined, so its
            // bit buffer and count live in registers rather than being loaded from and stored
            // to this decoder around each symbol, which is the chain every symbol waits on.
            var br = _br;
            int pos = 0, col = 0, row = 0, lastCached = 0;
            ref readonly var group = ref groups[0];

            while (pos < total)
            {
                if ((col & mask) == 0)
                    group = ref groups[GroupIndex(meta, metaBits, metaWidth, col, row)];

                uint pixel;
                if (group.IsTrivialCode)
                {
                    pixel = group.LiteralArb;
                }
                else
                {
                    int code = ReadSymbol(ref br, tables, group.Green);
                    if (code < LiteralCodes)
                    {
                        if (group.IsTrivialLiteral)
                        {
                            pixel = group.LiteralArb | (uint)code << 8;
                        }
                        else
                        {
                            uint red = (uint)ReadSymbol(ref br, tables, group.Red);
                            uint blue = (uint)ReadSymbol(ref br, tables, group.Blue);
                            uint alpha = (uint)ReadSymbol(ref br, tables, group.Alpha);
                            pixel = alpha << 24 | red << 16 | (uint)code << 8 | blue;
                        }
                    }
                    else if (code < LiteralCodes + LengthCodes)
                    {
                        int length = ReadPrefixValue(ref br, code - LiteralCodes);
                        int distance = DistanceFor(width, ReadPrefixValue(ref br, ReadSymbol(ref br, tables, group.Distance)));
                        if (distance > pos || length > total - pos)
                            throw Corrupt("A backward reference reaches outside the image.");

                        CopyBlock(data, pos, distance, length);
                        pos += length;
                        col += length;
                        while (col >= width)
                        {
                            col -= width;
                            row++;
                        }

                        if (br.IsOverrun)
                            throw Truncated();
                        if (pos < total && (col & mask) != 0)
                            group = ref groups[GroupIndex(meta, metaBits, metaWidth, col, row)];
                        if (cacheSize > 0)
                        {
                            for (; lastCached < pos; lastCached++)
                                cache[(int)((data[lastCached] * 0x1E35A7BDu) >> cacheShift)] = data[lastCached];
                        }

                        continue;
                    }
                    else
                    {
                        int key = code - (LiteralCodes + LengthCodes);
                        if (key >= cacheSize)
                            throw Corrupt("A colour cache code is beyond the cache.");
                        for (; lastCached < pos; lastCached++)
                            cache[(int)((data[lastCached] * 0x1E35A7BDu) >> cacheShift)] = data[lastCached];
                        pixel = cache[key];
                    }
                }

                data[pos++] = pixel;
                if (++col >= width)
                {
                    col = 0;
                    row++;
                    if (br.IsOverrun)
                        throw Truncated();
                    if (cacheSize > 0)
                    {
                        for (; lastCached < pos; lastCached++)
                            cache[(int)((data[lastCached] * 0x1E35A7BDu) >> cacheShift)] = data[lastCached];
                    }
                }
            }

            if (br.IsOverrun)
                throw Truncated();
            _br = br;
        }
        finally
        {
            if (cacheArray is not null)
                ReturnUInts(cacheArray, cacheSize);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GroupIndex(ReadOnlySpan<uint> meta, int metaBits, int metaWidth, int col, int row) =>
        meta.IsEmpty ? 0 : (int)meta[(row >> metaBits) * metaWidth + (col >> metaBits)];

    /// <summary>Decodes one symbol: one root table lookup, and a second level lookup for long codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadSymbol(ref Vp8LBitReader br, ReadOnlySpan<HuffmanCode> tables, int tree)
    {
        br.Ensure(Vp8LHuffman.MaxCodeLength);
        int index = tree + (int)(br.Peek() & 0xFF);
        var code = tables[index];
        int extra = code.Bits - Vp8LHuffman.RootBits;
        if (extra > 0)
        {
            br.Skip(Vp8LHuffman.RootBits);
            index += code.Value + (int)(br.Peek() & ((1u << extra) - 1));
            code = tables[index];
        }

        br.Skip(code.Bits);
        return code.Value;
    }

    /// <summary>Turns a length or distance prefix symbol and its extra bits into a value from 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadPrefixValue(ref Vp8LBitReader br, int symbol)
    {
        if (symbol < 4)
            return symbol + 1;
        int extraBits = (symbol - 2) >> 1;
        int offset = (2 + (symbol & 1)) << extraBits;
        return offset + (int)br.ReadBits(extraBits) + 1;
    }

    /// <summary>Maps a distance code to a distance in pixels: the first 120 are 2D neighbourhood offsets.</summary>
    private static int DistanceFor(int width, int code)
    {
        if (code > 120)
            return code - 120;
        int packed = DistanceMap[code - 1];
        int distance = (packed >> 4) * width + 8 - (packed & 0xF);
        return distance >= 1 ? distance : 1;
    }

    private static void CopyBlock(Span<uint> data, int pos, int distance, int length)
    {
        if (distance >= length)
        {
            data.Slice(pos - distance, length).CopyTo(data.Slice(pos, length));
        }
        else if (distance == 1)
        {
            data.Slice(pos, length).Fill(data[pos - 1]);
        }
        else
        {
            // Overlapping: the copy repeats a pattern, so it must run forwards one pixel at a time.
            for (int i = 0; i < length; i++)
                data[pos + i] = data[pos + i - distance];
        }
    }

    private int ReserveTables(int size)
    {
        int needed = _tablesUsed + size;
        if (_tables is null || needed > _tables.Length)
        {
            int capacity = Math.Max(needed, _tables is null ? 4096 : _tables.Length * 2);
            Charge((long)(capacity - (_tables?.Length ?? 0)) * TableEntryBytes);
            var grown = ArrayPool<HuffmanCode>.Shared.Rent(capacity);
            if (_tables is not null)
            {
                _tables.AsSpan(0, _tablesUsed).CopyTo(grown);
                ArrayPool<HuffmanCode>.Shared.Return(_tables);
            }

            _tables = grown;
        }

        int offset = _tablesUsed;
        _tablesUsed = needed;
        return offset;
    }

    private uint[] RentUInts(int length)
    {
        Charge(length * 4L);
        return ArrayPool<uint>.Shared.Rent(length);
    }

    private void ReturnUInts(uint[] array, int length)
    {
        _allocated -= length * 4L;
        ArrayPool<uint>.Shared.Return(array);
    }

    private void Charge(long bytes)
    {
        _allocated += bytes;
        if (_allocated > _budget)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, $"Decoding the lossless image would need more than the {_budget:N0} bytes allowed for working buffers.");
    }

    private static DecodedImage ToRgb(uint[] argb, int width, int height, ExifData? exif)
    {
        int count = width * height;
        var rgb = PooledBuffer.Rent(count * 3);
        var alpha = PooledBuffer.Rent(count);
        try
        {
            if (SplitArgb(argb.AsSpan(0, count), rgb.Span, alpha.Span, Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian))
            {
                alpha.Dispose();
                alpha = null;
            }

            return new DecodedImage(ImageFormat.WebP, width, height, ColourModel.Rgb, 8, rgb, alpha, resolution: WebPDecoder.ResolutionOf(exif), exif: exif);
        }
        catch
        {
            rgb.Dispose();
            alpha?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes ARGB words out as RGB bytes and an alpha plane, and returns whether every pixel is
    /// opaque. <paramref name="vectorised"/> shuffles four pixels a step; it reads each word as
    /// its four bytes in memory, so it is only for little endian hardware.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool SplitArgb(ReadOnlySpan<uint> argb, Span<byte> rgb, Span<byte> alpha, bool vectorised)
    {
        rgb = rgb[..(3 * argb.Length)];
        alpha = alpha[..argb.Length];
        uint allAlpha = 0xFF000000;
        int i = 0;
        if (vectorised)
        {
            // The colour store is a whole vector, 12 bytes of colour and 4 of scratch that the
            // next step overwrites, so the steps stop while 16 bytes still fit.
            ref uint source = ref MemoryMarshal.GetReference(argb);
            ref byte colour = ref MemoryMarshal.GetReference(rgb);
            var all = Vector128.Create(allAlpha);
            for (int last = argb.Length - 6; i <= last; i += 4)
            {
                var pixels = Vector128.LoadUnsafe(ref source, (nuint)i);
                all &= pixels;
                var bytes = pixels.AsByte();
                Vector128.Shuffle(bytes, Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80))
                    .StoreUnsafe(ref colour, (nuint)(3 * i));
                MemoryMarshal.Write(alpha[i..], Vector128.Shuffle(bytes,
                    Vector128.Create((byte)3, 7, 11, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)).AsUInt32().ToScalar());
            }

            allAlpha = all.GetElement(0) & all.GetElement(1) & all.GetElement(2) & all.GetElement(3);
        }

        for (; i < argb.Length; i++)
        {
            uint p = argb[i];
            int o = 3 * i;
            rgb[o] = (byte)(p >> 16);
            rgb[o + 1] = (byte)(p >> 8);
            rgb[o + 2] = (byte)p;
            alpha[i] = (byte)(p >> 24);
            allAlpha &= p;
        }

        return allAlpha >> 24 == 0xFF;
    }

    /// <summary>
    /// Builds an indexed image from packed palette indices. A bundled VP8L pixel holds 2, 4 or 8
    /// indices with the first in its lowest bits; a PDF row byte holds the same number with the
    /// first in its highest bits, so each byte maps to one output byte through a field reversal.
    /// </summary>
    private static DecodedImage ToIndexed(uint[] packed, int width, int height, in Vp8LTransform indexing, ExifData? exif)
    {
        int depth = 8 >> indexing.Bits;
        int perByte = 8 / depth;
        int stride = (width * depth + 7) / 8;
        int indexMask = (1 << depth) - 1;
        var palette = indexing.Data.AsSpan(0, indexing.DataLength);

        Span<byte> reverse = stackalloc byte[256];
        for (int b = 0; b < 256; b++)
        {
            int r = 0;
            for (int f = 0; f < perByte; f++)
                r |= ((b >> (f * depth)) & indexMask) << (8 - depth * (f + 1));
            reverse[b] = (byte)r;
        }

        Span<bool> seenByte = stackalloc bool[256];
        Span<bool> used = stackalloc bool[256];
        seenByte.Clear();
        used.Clear();

        var pixels = PooledBuffer.Rent(stride * height);
        PooledBuffer? alpha = null;
        try
        {
            var output = pixels.Span;
            int lastFields = width - (stride - 1) * perByte;
            for (int y = 0; y < height; y++)
            {
                var source = packed.AsSpan(y * stride, stride);
                var row = output.Slice(y * stride, stride);
                for (int k = 0; k < stride - 1; k++)
                {
                    int b = (int)(source[k] >> 8) & 0xFF;
                    seenByte[b] = true;
                    row[k] = reverse[b];
                }

                // The last byte of a row may be partly padding: mark only its real fields as used
                // and zero the padding bits so output does not depend on what the encoder left there.
                int last = (int)(source[stride - 1] >> 8) & 0xFF;
                for (int f = 0; f < lastFields; f++)
                    used[(last >> (f * depth)) & indexMask] = true;
                row[stride - 1] = (byte)(reverse[last] & (0xFF << (8 - lastFields * depth)));
            }

            for (int b = 0; b < 256; b++)
            {
                if (!seenByte[b])
                    continue;
                for (int f = 0; f < perByte; f++)
                    used[(b >> (f * depth)) & indexMask] = true;
            }

            int maxUsed = 0;
            for (int i = 0; i < 256; i++)
            {
                if (used[i])
                    maxUsed = i;
            }

            int entries = Math.Max(indexing.Colours, maxUsed + 1);
            var paletteRgb = new byte[entries * 3];
            for (int i = 0; i < entries; i++)
            {
                uint p = palette[i];
                paletteRgb[i * 3] = (byte)(p >> 16);
                paletteRgb[i * 3 + 1] = (byte)(p >> 8);
                paletteRgb[i * 3 + 2] = (byte)p;
            }

            var key = TransparencyOf(palette, used, out bool needsAlpha);
            if (needsAlpha)
                alpha = IndexedAlpha(output, width, height, stride, depth, palette);

            return new DecodedImage(ImageFormat.WebP, width, height, ColourModel.Indexed, depth, pixels, alpha, paletteRgb, key,
                resolution: WebPDecoder.ResolutionOf(exif), exif: exif);
        }
        catch
        {
            pixels.Dispose();
            alpha?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Works out how the used palette entries express transparency: not at all, as a colour key
    /// over a range of indices that are all fully transparent with no opaque index between them,
    /// or (anything else) as an alpha plane.
    /// </summary>
    private static ColourKey? TransparencyOf(ReadOnlySpan<uint> palette, ReadOnlySpan<bool> used, out bool needsAlpha)
    {
        needsAlpha = false;
        int low = -1, high = -1;
        for (int i = 0; i < used.Length; i++)
        {
            if (!used[i])
                continue;
            uint a = palette[i] >> 24;
            if (a == 0xFF)
                continue;
            if (a != 0)
            {
                needsAlpha = true;
                return null;
            }

            if (low < 0)
                low = i;
            high = i;
        }

        if (low < 0)
            return null;

        for (int i = low; i <= high; i++)
        {
            if (used[i] && palette[i] >> 24 != 0)
            {
                needsAlpha = true;
                return null;
            }
        }

        return new ColourKey(low, high);
    }

    private static PooledBuffer IndexedAlpha(ReadOnlySpan<byte> pixels, int width, int height, int stride, int depth, ReadOnlySpan<uint> palette)
    {
        var alpha = PooledBuffer.Rent(width * height);
        var span = alpha.Span;
        int indexMask = (1 << depth) - 1;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * stride, stride);
            for (int x = 0; x < width; x++)
            {
                int bit = x * depth;
                int index = (row[bit >> 3] >> (8 - depth - (bit & 7))) & indexMask;
                span[y * width + x] = (byte)(palette[index] >> 24);
            }
        }

        return alpha;
    }

    private static ImagingException Truncated() => Corrupt("The lossless bitstream ends before its image is complete.");

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.WebP, message);
}
