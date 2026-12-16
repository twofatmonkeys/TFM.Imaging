// Encodes ARGB pixels as a WebP lossless (VP8L) bitstream, RFC 9649 section 3. A port of
// libwebp's src/enc/vp8l_enc.c and the palette helpers of src/utils/palette.c (BSD-3-Clause, see
// THIRD-PARTY-NOTICES.txt) at what libwebp calls methods 0 to 4. From method 1: one transform set
// chosen by entropy analysis (palette, or subtract green, predictor and cross-colour as it finds
// best), standard and run length LZ77 with cost-model path finding (plus the box search for
// palettes of up to 16 colours), a colour cache, and an entropy image of clustered Huffman codes;
// the method sets the tile sizes. Method 0 is libwebp's low effort path: no analysis (a palette
// when there is one, else subtract green and the select predictor everywhere), no cross-colour,
// standard LZ77 alone without a colour cache or path finding, and histograms merged by entropy
// bin only. Methods 5 and 6 (several candidates, palette with predictor) are not ported. Pixels
// are always kept exactly, including the colour of fully transparent pixels (libwebp's "exact"
// setting).

using System.Buffers;

namespace TFM.Imaging.WebP.Lossless;

internal static class Vp8LEncoder
{
    /// <summary>The highest of libwebp's methods ported; the lowest is 0.</summary>
    public const int MaxMethod = 4;

    private const int MaxPaletteSize = 256;
    private const int MaxHuffImageSize = 2600;
    private const int MinHuffmanBits = 2;
    private const int MaxHuffmanBits = 9;
    private const int MinTransformBits = 2;
    private const int MaxPredictorImageSize = 1 << 14;

    private const uint PredictorTransform = 0;
    private const uint CrossColourTransform = 1;
    private const uint SubtractGreenTransform = 2;
    private const uint ColourIndexingTransform = 3;

    private enum EntropyMode
    {
        Direct = 0,
        Spatial = 1,
        SubGreen = 2,
        SpatialSubGreen = 3,
        Palette = 4
    }

    /// <summary>
    /// Writes a whole VP8L bitstream after its signature byte: the 14-bit width and height less
    /// one, the alpha hint, the version, then the image. <paramref name="argb"/> holds
    /// <paramref name="width"/> by <paramref name="height"/> pixels, alpha in the top byte.
    /// <paramref name="method"/> is libwebp's, 0 to <see cref="MaxMethod"/>.
    /// </summary>
    public static void EncodeImage(ReadOnlySpan<uint> argb, int width, int height, int quality, int method, Vp8LBitWriter bw)
    {
        CheckMethod(method);
        bool hasAlpha = false;
        foreach (uint p in argb[..(width * height)])
        {
            if (p < 0xFF000000)
            {
                hasAlpha = true;
                break;
            }
        }

        bw.PutBits((uint)(width - 1), 14);
        bw.PutBits((uint)(height - 1), 14);
        bw.PutBits(hasAlpha ? 1u : 0u, 1);
        bw.PutBits(0, 3);
        EncodeStream(argb, width, height, quality, method, bw);
    }

    private static void CheckMethod(int method)
    {
        if (method is < 0 or > MaxMethod)
            throw new ArgumentOutOfRangeException(nameof(method), method, $"The lossless encoder ports libwebp's methods 0 to {MaxMethod}.");
    }

    /// <summary>
    /// Encodes a plane of alpha values as the headerless VP8L stream of an ALPH chunk: each value
    /// in the green channel of an otherwise zero pixel, as libwebp's EncodeAlphaInternal does,
    /// at the lossy encoder's <paramref name="method"/> and the quality libwebp pairs with it, 8
    /// times the method. Writes the stream to <paramref name="output"/> (without the chunk's
    /// header byte) and returns its length; the caller may prefer the raw plane if that is smaller.
    /// </summary>
    public static int EncodeAlphaStream(ReadOnlySpan<byte> alpha, int width, int height, int method, Stream output)
    {
        CheckMethod(method);
        int count = width * height;
        uint[] argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
                argb[i] = (uint)alpha[i] << 8;
            using var bw = new Vp8LBitWriter(count / 8);
            EncodeStream(argb.AsSpan(0, count), width, height, 8 * method, method, bw);
            var stream = bw.Finish();
            output.Write(stream);
            return stream.Length;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Stream

    /// <summary>The image stream proper, libwebp's VP8LEncodeStream: transforms, then the entropy-coded pixels.</summary>
    private static void EncodeStream(ReadOnlySpan<uint> picture, int width, int height, int quality, int method, Vp8LBitWriter bw)
    {
        bool lowEffort = method == 0;
        int count = width * height;
        Span<uint> paletteSorted = stackalloc uint[MaxPaletteSize];
        int paletteSize = ColourPalette(picture[..count], paletteSorted);
        bool usePalette = paletteSize <= MaxPaletteSize;
        if (!usePalette)
            paletteSize = 0;

        // Tiles shrink as the method rises (GetHistoBits, GetTransformBits).
        int histoBits = ClampBits(width, height, (usePalette ? 9 : 7) - method, MinHuffmanBits, MaxHuffmanBits, MaxHuffImageSize);
        int transformBits = Math.Min(histoBits, method < 4 ? 6 : method > 4 ? 4 : 5);

        // Low effort skips the analysis, which is somewhat slow, and never tries cross-colour.
        bool redAndBlueAlwaysZero = false;
        var mode = lowEffort
            ? usePalette ? EntropyMode.Palette : EntropyMode.SpatialSubGreen
            : AnalyzeEntropy(picture, width, height, usePalette, paletteSize, transformBits, out redAndBlueAlwaysZero);

        // Few colours: also try LZ77 restricted to near offsets.
        bool tryBox = !lowEffort && paletteSize is > 0 and <= 16;

        bool useSubtractGreen = mode is EntropyMode.SubGreen or EntropyMode.SpatialSubGreen;
        bool usePredict = mode is EntropyMode.Spatial or EntropyMode.SpatialSubGreen;
        bool useCrossColour = !lowEffort && mode != EntropyMode.Palette && !redAndBlueAlwaysZero && usePredict;

        using var work = new Workspace(count);
        int currentWidth = width;
        int cacheBits = 0;
        var argb = work.Argb;

        if (mode == EntropyMode.Palette)
        {
            Span<uint> palette = stackalloc uint[MaxPaletteSize];
            if (lowEffort)
                SortDefault(paletteSorted[..paletteSize], palette[..paletteSize]);
            else
                SortMinimizeDeltas(paletteSorted[..paletteSize], palette[..paletteSize]);
            EncodePalette(bw, palette[..paletteSize], lowEffort, work);
            currentWidth = MapImageFromPalette(picture, width, height, palette[..paletteSize], argb);

            // A colour cache bigger than the palette cannot help.
            cacheBits = Vp8LEntropy.Log2Floor((uint)paletteSize) + 1;
        }
        else
        {
            picture[..count].CopyTo(argb);
        }

        var image = argb[..(currentWidth * height)];
        if (useSubtractGreen)
        {
            bw.PutBits(1, 1);
            bw.PutBits(SubtractGreenTransform, 2);
            SubtractGreen(image);
        }

        if (usePredict)
        {
            int bits = ClampBits(currentWidth, height, transformBits, MinTransformBits, Vp8LPredictorEncoder.MaxTransformBits, MaxPredictorImageSize);
            int best = Vp8LPredictorEncoder.ResidualImage(currentWidth, height, bits, lowEffort, image, work.TransformData);
            bw.PutBits(1, 1);
            bw.PutBits(PredictorTransform, 2);
            bw.PutBits((uint)(best - MinTransformBits), 3);
            EncodeImageNoHuffman(bw, work.TransformData, Vp8LEntropy.SubSampleSize(currentWidth, best), Vp8LEntropy.SubSampleSize(height, best), quality,
                lowEffort, work);
        }

        if (useCrossColour)
        {
            int best = Vp8LPredictorEncoder.ColourSpaceTransform(currentWidth, height, transformBits, quality, image, work.TransformData);
            bw.PutBits(1, 1);
            bw.PutBits(CrossColourTransform, 2);
            bw.PutBits((uint)(best - MinTransformBits), 3);
            EncodeImageNoHuffman(bw, work.TransformData, Vp8LEntropy.SubSampleSize(currentWidth, best), Vp8LEntropy.SubSampleSize(height, best), quality,
                lowEffort, work);
        }

        bw.PutBits(0, 1);
        EncodeImageInternal(bw, image, currentWidth, height, quality, lowEffort, tryBox, cacheBits, histoBits, work);
    }

    /// <summary>The working buffers of one encode, all pooled: the image, transform data, hash chain and references.</summary>
    private sealed class Workspace : IDisposable
    {
        private uint[]? _argb;
        private uint[]? _transformData;
        private uint[]? _chain;
        private readonly int _count;

        public Workspace(int count)
        {
            _count = count;
            _argb = ArrayPool<uint>.Shared.Rent(count);
            _transformData = ArrayPool<uint>.Shared.Rent(count);
            _chain = ArrayPool<uint>.Shared.Rent(count);
            int refsCapacity = Math.Max(256, count / 4);
            Refs = new Vp8LBackwardRefs(refsCapacity);
            Scratch = new Vp8LBackwardRefs(refsCapacity);
            SubImageRefs = new Vp8LBackwardRefs(256);
            SubImageScratch = new Vp8LBackwardRefs(256);
        }

        public Span<uint> Argb => _argb.AsSpan(0, _count);
        public Span<uint> TransformData => _transformData.AsSpan(0, _count);
        public Span<uint> Chain => _chain.AsSpan(0, _count);
        public Vp8LBackwardRefs Refs { get; }
        public Vp8LBackwardRefs Scratch { get; }
        public Vp8LBackwardRefs SubImageRefs { get; }
        public Vp8LBackwardRefs SubImageScratch { get; }

        public void Dispose()
        {
            if (_argb is not null)
                ArrayPool<uint>.Shared.Return(_argb);
            if (_transformData is not null)
                ArrayPool<uint>.Shared.Return(_transformData);
            if (_chain is not null)
                ArrayPool<uint>.Shared.Return(_chain);
            _argb = _transformData = _chain = null;
            Refs.Dispose();
            Scratch.Dispose();
            SubImageRefs.Dispose();
            SubImageScratch.Dispose();
        }
    }

    /// <summary>Raises the tile bits until the sub-image is small enough, or lowers them while it stays one tile.</summary>
    private static int ClampBits(int width, int height, int bits, int minBits, int maxBits, int imageSizeMax)
    {
        bits = bits < minBits ? minBits : bits > maxBits ? maxBits : bits;
        int size = Vp8LEntropy.SubSampleSize(width, bits) * Vp8LEntropy.SubSampleSize(height, bits);
        while (bits < maxBits && size > imageSizeMax)
        {
            bits++;
            size = Vp8LEntropy.SubSampleSize(width, bits) * Vp8LEntropy.SubSampleSize(height, bits);
        }

        while (bits > minBits && size == 1)
        {
            size = Vp8LEntropy.SubSampleSize(width, bits - 1) * Vp8LEntropy.SubSampleSize(height, bits - 1);
            if (size != 1)
                break;
            bits--;
        }

        return bits;
    }

    // ---------------------------------------------------------------------------------------
    // Analysis

    private const int HistoAlpha = 0, HistoAlphaPred = 1, HistoGreen = 2, HistoGreenPred = 3, HistoRed = 4, HistoRedPred = 5,
        HistoBlue = 6, HistoBluePred = 7, HistoRedSubGreen = 8, HistoRedPredSubGreen = 9, HistoBlueSubGreen = 10,
        HistoBluePredSubGreen = 11, HistoPalette = 12, HistoTotal = 13;

    /// <summary>
    /// Estimates the entropy of the image under each transform choice from histograms of the
    /// pixels, of their differences from the left neighbour, and of each with green subtracted.
    /// </summary>
    private static EntropyMode AnalyzeEntropy(ReadOnlySpan<uint> argb, int width, int height, bool usePalette, int paletteSize, int transformBits,
        out bool redAndBlueAlwaysZero)
    {
        redAndBlueAlwaysZero = true;
        if (usePalette && paletteSize <= 16)
            return EntropyMode.Palette;

        uint[] histoArray = ArrayPool<uint>.Shared.Rent(HistoTotal * 256);
        try
        {
            var histo = histoArray.AsSpan(0, HistoTotal * 256);
            histo.Clear();
            uint previousPixel = argb[0];
            for (int y = 0; y < height; y++)
            {
                var row = argb.Slice(y * width, width);
                var previousRow = y > 0 ? argb.Slice((y - 1) * width, width) : default;
                for (int x = 0; x < width; x++)
                {
                    uint pix = row[x];
                    uint diff = Vp8LEntropy.SubPixels(pix, previousPixel);
                    previousPixel = pix;
                    if (diff == 0 || (y > 0 && pix == previousRow[x]))
                        continue;
                    AddSingle(histo, pix, HistoAlpha, HistoRed, HistoGreen, HistoBlue);
                    AddSingle(histo, diff, HistoAlphaPred, HistoRedPred, HistoGreenPred, HistoBluePred);
                    AddSingleSubGreen(histo, pix, HistoRedSubGreen, HistoBlueSubGreen);
                    AddSingleSubGreen(histo, diff, HistoRedPredSubGreen, HistoBluePredSubGreen);
                    histo[HistoPalette * 256 + PaletteHash(pix)]++;
                }
            }

            // The difference histograms surely hold at least one zero, which the test above drops.
            histo[HistoRedPredSubGreen * 256]++;
            histo[HistoBluePredSubGreen * 256]++;
            histo[HistoRedPred * 256]++;
            histo[HistoGreenPred * 256]++;
            histo[HistoBluePred * 256]++;
            histo[HistoAlphaPred * 256]++;

            Span<ulong> component = stackalloc ulong[HistoTotal];
            for (int j = 0; j < HistoTotal; j++)
                component[j] = Vp8LEntropy.BitsEntropy(histo.Slice(j * 256, 256));

            Span<ulong> entropy = stackalloc ulong[5];
            entropy[(int)EntropyMode.Direct] = component[HistoAlpha] + component[HistoRed] + component[HistoGreen] + component[HistoBlue];
            entropy[(int)EntropyMode.Spatial] = component[HistoAlphaPred] + component[HistoRedPred] + component[HistoGreenPred] + component[HistoBluePred];
            entropy[(int)EntropyMode.SubGreen] = component[HistoAlpha] + component[HistoRedSubGreen] + component[HistoGreen] + component[HistoBlueSubGreen];
            entropy[(int)EntropyMode.SpatialSubGreen] = component[HistoAlphaPred] + component[HistoRedPredSubGreen] + component[HistoGreenPred] + component[HistoBluePredSubGreen];
            entropy[(int)EntropyMode.Palette] = component[HistoPalette];

            // What storing each transform costs: 14 predictor modes, 24 for the three colour multipliers, 8 bits a palette entry.
            ulong tiles = (ulong)(Vp8LEntropy.SubSampleSize(width, transformBits) * Vp8LEntropy.SubSampleSize(height, transformBits));
            entropy[(int)EntropyMode.Spatial] += tiles * Vp8LEntropy.FastLog2(14);
            entropy[(int)EntropyMode.SpatialSubGreen] += tiles * Vp8LEntropy.FastLog2(24);
            entropy[(int)EntropyMode.Palette] += ((ulong)paletteSize * 8) << Vp8LEntropy.PrecisionBits;

            int last = usePalette ? (int)EntropyMode.Palette : (int)EntropyMode.SpatialSubGreen;
            int min = 0;
            for (int k = 1; k <= last; k++)
            {
                if (entropy[min] > entropy[k])
                    min = k;
            }

            // Whether red and blue are all zero under that choice, so cross-colour can be skipped.
            ReadOnlySpan<byte> pairs = [HistoRed, HistoBlue, HistoRedPred, HistoBluePred, HistoRedSubGreen, HistoBlueSubGreen,
                HistoRedPredSubGreen, HistoBluePredSubGreen, HistoRed, HistoBlue];
            var red = histo.Slice(pairs[2 * min] * 256, 256);
            var blue = histo.Slice(pairs[2 * min + 1] * 256, 256);
            for (int i = 1; i < 256; i++)
            {
                if ((red[i] | blue[i]) != 0)
                {
                    redAndBlueAlwaysZero = false;
                    break;
                }
            }

            return (EntropyMode)min;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(histoArray);
        }
    }

    private static void AddSingle(Span<uint> histo, uint p, int a, int r, int g, int b)
    {
        histo[a * 256 + (int)(p >> 24)]++;
        histo[r * 256 + (int)((p >> 16) & 0xFF)]++;
        histo[g * 256 + (int)((p >> 8) & 0xFF)]++;
        histo[b * 256 + (int)(p & 0xFF)]++;
    }

    private static void AddSingleSubGreen(Span<uint> histo, uint p, int r, int b)
    {
        int green = (int)p >> 8;
        histo[r * 256 + ((((int)p >> 16) - green) & 0xFF)]++;
        histo[b * 256 + (((int)p - green) & 0xFF)]++;
    }

    private static int PaletteHash(uint pix) => (int)((((ulong)pix + (pix >> 19)) * 0x39C5FBA7ul & 0xFFFFFFFFul) >> 24);

    // ---------------------------------------------------------------------------------------
    // Palette

    /// <summary>
    /// Collects the distinct colours, sorted ascending, into <paramref name="palette"/>. Returns
    /// their number, or 257 as soon as there are more than 256.
    /// </summary>
    private static int ColourPalette(ReadOnlySpan<uint> argb, Span<uint> palette)
    {
        const int hashSize = MaxPaletteSize * 4;
        const int hashShift = 22;
        Span<uint> colours = stackalloc uint[hashSize];
        Span<bool> inUse = stackalloc bool[hashSize];
        colours.Clear();
        inUse.Clear();
        int count = 0;
        uint last = ~argb[0];
        foreach (uint pix in argb)
        {
            if (pix == last)
                continue;
            last = pix;
            int key = Vp8LBackwardRefs.HashPix(pix, hashShift);
            while (true)
            {
                if (!inUse[key])
                {
                    colours[key] = pix;
                    inUse[key] = true;
                    if (++count > MaxPaletteSize)
                        return MaxPaletteSize + 1;
                    break;
                }

                if (colours[key] == pix)
                    break;
                key = (key + 1) & (hashSize - 1);
            }
        }

        count = 0;
        for (int i = 0; i < hashSize; i++)
        {
            if (inUse[i])
                palette[count++] = colours[i];
        }

        palette[..count].Sort();
        return count;
    }

    /// <summary>
    /// The palette in ascending order, as collected, except that with more than 17 colours (so
    /// no bundling) transparent black goes last, where it need not be stored: libwebp's
    /// kSortedDefault, which low effort uses.
    /// </summary>
    private static void SortDefault(ReadOnlySpan<uint> sorted, Span<uint> palette)
    {
        if (sorted[0] == 0 && sorted.Length > 17)
        {
            sorted[1..].CopyTo(palette);
            palette[^1] = 0;
        }
        else
        {
            sorted.CopyTo(palette);
        }
    }

    /// <summary>
    /// Orders the palette to keep the deltas between consecutive entries small, since the
    /// palette is stored delta coded: libwebp's kMinimizeDelta sorting.
    /// </summary>
    private static void SortMinimizeDeltas(ReadOnlySpan<uint> sorted, Span<uint> palette)
    {
        sorted.CopyTo(palette);
        int count = palette.Length;
        if (!HasNonMonotonousDeltas(sorted))
            return;

        // With more than 17 colours there is no bundling, so a trailing transparent black can be
        // left out of the stored palette: move it to the end.
        if (count > 17 && palette[0] == 0)
        {
            count--;
            (palette[count], palette[0]) = (palette[0], palette[count]);
        }

        uint predict = 0;
        for (int i = 0; i < count; i++)
        {
            int bestIndex = i;
            uint bestScore = uint.MaxValue;
            for (int k = i; k < count; k++)
            {
                uint score = ColourDistance(palette[k], predict);
                if (bestScore > score)
                {
                    bestScore = score;
                    bestIndex = k;
                }
            }

            (palette[bestIndex], palette[i]) = (palette[i], palette[bestIndex]);
            predict = palette[i];
        }
    }

    private static bool HasNonMonotonousDeltas(ReadOnlySpan<uint> palette)
    {
        uint predict = 0;
        int signs = 0;
        foreach (uint colour in palette)
        {
            uint diff = Vp8LEntropy.SubPixels(colour, predict);
            uint rd = (diff >> 16) & 0xFF, gd = (diff >> 8) & 0xFF, bd = diff & 0xFF;
            if (rd != 0)
                signs |= rd < 0x80 ? 1 : 2;
            if (gd != 0)
                signs |= gd < 0x80 ? 8 : 16;
            if (bd != 0)
                signs |= bd < 0x80 ? 64 : 128;
            predict = colour;
        }

        return (signs & (signs << 1)) != 0;
    }

    private static uint ComponentDistance(uint v) => v <= 128 ? v : 256 - v;

    private static uint ColourDistance(uint a, uint b)
    {
        uint diff = Vp8LEntropy.SubPixels(a, b);
        uint score = ComponentDistance(diff & 0xFF) + ComponentDistance((diff >> 8) & 0xFF) + ComponentDistance((diff >> 16) & 0xFF);
        return score * 9 + ComponentDistance((diff >> 24) & 0xFF);
    }

    /// <summary>Writes the colour indexing transform and its delta-coded palette.</summary>
    private static void EncodePalette(Vp8LBitWriter bw, ReadOnlySpan<uint> palette, bool lowEffort, Workspace work)
    {
        int size = palette.Length;

        // A last entry of transparent black need not be stored when there is no bundling: entries
        // past the stored ones are transparent black.
        int encodedSize = palette[size - 1] == 0 && size > 17 ? size - 1 : size;
        bw.PutBits(1, 1);
        bw.PutBits(ColourIndexingTransform, 2);
        bw.PutBits((uint)(encodedSize - 1), 8);
        Span<uint> deltas = stackalloc uint[MaxPaletteSize];
        deltas[0] = palette[0];
        for (int i = encodedSize - 1; i >= 1; i--)
            deltas[i] = Vp8LEntropy.SubPixels(palette[i], palette[i - 1]);
        EncodeImageNoHuffman(bw, deltas[..encodedSize], encodedSize, 1, 20, lowEffort, work);
    }

    /// <summary>
    /// Replaces each pixel by its palette index in green, bundling 8, 4 or 2 indices to a pixel
    /// for palettes of 2, 4 or 16 colours. Returns the bundled width.
    /// </summary>
    private static int MapImageFromPalette(ReadOnlySpan<uint> picture, int width, int height, ReadOnlySpan<uint> palette, Span<uint> output)
    {
        int size = palette.Length;
        int xbits = size <= 2 ? 3 : size <= 4 ? 2 : size <= 16 ? 1 : 0;
        int packedWidth = Vp8LEntropy.SubSampleSize(width, xbits);

        // An open addressing map from colour to index, as for collecting the palette.
        const int hashSize = MaxPaletteSize * 4;
        Span<uint> colours = stackalloc uint[hashSize];
        Span<short> indices = stackalloc short[hashSize];
        indices.Fill(-1);
        for (int i = 0; i < size; i++)
        {
            int key = Vp8LBackwardRefs.HashPix(palette[i], 22);
            while (indices[key] >= 0)
                key = (key + 1) & (hashSize - 1);
            colours[key] = palette[i];
            indices[key] = (short)i;
        }

        byte[] rowArray = ArrayPool<byte>.Shared.Rent(width);
        try
        {
            var row = rowArray.AsSpan(0, width);
            uint previousPixel = palette[0];
            byte previousIndex = 0;
            for (int y = 0; y < height; y++)
            {
                var source = picture.Slice(y * width, width);
                for (int x = 0; x < width; x++)
                {
                    uint pix = source[x];
                    if (pix != previousPixel)
                    {
                        int key = Vp8LBackwardRefs.HashPix(pix, 22);
                        while (colours[key] != pix || indices[key] < 0)
                            key = (key + 1) & (hashSize - 1);
                        previousIndex = (byte)indices[key];
                        previousPixel = pix;
                    }

                    row[x] = previousIndex;
                }

                BundleColourMap(row, xbits, output.Slice(y * packedWidth, packedWidth));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowArray);
        }

        return packedWidth;
    }

    private static void BundleColourMap(ReadOnlySpan<byte> row, int xbits, Span<uint> output)
    {
        if (xbits == 0)
        {
            for (int x = 0; x < row.Length; x++)
                output[x] = 0xFF000000 | ((uint)row[x] << 8);
            return;
        }

        int bitDepth = 1 << (3 - xbits);
        int mask = (1 << xbits) - 1;
        uint code = 0xFF000000;
        for (int x = 0; x < row.Length; x++)
        {
            int sub = x & mask;
            if (sub == 0)
                code = 0xFF000000;
            code |= (uint)row[x] << (8 + bitDepth * sub);
            output[x >> xbits] = code;
        }
    }

    private static void SubtractGreen(Span<uint> argb)
    {
        for (int i = 0; i < argb.Length; i++)
        {
            uint p = argb[i];
            uint green = (p >> 8) & 0xFF;
            uint red = (((p >> 16) & 0xFF) - green) & 0xFF;
            uint blue = ((p & 0xFF) - green) & 0xFF;
            argb[i] = (p & 0xFF00FF00u) | (red << 16) | blue;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Entropy coded images

    /// <summary>
    /// A sub-image (transform data, palette, entropy image): one Huffman code group, no colour
    /// cache, no entropy image of its own. <paramref name="lowEffort"/> reaches the hash chain
    /// only: libwebp searches a sub-image's references in full at every method.
    /// </summary>
    private static void EncodeImageNoHuffman(Vp8LBitWriter bw, ReadOnlySpan<uint> argb, int width, int height, int quality, bool lowEffort,
        Span<uint> chain, Vp8LBackwardRefs refs, Vp8LBackwardRefs scratch)
    {
        chain = chain[..(width * height)];
        Vp8LBackwardRefs.HashChainFill(chain, quality, argb, width, height, lowEffort);
        Vp8LBackwardRefs.GetBackwardReferences(width, height, argb, quality, lowEffort: false,
            Vp8LBackwardRefs.Lz77.Standard | Vp8LBackwardRefs.Lz77.Rle, 0, chain, refs, scratch);

        using var owned = new Vp8LOwnedHistogram(0);
        owned.Histogram.AddAll(refs);
        using var codes = new HuffmanCodes(1, 0);
        codes.Build(0, owned.Histogram);

        bw.PutBits(0, 1);
        for (int k = 0; k < 5; k++)
            codes.Store(bw, k);
        StoreImage(bw, width, 0, refs, [0], codes);
    }

    private static void EncodeImageNoHuffman(Vp8LBitWriter bw, ReadOnlySpan<uint> argb, int width, int height, int quality, bool lowEffort,
        Workspace work) =>
        EncodeImageNoHuffman(bw, argb, width, height, quality, lowEffort, work.Chain, work.SubImageRefs, work.SubImageScratch);

    /// <summary>
    /// The main image: for each LZ77 choice, references, an entropy image of clustered Huffman
    /// codes, and the coded pixels; the smallest result is kept. <paramref name="cacheBits"/> is
    /// the largest colour cache to try, 0 meaning the largest there is.
    /// </summary>
    private static void EncodeImageInternal(Vp8LBitWriter bw, ReadOnlySpan<uint> argb, int width, int height, int quality, bool lowEffort,
        bool tryBox, int cacheBits, int histoBitsIn, Workspace work)
    {
        int histoXSize = Vp8LEntropy.SubSampleSize(width, histoBitsIn);
        int histoYSize = Vp8LEntropy.SubSampleSize(height, histoBitsIn);
        int histoImageSize = histoXSize * histoYSize;
        var chain = work.Chain[..(width * height)];

        // The entropy image is coded while the main image's references and hash chain are still
        // needed, so it has its own.
        uint[] symbolsArray = ArrayPool<uint>.Shared.Rent(histoImageSize);
        uint[] histoChainArray = ArrayPool<uint>.Shared.Rent(histoImageSize);
        int iterations = tryBox ? 2 : 1;
        using var best = new Vp8LBitWriter(iterations > 1 ? bw.NumBytes + 1024 : 0);
        try
        {
            Vp8LBackwardRefs.HashChainFill(chain, quality, argb, width, height, lowEffort);
            int cacheBitsInit = cacheBits == 0 ? Vp8LBackwardRefs.MaxColourCacheBits : cacheBits;
            var start = bw.Position;
            int bestSize = int.MaxValue;
            if (iterations > 1)
                best.CopyFrom(bw);

            var symbols = symbolsArray.AsSpan(0, histoImageSize);
            for (int iteration = 0; iteration < iterations; iteration++)
            {
                var types = iteration == 0 ? Vp8LBackwardRefs.Lz77.Standard | Vp8LBackwardRefs.Lz77.Rle : Vp8LBackwardRefs.Lz77.Box;
                int cacheBitsBest = Vp8LBackwardRefs.GetBackwardReferences(width, height, argb, quality, lowEffort, types, cacheBitsInit,
                    chain, work.Refs, work.Scratch);
                bw.Reset(start);

                HuffmanCodes codes;
                using (var histograms = new Vp8LHistogramSet(histoImageSize, cacheBitsBest))
                using (var scratch = new Vp8LOwnedHistogram(cacheBitsBest))
                {
                    Vp8LHistogramImage.Build(width, height, work.Refs, quality, lowEffort, histoBitsIn, cacheBitsBest, histograms, scratch.Histogram, symbols);
                    codes = new HuffmanCodes(histograms.Size, cacheBitsBest);
                    for (int i = 0; i < histograms.Size; i++)
                        codes.Build(i, histograms.Histograms[i]);
                }

                using (codes)
                {
                    if (cacheBitsBest > 0)
                    {
                        bw.PutBits(1, 1);
                        bw.PutBits((uint)cacheBitsBest, 4);
                    }
                    else
                    {
                        bw.PutBits(0, 1);
                    }

                    int groups = 0;
                    for (int i = 0; i < histoImageSize; i++)
                    {
                        if (symbols[i] >= groups)
                            groups = (int)symbols[i] + 1;
                        symbols[i] <<= 8;
                    }

                    int histoBits = histoBitsIn;
                    bool writeEntropyImage = groups > 1;
                    bw.PutBits(writeEntropyImage ? 1u : 0u, 1);
                    if (writeEntropyImage)
                    {
                        histoBits = Vp8LPredictorEncoder.OptimizeSampling(symbols, width, height, histoBitsIn, MaxHuffmanBits);
                        bw.PutBits((uint)(histoBits - 2), 3);
                        EncodeImageNoHuffman(bw, symbols, Vp8LEntropy.SubSampleSize(width, histoBits), Vp8LEntropy.SubSampleSize(height, histoBits),
                            quality, lowEffort, histoChainArray, work.SubImageRefs, work.SubImageScratch);
                    }

                    for (int i = 0; i < 5 * groups; i++)
                        codes.Store(bw, i);

                    StoreImage(bw, width, histoBits, work.Refs, symbols, codes);
                }

                if (bw.NumBytes < bestSize)
                {
                    bestSize = bw.NumBytes;
                    bw.Swap(best);
                }
            }

            bw.Swap(best);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(symbolsArray);
            ArrayPool<uint>.Shared.Return(histoChainArray);
        }
    }

    /// <summary>Writes the references, each with the codes of the group its tile maps to: libwebp's StoreImageToBitMask.</summary>
    private static void StoreImage(Vp8LBitWriter bw, int width, int histoBits, Vp8LBackwardRefs refs, ReadOnlySpan<uint> symbols, HuffmanCodes codes)
    {
        int histoXSize = histoBits != 0 ? Vp8LEntropy.SubSampleSize(width, histoBits) : 1;
        int tileMask = histoBits == 0 ? 0 : -(1 << histoBits);
        int x = 0, y = 0;
        int tileX = 0, tileY = 0;
        int group = (int)(symbols[0] >> 8) & 0xFFFF;
        foreach (ref readonly var v in refs.Span)
        {
            if (tileX != (x & tileMask) || tileY != (y & tileMask))
            {
                tileX = x & tileMask;
                tileY = y & tileMask;
                group = (int)(symbols[(y >> histoBits) * histoXSize + (x >> histoBits)] >> 8) & 0xFFFF;
            }

            int baseCode = 5 * group;
            if (v.IsLiteral)
            {
                codes.Write(bw, baseCode, (int)(v.Value >> 8) & 0xFF);
                codes.Write(bw, baseCode + 1, (int)(v.Value >> 16) & 0xFF);
                codes.Write(bw, baseCode + 2, (int)v.Value & 0xFF);
                codes.Write(bw, baseCode + 3, (int)(v.Value >> 24));
            }
            else if (v.IsCacheIndex)
            {
                codes.Write(bw, baseCode, Vp8LEntropy.LiteralCodes + Vp8LEntropy.LengthCodes + (int)v.Value);
            }
            else
            {
                Vp8LEntropy.PrefixEncode(v.Length, out int code, out int extraBits, out int extraValue);
                codes.WriteWithExtraBits(bw, baseCode, Vp8LEntropy.LiteralCodes + code, extraValue, extraBits);

                // The distance's extra bits can be 18 and its code 15 bits: written separately.
                Vp8LEntropy.PrefixEncode((int)v.Value, out code, out extraBits, out extraValue);
                codes.Write(bw, baseCode + 4, code);
                bw.PutBits((uint)extraValue, extraBits);
            }

            x += v.Length;
            while (x >= width)
            {
                x -= width;
                y++;
            }
        }
    }

    /// <summary>
    /// The five Huffman codes (green, red, blue, alpha, distance) of each group: lengths and
    /// bit-reversed codes in pooled arrays.
    /// </summary>
    private sealed class HuffmanCodes : IDisposable
    {
        private readonly int[] _offsets;
        private readonly int[] _sizes;
        private byte[]? _lengths;
        private ushort[]? _codes;

        public HuffmanCodes(int groups, int cacheBits)
        {
            _offsets = ArrayPool<int>.Shared.Rent(5 * groups);
            _sizes = ArrayPool<int>.Shared.Rent(5 * groups);
            int total = 0;
            for (int i = 0; i < 5 * groups; i++)
            {
                int k = i % 5;
                _sizes[i] = k == 0 ? Vp8LEntropy.NumCodes(cacheBits) : k == 4 ? Vp8LEntropy.DistanceCodes : 256;
                _offsets[i] = total;
                total += _sizes[i];
            }

            _lengths = ArrayPool<byte>.Shared.Rent(total);
            _codes = ArrayPool<ushort>.Shared.Rent(total);
            _lengths.AsSpan(0, total).Clear();
        }

        private Span<byte> Lengths(int i) => _lengths.AsSpan(_offsets[i], _sizes[i]);
        private Span<ushort> Codes(int i) => _codes.AsSpan(_offsets[i], _sizes[i]);

        /// <summary>Builds the five codes of group <paramref name="group"/> from its histogram, which this changes.</summary>
        public void Build(int group, Vp8LHistogram histogram)
        {
            int maxSymbols = Vp8LEntropy.NumCodes(Vp8LBackwardRefs.MaxColourCacheBits);
            byte[] rle = ArrayPool<byte>.Shared.Rent(maxSymbols);
            var tree = ArrayPool<HuffmanTreeNode>.Shared.Rent(3 * maxSymbols);
            try
            {
                // Green (with lengths and cache), red, blue, alpha, distance: the histogram's order.
                for (int k = 0; k < 5; k++)
                {
                    int i = 5 * group + k;
                    Vp8LHuffmanEncoder.CreateTree(histogram.Population(k), Vp8LHuffmanEncoder.MaxCodeLength, rle, tree, Lengths(i), Codes(i));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rle);
                ArrayPool<HuffmanTreeNode>.Shared.Return(tree);
            }
        }

        public void Write(Vp8LBitWriter bw, int code, int symbol)
        {
            int at = _offsets[code] + symbol;
            bw.PutBits(_codes![at], _lengths![at]);
        }

        public void WriteWithExtraBits(Vp8LBitWriter bw, int code, int symbol, int bits, int extraBits)
        {
            int at = _offsets[code] + symbol;
            int depth = _lengths![at];
            bw.PutBits(((uint)bits << depth) | _codes![at], depth + extraBits);
        }

        /// <summary>Writes code <paramref name="i"/>'s lengths into the stream, then drops a code of one symbol to zero bits.</summary>
        public void Store(Vp8LBitWriter bw, int i)
        {
            StoreHuffmanCode(bw, Lengths(i));
            ClearIfOnlyOneSymbol(Lengths(i), Codes(i));
        }

        public void Dispose()
        {
            if (_lengths is null || _codes is null)
                return;
            ArrayPool<byte>.Shared.Return(_lengths);
            ArrayPool<ushort>.Shared.Return(_codes);
            ArrayPool<int>.Shared.Return(_offsets);
            ArrayPool<int>.Shared.Return(_sizes);
            _lengths = null;
            _codes = null;
        }
    }

    /// <summary>A code with a single symbol needs no bits per symbol.</summary>
    private static void ClearIfOnlyOneSymbol(Span<byte> lengths, Span<ushort> codes)
    {
        int count = 0;
        foreach (byte length in lengths)
        {
            if (length != 0 && ++count > 1)
                return;
        }

        lengths.Clear();
        codes.Clear();
    }

    /// <summary>Writes a Huffman code's lengths: the simple form for one or two small symbols, otherwise run-length coded.</summary>
    private static void StoreHuffmanCode(Vp8LBitWriter bw, ReadOnlySpan<byte> lengths)
    {
        int count = 0;
        Span<int> symbols = [0, 0];
        for (int i = 0; i < lengths.Length && count < 3; i++)
        {
            if (lengths[i] == 0)
                continue;
            if (count < 2)
                symbols[count] = i;
            count++;
        }

        if (count == 0)
        {
            // An empty code: the simple form with one symbol, 0.
            bw.PutBits(0x01, 4);
        }
        else if (count <= 2 && symbols[0] < 256 && symbols[1] < 256)
        {
            bw.PutBits(1, 1);
            bw.PutBits((uint)(count - 1), 1);
            if (symbols[0] <= 1)
            {
                bw.PutBits(0, 1);
                bw.PutBits((uint)symbols[0], 1);
            }
            else
            {
                bw.PutBits(1, 1);
                bw.PutBits((uint)symbols[0], 8);
            }

            if (count == 2)
                bw.PutBits((uint)symbols[1], 8);
        }
        else
        {
            StoreFullHuffmanCode(bw, lengths);
        }
    }

    private static void StoreFullHuffmanCode(Vp8LBitWriter bw, ReadOnlySpan<byte> lengths)
    {
        const int codeLengthCodes = Vp8LEntropy.CodeLengthCodes;
        HuffmanToken[] tokenArray = ArrayPool<HuffmanToken>.Shared.Rent(lengths.Length);
        try
        {
            var tokens = tokenArray.AsSpan(0, lengths.Length);
            bw.PutBits(0, 1);
            int numTokens = Vp8LHuffmanEncoder.CompressLengths(lengths, tokens);

            Span<uint> histogram = stackalloc uint[codeLengthCodes];
            Span<byte> rle = stackalloc byte[codeLengthCodes];
            Span<HuffmanTreeNode> tree = stackalloc HuffmanTreeNode[3 * codeLengthCodes];
            Span<byte> codeLengths = stackalloc byte[codeLengthCodes];
            Span<ushort> codes = stackalloc ushort[codeLengthCodes];
            histogram.Clear();
            for (int i = 0; i < numTokens; i++)
                histogram[tokens[i].Code]++;
            Vp8LHuffmanEncoder.CreateTree(histogram, 7, rle, tree, codeLengths, codes);

            // The code length code lengths, in the order that leaves the rarest last, trailing zeros dropped.
            ReadOnlySpan<byte> storageOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
            int toStore = codeLengthCodes;
            for (; toStore > 4; toStore--)
            {
                if (codeLengths[storageOrder[toStore - 1]] != 0)
                    break;
            }

            bw.PutBits((uint)(toStore - 4), 4);
            for (int i = 0; i < toStore; i++)
                bw.PutBits(codeLengths[storageOrder[i]], 3);

            ClearIfOnlyOneSymbol(codeLengths, codes);

            // Trailing zero lengths need not be written when saying how many lengths follow is cheaper.
            int trailingZeroBits = 0;
            int trimmedLength = numTokens;
            for (int i = numTokens - 1; i >= 0; i--)
            {
                int ix = tokens[i].Code;
                if (ix != 0 && ix != 17 && ix != 18)
                    break;
                trimmedLength--;
                trailingZeroBits += codeLengths[ix];
                if (ix == 17)
                    trailingZeroBits += 3;
                else if (ix == 18)
                    trailingZeroBits += 7;
            }

            bool writeTrimmedLength = trimmedLength > 1 && trailingZeroBits > 12;
            int length = writeTrimmedLength ? trimmedLength : numTokens;
            bw.PutBits(writeTrimmedLength ? 1u : 0u, 1);
            if (writeTrimmedLength)
            {
                if (trimmedLength == 2)
                {
                    bw.PutBits(0, 3 + 2);
                }
                else
                {
                    int nbits = Vp8LEntropy.Log2Floor((uint)(trimmedLength - 2));
                    int nbitpairs = nbits / 2 + 1;
                    bw.PutBits((uint)(nbitpairs - 1), 3);
                    bw.PutBits((uint)(trimmedLength - 2), nbitpairs * 2);
                }
            }

            for (int i = 0; i < length; i++)
            {
                int ix = tokens[i].Code;
                bw.PutBits(codes[ix], codeLengths[ix]);
                switch (ix)
                {
                    case 16:
                        bw.PutBits(tokens[i].ExtraBits, 2);
                        break;
                    case 17:
                        bw.PutBits(tokens[i].ExtraBits, 3);
                        break;
                    case 18:
                        bw.PutBits(tokens[i].ExtraBits, 7);
                        break;
                }
            }
        }
        finally
        {
            ArrayPool<HuffmanToken>.Shared.Return(tokenArray);
        }
    }
}
