using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.Png;

/// <summary>
/// Reverses PNG filtering (filter method 0) for one row, and applies it for the encoder. Filtering works on bytes, with "the
/// pixel to the left" meaning <c>bpp</c> bytes back, where bpp is the bytes per complete pixel
/// rounded up to 1, so sub-byte depths filter byte by byte.
/// </summary>
/// <remarks>
/// Sub, Average and Paeth depend on the pixel just written, so they cannot run across a row in
/// parallel. With two or more bytes per pixel the vector paths instead work on one whole pixel
/// per step, every byte of it at once, which is what libpng's SIMD filters do. Each step loads
/// and stores a full vector: the bytes beyond the pixel are scratch that the following steps
/// overwrite, and the last pixels of a row, where a full vector no longer fits, are left to the
/// scalar loops.
/// </remarks>
internal static class PngFilter
{
    public const byte None = 0;
    public const byte Sub = 1;
    public const byte Up = 2;
    public const byte Average = 3;
    public const byte Paeth = 4;

    /// <summary>
    /// Writes the unfiltered row to <paramref name="current"/>. <paramref name="previous"/> is the
    /// unfiltered row above, or empty for the first row of an image or of an Adam7 pass, where the
    /// row above counts as all zero.
    /// </summary>
    public static void Unfilter(byte filter, ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp) =>
        Unfilter(filter, filtered, previous, current, bpp, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector paths switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void Unfilter(byte filter, ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp, bool vectorised)
    {
        // Slicing everything to one length up front lets the JIT drop most bounds checks below.
        int length = filtered.Length;
        current = current[..length];
        bool first = previous.IsEmpty;
        if (!first)
            previous = previous[..length];

        // The per-pixel vector steps hold a pixel in the low half of a vector, so up to 8 bytes.
        bool pixelSteps = vectorised && bpp is >= 2 and <= 8;

        switch (filter)
        {
            case None:
                filtered.CopyTo(current);
                break;
            case Sub:
                UnfilterSub(filtered, current, bpp, pixelSteps);
                break;
            case Up:
                if (first)
                    filtered.CopyTo(current);
                else
                    UnfilterUp(filtered, previous, current, vectorised);
                break;
            case Average:
                if (first)
                    UnfilterAverageFirst(filtered, current, bpp);
                else
                    UnfilterAverage(filtered, previous, current, bpp, pixelSteps);
                break;
            case Paeth:
                // With a zero row above, the Paeth predictor always picks the left byte: Sub.
                if (first)
                    UnfilterSub(filtered, current, bpp, pixelSteps);
                else
                    UnfilterPaeth(filtered, previous, current, bpp, vectorised && bpp is 1 or 2 or 3 or 4 or 6 or 8);
                break;
            default:
                throw ImagingException.Corrupt(ImageFormat.Png, $"A PNG row uses filter type {filter}; only 0 to 4 exist.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterSub(ReadOnlySpan<byte> filtered, Span<byte> current, int bpp, bool pixelSteps)
    {
        int i = 0;
        if (pixelSteps)
        {
            ref byte source = ref MemoryMarshal.GetReference(filtered);
            ref byte target = ref MemoryMarshal.GetReference(current);
            var left = Vector128<byte>.Zero;
            for (int last = filtered.Length - Vector128<byte>.Count; i <= last; i += bpp)
            {
                left += Vector128.LoadUnsafe(ref source, (nuint)i);
                left.StoreUnsafe(ref target, (nuint)i);
            }
        }

        if (i == 0)
        {
            i = Math.Min(bpp, filtered.Length);
            filtered[..i].CopyTo(current);
        }

        for (; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + current[i - bpp]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterUp(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, bool vectorised)
    {
        int i = 0;
        if (vectorised)
        {
            ref byte source = ref MemoryMarshal.GetReference(filtered);
            ref byte above = ref MemoryMarshal.GetReference(previous);
            ref byte target = ref MemoryMarshal.GetReference(current);
            if (Vector256.IsHardwareAccelerated)
            {
                for (int last = filtered.Length - Vector256<byte>.Count; i <= last; i += Vector256<byte>.Count)
                    (Vector256.LoadUnsafe(ref source, (nuint)i) + Vector256.LoadUnsafe(ref above, (nuint)i)).StoreUnsafe(ref target, (nuint)i);
            }

            for (int last = filtered.Length - Vector128<byte>.Count; i <= last; i += Vector128<byte>.Count)
                (Vector128.LoadUnsafe(ref source, (nuint)i) + Vector128.LoadUnsafe(ref above, (nuint)i)).StoreUnsafe(ref target, (nuint)i);
        }

        for (; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + previous[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterAverageFirst(ReadOnlySpan<byte> filtered, Span<byte> current, int bpp)
    {
        int head = Math.Min(bpp, filtered.Length);
        filtered[..head].CopyTo(current);
        for (int i = head; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + (current[i - bpp] >> 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterAverage(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp, bool pixelSteps)
    {
        int i = 0;
        if (pixelSteps)
        {
            ref byte source = ref MemoryMarshal.GetReference(filtered);
            ref byte above = ref MemoryMarshal.GetReference(previous);
            ref byte target = ref MemoryMarshal.GetReference(current);
            var low = Vector128.Create((ushort)0xFF);
            var left = Vector128<ushort>.Zero;
            for (int last = filtered.Length - Vector128<byte>.Count; i <= last; i += bpp)
            {
                var up = Vector128.WidenLower(Vector128.LoadUnsafe(ref above, (nuint)i));
                var raw = Vector128.WidenLower(Vector128.LoadUnsafe(ref source, (nuint)i));
                left = (raw + ((left + up) >> 1)) & low;
                Vector128.Narrow(left, left).StoreUnsafe(ref target, (nuint)i);
            }
        }

        if (i == 0)
        {
            int head = Math.Min(bpp, filtered.Length);
            for (; i < head; i++)
                current[i] = (byte)(filtered[i] + (previous[i] >> 1));
        }

        for (; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + ((current[i - bpp] + previous[i]) >> 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UnfilterPaeth(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp, bool pixelSteps)
    {
        int i = 0;
        if (pixelSteps)
        {
            ref byte source = ref MemoryMarshal.GetReference(filtered);
            ref byte above = ref MemoryMarshal.GetReference(previous);
            ref byte target = ref MemoryMarshal.GetReference(current);
            var low = Vector128.Create((short)0xFF);

            // a is the pixel to the left, b the one above and c the one above left, as 16-bit
            // lanes so the differences keep their sign.
            var a = Vector128<short>.Zero;
            var c = Vector128<short>.Zero;
            int flatStep = Vector128<byte>.Count / bpp * bpp;
            for (int last = filtered.Length - Vector128<byte>.Count; i <= last; i += bpp)
            {
                var aboveBytes = Vector128.LoadUnsafe(ref above, (nuint)i);
                var rawBytes = Vector128.LoadUnsafe(ref source, (nuint)i);

                // Flat colour, which is most of a diagram or screenshot: where the next 16 bytes
                // filter to zero and the row above repeats pixel for pixel, b equals c, the
                // predictor is a, and every pixel is a copy of the one to its left. Writing those
                // copies at once skips the pixel to pixel chain for the whole run.
                if (i >= bpp && (rawBytes | (aboveBytes ^ Vector128.LoadUnsafe(ref above, (nuint)(i - bpp)))) == Vector128<byte>.Zero)
                {
                    RepeatPixel(Vector128.Narrow(a, a).AsByte(), bpp).StoreUnsafe(ref target, (nuint)i);
                    i += flatStep - bpp;
                    continue;
                }

                var b = Vector128.WidenLower(aboveBytes).AsInt16();
                var raw = Vector128.WidenLower(rawBytes).AsInt16();

                // Everything that does not involve a is computed off the chain that links one
                // pixel to the next, including the result for each of the three predictions, so
                // that chain is only: two differences, two comparisons and a select.
                var da = b - c;
                var pa = Vector128.Abs(da);
                var viaB = (raw + b) & low;
                var viaC = (raw + c) & low;
                var db = a - c;
                var pb = Vector128.Abs(db);
                var pc = Vector128.Abs(da + db);

                // The scalar predictor takes a when pa <= pb and pa <= pc, else b when pb <= pc.
                var notA = Vector128.GreaterThan(pa, pb) | Vector128.GreaterThan(pa, pc);
                var viaBOrC = Vector128.ConditionalSelect(Vector128.GreaterThan(pb, pc), viaC, viaB);
                a = Vector128.ConditionalSelect(notA, viaBOrC, (raw + a) & low);
                c = b;
                Vector128.Narrow(a, a).AsByte().StoreUnsafe(ref target, (nuint)i);
            }
        }

        if (i == 0)
        {
            // For the first pixel the left and upper left bytes are zero, so the predictor is the byte above.
            int head = Math.Min(bpp, filtered.Length);
            for (; i < head; i++)
                current[i] = (byte)(filtered[i] + previous[i]);
        }

        if (bpp == 1 && i < filtered.Length)
        {
            // One byte per pixel: the left and upper left bytes stay in registers, so the only
            // chain from one byte to the next is the predictor itself.
            int a = current[i - 1];
            int c = previous[i - 1];
            for (; i < filtered.Length; i++)
            {
                int b = previous[i];
                a = (byte)(filtered[i] + PaethPredictor(a, b, c));
                current[i] = (byte)a;
                c = b;
            }
            return;
        }

        for (; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + PaethPredictor(current[i - bpp], previous[i], previous[i - bpp]));
    }

    /// <summary>
    /// Fills a vector with the pixel in its first <paramref name="bpp"/> bytes, repeated. The
    /// masks are written out because a shuffle is one instruction only for a constant mask.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> RepeatPixel(Vector128<byte> pixel, int bpp) => bpp switch
    {
        1 => Vector128.Shuffle(pixel, Vector128<byte>.Zero),
        2 => Vector128.Shuffle(pixel, Vector128.Create((byte)0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1)),
        3 => Vector128.Shuffle(pixel, Vector128.Create((byte)0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0)),
        4 => Vector128.Shuffle(pixel, Vector128.Create((byte)0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3)),
        6 => Vector128.Shuffle(pixel, Vector128.Create((byte)0, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 5, 0, 1, 2, 3)),
        _ => Vector128.Shuffle(pixel, Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3, 4, 5, 6, 7))
    };

    /// <summary>
    /// Filters one row for encoding: each byte minus its predictor. <paramref name="previous"/> is
    /// the row above, or empty for the first row, which counts as all zero.
    /// </summary>
    public static void Filter(byte filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, Span<byte> output, int bpp) =>
        Filter(filter, row, previous, output, bpp, Vector128.IsHardwareAccelerated);

    /// <summary>
    /// As above, with the vector paths switched off when <paramref name="vectorised"/> is false,
    /// for tests. Every predictor here comes from the source rows, not from bytes just written, so
    /// the vector paths take sixteen bytes a step whatever the pixel size. The first row and the
    /// first pixel of a row, whose neighbours are missing, and the tail are left to the scalar loops.
    /// </summary>
    internal static void Filter(byte filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, Span<byte> output, int bpp, bool vectorised)
    {
        int length = row.Length;
        output = output[..length];
        bool first = previous.IsEmpty;
        if (!first)
            previous = previous[..length];

        // Where the scalar loop takes over: the start, unless the vector steps below move it on.
        int i = 0;
        switch (filter)
        {
            case None:
                row.CopyTo(output);
                break;
            case Sub:
                row[..Math.Min(bpp, length)].CopyTo(output);
                i = Math.Min(bpp, length);
                if (vectorised)
                {
                    ref byte source = ref MemoryMarshal.GetReference(row);
                    ref byte target = ref MemoryMarshal.GetReference(output);
                    for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
                        (Vector128.LoadUnsafe(ref source, (nuint)i) - Vector128.LoadUnsafe(ref source, (nuint)(i - bpp))).StoreUnsafe(ref target, (nuint)i);
                }

                for (; i < length; i++)
                    output[i] = (byte)(row[i] - row[i - bpp]);
                break;
            case Up:
                if (first)
                {
                    row.CopyTo(output);
                    break;
                }

                if (vectorised)
                {
                    ref byte source = ref MemoryMarshal.GetReference(row);
                    ref byte above = ref MemoryMarshal.GetReference(previous);
                    ref byte target = ref MemoryMarshal.GetReference(output);
                    for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
                        (Vector128.LoadUnsafe(ref source, (nuint)i) - Vector128.LoadUnsafe(ref above, (nuint)i)).StoreUnsafe(ref target, (nuint)i);
                }

                for (; i < length; i++)
                    output[i] = (byte)(row[i] - previous[i]);
                break;
            case Average:
                if (vectorised && !first && length >= bpp)
                {
                    for (; i < bpp; i++)
                        output[i] = (byte)(row[i] - (previous[i] >> 1));

                    ref byte source = ref MemoryMarshal.GetReference(row);
                    ref byte above = ref MemoryMarshal.GetReference(previous);
                    ref byte target = ref MemoryMarshal.GetReference(output);
                    for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
                    {
                        var left = Vector128.LoadUnsafe(ref source, (nuint)(i - bpp));
                        var up = Vector128.LoadUnsafe(ref above, (nuint)i);
                        // The mean of two bytes rounded down, without a ninth bit.
                        var mean = (left & up) + ((left ^ up) >> 1);
                        (Vector128.LoadUnsafe(ref source, (nuint)i) - mean).StoreUnsafe(ref target, (nuint)i);
                    }
                }

                for (; i < length; i++)
                {
                    int left = i >= bpp ? row[i - bpp] : 0;
                    int up = first ? 0 : previous[i];
                    output[i] = (byte)(row[i] - ((left + up) >> 1));
                }

                break;
            default:
                if (vectorised && !first && length >= bpp)
                {
                    // With nothing to the left the predictor is the byte above.
                    for (; i < bpp; i++)
                        output[i] = (byte)(row[i] - previous[i]);

                    ref byte source = ref MemoryMarshal.GetReference(row);
                    ref byte above = ref MemoryMarshal.GetReference(previous);
                    ref byte target = ref MemoryMarshal.GetReference(output);
                    for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
                    {
                        var left = Vector128.LoadUnsafe(ref source, (nuint)(i - bpp));
                        var up = Vector128.LoadUnsafe(ref above, (nuint)i);
                        var upLeft = Vector128.LoadUnsafe(ref above, (nuint)(i - bpp));
                        var predictor = Vector128.Narrow(
                            PaethPredictor(Vector128.WidenLower(left).AsInt16(), Vector128.WidenLower(up).AsInt16(), Vector128.WidenLower(upLeft).AsInt16()),
                            PaethPredictor(Vector128.WidenUpper(left).AsInt16(), Vector128.WidenUpper(up).AsInt16(), Vector128.WidenUpper(upLeft).AsInt16())).AsByte();
                        (Vector128.LoadUnsafe(ref source, (nuint)i) - predictor).StoreUnsafe(ref target, (nuint)i);
                    }
                }

                for (; i < length; i++)
                {
                    int left = i >= bpp ? row[i - bpp] : 0;
                    int up = first ? 0 : previous[i];
                    int upLeft = !first && i >= bpp ? previous[i - bpp] : 0;
                    output[i] = (byte)(row[i] - PaethPredictor(left, up, upLeft));
                }

                break;
        }
    }

    /// <summary>The Paeth predictor of eight bytes held in 16-bit lanes. Ties go to a, then b, as in the scalar form.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PaethPredictor(Vector128<short> a, Vector128<short> b, Vector128<short> c)
    {
        var da = b - c;
        var db = a - c;
        var pa = Vector128.Abs(da);
        var pb = Vector128.Abs(db);
        var pc = Vector128.Abs(da + db);
        var bOrC = Vector128.ConditionalSelect(Vector128.LessThan(pc, pb), c, b);
        return Vector128.ConditionalSelect(Vector128.LessThan(pb, pa) | Vector128.LessThan(pc, pa), bOrC, a);
    }

    /// <summary>
    /// The sum of the bytes of a filtered row taken as signed values without their signs: what
    /// libpng's heuristic compares between filters.
    /// </summary>
    public static long SumOfMagnitudes(ReadOnlySpan<byte> filtered) => SumOfMagnitudes(filtered, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static long SumOfMagnitudes(ReadOnlySpan<byte> filtered, bool vectorised)
    {
        long sum = 0;
        int i = 0;
        if (vectorised)
        {
            ref byte source = ref MemoryMarshal.GetReference(filtered);
            int last = filtered.Length - Vector128<byte>.Count;
            while (i <= last)
            {
                // Each 16-bit lane takes two magnitudes of at most 128 a step, so 255 steps fit.
                var lanes = Vector128<ushort>.Zero;
                int stop = (int)Math.Min((long)i + 255 * Vector128<byte>.Count, (long)last + 1);
                for (; i < stop; i += Vector128<byte>.Count)
                {
                    // Max(v, -v) is the magnitude; -128 wraps to -128, which as a byte is the 128
                    // wanted. Not Vector128.Abs: .NET 8's software fallback throws on -128.
                    var signed = Vector128.LoadUnsafe(ref source, (nuint)i).AsSByte();
                    var magnitudes = Vector128.Max(signed, Vector128<sbyte>.Zero - signed).AsUInt16();
                    lanes += (magnitudes & Vector128.Create((ushort)0xFF)) + (magnitudes >> 8);
                }

                sum += Vector128.Sum(Vector128.WidenLower(lanes) + Vector128.WidenUpper(lanes));
            }
        }

        for (; i < filtered.Length; i++)
        {
            int b = filtered[i];
            sum += b < 128 ? b : 256 - b;
        }

        return sum;
    }

    /// <summary>
    /// The Paeth predictor without branches: which of a, b and c is nearest to a + b - c depends
    /// on the image, so a branch on it mispredicts on most photographs. Ties go to a, then b.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PaethPredictor(int a, int b, int c)
    {
        int da = b - c;
        int db = a - c;
        int dc = da + db;
        int pa = (da ^ (da >> 31)) - (da >> 31);
        int pb = (db ^ (db >> 31)) - (db >> 31);
        int pc = (dc ^ (dc >> 31)) - (dc >> 31);

        // b unless pc < pb, then that unless pa is larger than either of the others.
        int bOrC = c + (da & ~((pc - pb) >> 31));
        return a + ((bOrC - a) & (((pb - pa) | (pc - pa)) >> 31));
    }
}
