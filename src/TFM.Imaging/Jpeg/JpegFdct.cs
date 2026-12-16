using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// The forward DCT and quantiser of libjpeg as libjpeg-turbo ships it: the accurate integer DCT
/// (jfdctint.c, jpeg_fdct_islow) and quantisation by reciprocal multiplication (jcdctmgr.c,
/// compute_reciprocal and quantize, with 16-bit DCT elements as in libjpeg-turbo's SIMD builds),
/// so the quantised coefficients match libjpeg-turbo's exactly.
/// <para>
/// A block is kept in the order the row pass leaves it in, here called the block's layout: rows
/// as they are, and in each row the columns 0, 4, 2, 6, 1, 3, 5, 7, which is the even half of the
/// transform then the odd half, each a vector of four. The column pass and the quantiser treat
/// every column alike, so only the quantiser's table and the reader of the block need to know the
/// order: <see cref="Divisors"/>, <see cref="ZigzagToLayout"/> and <see cref="LayoutToZigzag"/>.
/// </para>
/// </summary>
internal static class JpegFdct
{
    /// <summary>The length of a quantiser table as <see cref="Divisors"/> writes it: three values per coefficient.</summary>
    public const int DivisorsLength = 3 * 64;

    private const int ConstBits = 13;
    private const int Pass1Bits = 2;

    private const int Fix0298631336 = 2446;
    private const int Fix0390180644 = 3196;
    private const int Fix0541196100 = 4433;
    private const int Fix0765366865 = 6270;
    private const int Fix0899976223 = 7373;
    private const int Fix1175875602 = 9633;
    private const int Fix1501321110 = 12299;
    private const int Fix1847759065 = 15137;
    private const int Fix1961570560 = 16069;
    private const int Fix2053119869 = 16819;
    private const int Fix2562915447 = 20995;
    private const int Fix3072711026 = 25172;

    /// <summary>Where the coefficient at each zigzag position is in a block: <see cref="JpegDecoder.NaturalOrder"/> in the block's layout.</summary>
    public static ReadOnlySpan<byte> ZigzagToLayout =>
    [
        0, 4, 8, 16, 12, 2, 5, 10, 20, 24, 32, 28, 18, 13, 1, 6, 9, 21, 26, 36, 40, 48, 44, 34, 29, 17, 14, 3, 7, 11, 22, 25,
        37, 42, 52, 56, 60, 50, 45, 33, 30, 19, 15, 23, 27, 38, 41, 53, 58, 61, 49, 46, 35, 31, 39, 43, 54, 57, 62, 51, 47, 55, 59, 63
    ];

    /// <summary>The zigzag position of the coefficient at each place in a block: the inverse of <see cref="ZigzagToLayout"/>.</summary>
    public static ReadOnlySpan<byte> LayoutToZigzag =>
    [
        0, 14, 5, 27, 1, 6, 15, 28, 2, 16, 7, 29, 4, 13, 26, 42, 3, 25, 12, 41, 8, 17, 30, 43, 9, 31, 18, 44, 11, 24, 40, 53,
        10, 39, 23, 52, 19, 32, 45, 54, 20, 46, 33, 55, 22, 38, 51, 60, 21, 50, 37, 59, 34, 47, 56, 61, 35, 57, 48, 62, 36, 49, 58, 63
    ];

    // jfdctint.c works in 32 bits (its JLONG is 32 bits wide in libjpeg-turbo's Windows builds):
    // with 8-bit samples every result fits, and a sum that wraps on the way still ends right.
    private static int Descale(int x, int n) => (x + (1 << (n - 1))) >> n;

    /// <summary>
    /// Transforms the 8x8 block of samples at the start of <paramref name="samples"/>, whose rows
    /// are <paramref name="stride"/> apart, and quantises it into <paramref name="output"/> (in
    /// the block's layout) with a table from <see cref="Divisors"/>. Returns which coefficients
    /// are not zero: bit i for place i of the block. <paramref name="work"/> is 64 values of
    /// scratch. <paramref name="vectorised"/> runs both passes and the quantiser in vectors, two
    /// rows or all eight columns in each where 256-bit vectors are fast; the result is
    /// the same either way.
    /// </summary>
    public static ulong ForwardQuantise(ReadOnlySpan<byte> samples, int stride, ReadOnlySpan<uint> divisors, Span<int> work, Span<short> output, bool vectorised) =>
        ForwardQuantise(samples, stride, divisors, work, output, !vectorised ? 1 : Vector256.IsHardwareAccelerated ? 8 : 4);

    /// <summary>As above, with the width of the vectors given as the <paramref name="columns"/> they hold: 1 (scalar), 4 or 8, for tests.</summary>
    internal static ulong ForwardQuantise(ReadOnlySpan<byte> samples, int stride, ReadOnlySpan<uint> divisors, Span<int> work, Span<short> output, int columns)
    {
        if (columns == 1)
        {
            RowsScalar(samples, stride, work);
            return ColumnsQuantiseScalar(work, divisors, output);
        }

        if (columns == 8)
        {
            RowsVector256(samples, stride, work);
            return ColumnsQuantiseVector256(work, divisors, output);
        }

        RowsVector(samples, stride, work);
        return ColumnsQuantiseVector(work, divisors, output);
    }

    /// <summary><see cref="ColumnsQuantiseScalar"/> with all eight columns in a vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ulong ColumnsQuantiseVector256(Span<int> data, ReadOnlySpan<uint> divisors, Span<short> output)
    {
        // The slices check the lengths once; the loads and stores below go unchecked.
        ref int first = ref MemoryMarshal.GetReference(data[..64]);
        ref uint table = ref MemoryMarshal.GetReference(divisors[..DivisorsLength]);
        ref short target = ref MemoryMarshal.GetReference(output[..64]);
        var d0 = Vector256.LoadUnsafe(ref first);
        var d1 = Vector256.LoadUnsafe(ref first, 8);
        var d2 = Vector256.LoadUnsafe(ref first, 16);
        var d3 = Vector256.LoadUnsafe(ref first, 24);
        var d4 = Vector256.LoadUnsafe(ref first, 32);
        var d5 = Vector256.LoadUnsafe(ref first, 40);
        var d6 = Vector256.LoadUnsafe(ref first, 48);
        var d7 = Vector256.LoadUnsafe(ref first, 56);

        var tmp0 = d0 + d7;
        var tmp7 = d0 - d7;
        var tmp1 = d1 + d6;
        var tmp6 = d1 - d6;
        var tmp2 = d2 + d5;
        var tmp5 = d2 - d5;
        var tmp3 = d3 + d4;
        var tmp4 = d3 - d4;

        var tmp10 = tmp0 + tmp3;
        var tmp13 = tmp0 - tmp3;
        var tmp11 = tmp1 + tmp2;
        var tmp12 = tmp1 - tmp2;

        // The rounding term of each descale, added once on the way.
        var roundEven = Vector256.Create(1 << (Pass1Bits - 1));
        var round = Vector256.Create(1 << (ConstBits + Pass1Bits - 1));
        ulong nonZero = Quantise((tmp10 + tmp11 + roundEven) >> Pass1Bits, ref table, 0, ref target);
        nonZero |= Quantise((tmp10 - tmp11 + roundEven) >> Pass1Bits, ref table, 32, ref target);
        var z1 = (tmp12 + tmp13) * Fix0541196100 + round;
        nonZero |= Quantise((z1 + tmp13 * Fix0765366865) >> (ConstBits + Pass1Bits), ref table, 16, ref target);
        nonZero |= Quantise((z1 + tmp12 * -Fix1847759065) >> (ConstBits + Pass1Bits), ref table, 48, ref target);

        var z2 = tmp5 + tmp6;
        var z3 = tmp4 + tmp6;
        var z4 = tmp5 + tmp7;
        z1 = tmp4 + tmp7;
        var z5 = (z3 + z4) * Fix1175875602 + round;
        z1 *= -Fix0899976223;
        z2 *= -Fix2562915447;
        z3 = z3 * -Fix1961570560 + z5;
        z4 = z4 * -Fix0390180644 + z5;

        nonZero |= Quantise((tmp4 * Fix0298631336 + z1 + z3) >> (ConstBits + Pass1Bits), ref table, 56, ref target);
        nonZero |= Quantise((tmp5 * Fix2053119869 + z2 + z4) >> (ConstBits + Pass1Bits), ref table, 40, ref target);
        nonZero |= Quantise((tmp6 * Fix3072711026 + z2 + z3) >> (ConstBits + Pass1Bits), ref table, 24, ref target);
        nonZero |= Quantise((tmp7 * Fix1501321110 + z1 + z4) >> (ConstBits + Pass1Bits), ref table, 8, ref target);
        return nonZero;
    }

    /// <summary>
    /// Quantises the row of eight coefficients at place <paramref name="at"/> of the block into
    /// <paramref name="target"/> (the output) with the divisors at <paramref name="table"/>, and returns its part of
    /// the mask of coefficients that are not zero. Inlined: a call would spill every vector the
    /// column pass holds, which cost more than the pass.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Quantise(Vector256<int> values, ref uint table, int at, ref short target)
    {
        var sign = values >> 31;
        var magnitude = ((values ^ sign) - sign).AsUInt32() + Vector256.LoadUnsafe(ref table, (nuint)(64 + at));
        magnitude = (magnitude * Vector256.LoadUnsafe(ref table, (nuint)at)) >> 16;
        magnitude = (magnitude * Vector256.LoadUnsafe(ref table, (nuint)(128 + at))) >> 16;
        var quantised = (magnitude.AsInt32() ^ sign) - sign;
        Vector128.Narrow(quantised.GetLower(), quantised.GetUpper()).StoreUnsafe(ref target, (nuint)at);
        return (ulong)(~Vector256.Equals(magnitude, Vector256<uint>.Zero).ExtractMostSignificantBits() & 0xFF) << at;
    }

    /// <summary>
    /// Pass 1 of jpeg_fdct_islow, over the rows. The samples are centred on 0 first (sample
    /// minus 128); the results are scaled up by 2^Pass1Bits and stored in the block's layout.
    /// </summary>
    private static void RowsScalar(ReadOnlySpan<byte> samples, int stride, Span<int> data)
    {
        for (int r = 0; r < 8; r++)
        {
            var s = samples.Slice(r * stride, 8);
            var d = data.Slice(r * 8, 8);
            // The centring cancels in the differences and takes 256 off each sum.
            int tmp0 = s[0] + s[7] - 256, tmp7 = s[0] - s[7];
            int tmp1 = s[1] + s[6] - 256, tmp6 = s[1] - s[6];
            int tmp2 = s[2] + s[5] - 256, tmp5 = s[2] - s[5];
            int tmp3 = s[3] + s[4] - 256, tmp4 = s[3] - s[4];

            int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3;
            int tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;

            // Columns 0, 4, 2 and 6.
            d[0] = (tmp10 + tmp11) << Pass1Bits;
            d[1] = (tmp10 - tmp11) << Pass1Bits;
            int z1 = (tmp12 + tmp13) * Fix0541196100;
            d[2] = Descale(z1 + tmp13 * Fix0765366865, ConstBits - Pass1Bits);
            d[3] = Descale(z1 + tmp12 * -Fix1847759065, ConstBits - Pass1Bits);

            int z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            z1 = tmp4 + tmp7;
            int z5 = (z3 + z4) * Fix1175875602;
            z1 *= -Fix0899976223;
            z2 *= -Fix2562915447;
            z3 = z3 * -Fix1961570560 + z5;
            z4 = z4 * -Fix0390180644 + z5;

            // Columns 1, 3, 5 and 7.
            d[4] = Descale(tmp7 * Fix1501321110 + z1 + z4, ConstBits - Pass1Bits);
            d[5] = Descale(tmp6 * Fix3072711026 + z2 + z3, ConstBits - Pass1Bits);
            d[6] = Descale(tmp5 * Fix2053119869 + z2 + z4, ConstBits - Pass1Bits);
            d[7] = Descale(tmp4 * Fix0298631336 + z1 + z3, ConstBits - Pass1Bits);
        }
    }

    /// <summary>
    /// <see cref="RowsScalar"/> with a row's even half in one vector and its odd half in another.
    /// Each output is written as the sum of products it comes to when the shared terms of
    /// jpeg_fdct_islow (z1 to z5) are multiplied out; in 32-bit arithmetic that is the same number.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RowsVector(ReadOnlySpan<byte> samples, int stride, Span<int> data)
    {
        const int round = 1 << (ConstBits - Pass1Bits - 1);
        // The slices check the lengths once; the loads and stores below go unchecked.
        ref int first = ref MemoryMarshal.GetReference(data[..64]);
        for (int r = 0; r < 8; r++)
        {
            var row = Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(samples.Slice(r * stride, 8))).AsByte();
            var left = Vector128.Shuffle(row, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80, 2, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80)).AsInt32();
            var right = Vector128.Shuffle(row, Vector128.Create((byte)7, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80)).AsInt32();

            // tmp0 to tmp3, less the centring, and tmp7 down to tmp4.
            var sums = left + right - Vector128.Create(256);
            var differences = left - right;

            // tmp10, tmp11, tmp13, tmp12.
            var negateUpper = Vector128.Create(0, 0, -1, -1);
            var even = Vector128.Shuffle(sums, Vector128.Create(0, 1, 0, 1))
                + ((Vector128.Shuffle(sums, Vector128.Create(3, 2, 3, 2)) ^ negateUpper) - negateUpper);

            // Columns 0, 4, 2 and 6. The first two are a shift left by Pass1Bits, as a multiply
            // by 2^ConstBits that the descale takes back.
            var evens = ((even * Vector128.Create(1 << ConstBits, -(1 << ConstBits), Fix0541196100 + Fix0765366865, Fix0541196100 - Fix1847759065)
                + Vector128.Shuffle(even, Vector128.Create(1, 0, 3, 2)) * Vector128.Create(1 << ConstBits, 1 << ConstBits, Fix0541196100, Fix0541196100)
                + Vector128.Create(round)) >> (ConstBits - Pass1Bits));

            // Columns 1, 3, 5 and 7, each from tmp7, tmp6, tmp5 and tmp4.
            var odds = ((Vector128.Shuffle(differences, Vector128.Create(0, 0, 0, 0)) * Vector128.Create(
                    Fix1501321110 - Fix0899976223 - Fix0390180644 + Fix1175875602, Fix1175875602, Fix1175875602 - Fix0390180644, Fix1175875602 - Fix0899976223)
                + Vector128.Shuffle(differences, Vector128.Create(1, 1, 1, 1)) * Vector128.Create(
                    Fix1175875602, Fix3072711026 - Fix2562915447 - Fix1961570560 + Fix1175875602, Fix1175875602 - Fix2562915447, Fix1175875602 - Fix1961570560)
                + Vector128.Shuffle(differences, Vector128.Create(2, 2, 2, 2)) * Vector128.Create(
                    Fix1175875602 - Fix0390180644, Fix1175875602 - Fix2562915447, Fix2053119869 - Fix2562915447 - Fix0390180644 + Fix1175875602, Fix1175875602)
                + Vector128.Shuffle(differences, Vector128.Create(3, 3, 3, 3)) * Vector128.Create(
                    Fix1175875602 - Fix0899976223, Fix1175875602 - Fix1961570560, Fix1175875602, Fix0298631336 - Fix0899976223 - Fix1961570560 + Fix1175875602)
                + Vector128.Create(round)) >> (ConstBits - Pass1Bits));

            evens.StoreUnsafe(ref first, (nuint)(r * 8));
            odds.StoreUnsafe(ref first, (nuint)(r * 8 + 4));
        }
    }

    /// <summary><see cref="RowsVector"/> with two rows to a vector: each half of a vector is one row's half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RowsVector256(ReadOnlySpan<byte> samples, int stride, Span<int> data)
    {
        const int round = 1 << (ConstBits - Pass1Bits - 1);
        // The slice checks the length once; the stores below go unchecked.
        ref int first = ref MemoryMarshal.GetReference(data[..64]);
        for (int r = 0; r < 8; r += 2)
        {
            var top = Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(samples.Slice(r * stride, 8))).AsByte();
            var bottom = Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(samples.Slice((r + 1) * stride, 8))).AsByte();
            var left = Vector256.Create(
                Vector128.Shuffle(top, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80, 2, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80)),
                Vector128.Shuffle(bottom, Vector128.Create((byte)0, 0x80, 0x80, 0x80, 1, 0x80, 0x80, 0x80, 2, 0x80, 0x80, 0x80, 3, 0x80, 0x80, 0x80))).AsInt32();
            var right = Vector256.Create(
                Vector128.Shuffle(top, Vector128.Create((byte)7, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80)),
                Vector128.Shuffle(bottom, Vector128.Create((byte)7, 0x80, 0x80, 0x80, 6, 0x80, 0x80, 0x80, 5, 0x80, 0x80, 0x80, 4, 0x80, 0x80, 0x80))).AsInt32();

            var sums = left + right - Vector256.Create(256);
            var differences = left - right;

            var negateUpper = Vector256.Create(0, 0, -1, -1, 0, 0, -1, -1);
            var even = Vector256.Shuffle(sums, Vector256.Create(0, 1, 0, 1, 4, 5, 4, 5))
                + ((Vector256.Shuffle(sums, Vector256.Create(3, 2, 3, 2, 7, 6, 7, 6)) ^ negateUpper) - negateUpper);

            var evens = ((even * Vector256.Create(1 << ConstBits, -(1 << ConstBits), Fix0541196100 + Fix0765366865, Fix0541196100 - Fix1847759065,
                        1 << ConstBits, -(1 << ConstBits), Fix0541196100 + Fix0765366865, Fix0541196100 - Fix1847759065)
                + Vector256.Shuffle(even, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6)) * Vector256.Create(1 << ConstBits, 1 << ConstBits, Fix0541196100, Fix0541196100,
                        1 << ConstBits, 1 << ConstBits, Fix0541196100, Fix0541196100)
                + Vector256.Create(round)) >> (ConstBits - Pass1Bits));

            var odds = ((Vector256.Shuffle(differences, Vector256.Create(0, 0, 0, 0, 4, 4, 4, 4)) * Vector256.Create(
                    Fix1501321110 - Fix0899976223 - Fix0390180644 + Fix1175875602, Fix1175875602, Fix1175875602 - Fix0390180644, Fix1175875602 - Fix0899976223,
                    Fix1501321110 - Fix0899976223 - Fix0390180644 + Fix1175875602, Fix1175875602, Fix1175875602 - Fix0390180644, Fix1175875602 - Fix0899976223)
                + Vector256.Shuffle(differences, Vector256.Create(1, 1, 1, 1, 5, 5, 5, 5)) * Vector256.Create(
                    Fix1175875602, Fix3072711026 - Fix2562915447 - Fix1961570560 + Fix1175875602, Fix1175875602 - Fix2562915447, Fix1175875602 - Fix1961570560,
                    Fix1175875602, Fix3072711026 - Fix2562915447 - Fix1961570560 + Fix1175875602, Fix1175875602 - Fix2562915447, Fix1175875602 - Fix1961570560)
                + Vector256.Shuffle(differences, Vector256.Create(2, 2, 2, 2, 6, 6, 6, 6)) * Vector256.Create(
                    Fix1175875602 - Fix0390180644, Fix1175875602 - Fix2562915447, Fix2053119869 - Fix2562915447 - Fix0390180644 + Fix1175875602, Fix1175875602,
                    Fix1175875602 - Fix0390180644, Fix1175875602 - Fix2562915447, Fix2053119869 - Fix2562915447 - Fix0390180644 + Fix1175875602, Fix1175875602)
                + Vector256.Shuffle(differences, Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7)) * Vector256.Create(
                    Fix1175875602 - Fix0899976223, Fix1175875602 - Fix1961570560, Fix1175875602, Fix0298631336 - Fix0899976223 - Fix1961570560 + Fix1175875602,
                    Fix1175875602 - Fix0899976223, Fix1175875602 - Fix1961570560, Fix1175875602, Fix0298631336 - Fix0899976223 - Fix1961570560 + Fix1175875602)
                + Vector256.Create(round)) >> (ConstBits - Pass1Bits));

            // Each row goes out in one store, as the column pass loads it.
            Vector256.Create(evens.GetLower(), odds.GetLower()).StoreUnsafe(ref first, (nuint)(r * 8));
            Vector256.Create(evens.GetUpper(), odds.GetUpper()).StoreUnsafe(ref first, (nuint)(r * 8 + 8));
        }
    }

    /// <summary>
    /// Pass 2 of jpeg_fdct_islow, over the columns, which removes the Pass1Bits scaling and leaves
    /// the result scaled up by 8, then the quantiser, whose divisors (table value times 8) undo that.
    /// </summary>
    private static ulong ColumnsQuantiseScalar(Span<int> data, ReadOnlySpan<uint> divisors, Span<short> output)
    {
        for (int c = 0; c < 8; c++)
        {
            var d = data.Slice(c, 57);
            int tmp0 = d[0] + d[56], tmp7 = d[0] - d[56];
            int tmp1 = d[8] + d[48], tmp6 = d[8] - d[48];
            int tmp2 = d[16] + d[40], tmp5 = d[16] - d[40];
            int tmp3 = d[24] + d[32], tmp4 = d[24] - d[32];

            int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3;
            int tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;

            d[0] = Descale(tmp10 + tmp11, Pass1Bits);
            d[32] = Descale(tmp10 - tmp11, Pass1Bits);
            int z1 = (tmp12 + tmp13) * Fix0541196100;
            d[16] = Descale(z1 + tmp13 * Fix0765366865, ConstBits + Pass1Bits);
            d[48] = Descale(z1 + tmp12 * -Fix1847759065, ConstBits + Pass1Bits);

            int z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            z1 = tmp4 + tmp7;
            int z5 = (z3 + z4) * Fix1175875602;
            z1 *= -Fix0899976223;
            z2 *= -Fix2562915447;
            z3 = z3 * -Fix1961570560 + z5;
            z4 = z4 * -Fix0390180644 + z5;

            d[56] = Descale(tmp4 * Fix0298631336 + z1 + z3, ConstBits + Pass1Bits);
            d[40] = Descale(tmp5 * Fix2053119869 + z2 + z4, ConstBits + Pass1Bits);
            d[24] = Descale(tmp6 * Fix3072711026 + z2 + z3, ConstBits + Pass1Bits);
            d[8] = Descale(tmp7 * Fix1501321110 + z1 + z4, ConstBits + Pass1Bits);
        }

        var reciprocals = divisors[..64];
        var corrections = divisors.Slice(64, 64);
        var scales = divisors.Slice(128, 64);
        var values = data[..64];
        output = output[..64];
        ulong nonZero = 0;
        for (int i = 0; i < values.Length; i++)
        {
            int value = values[i];
            int sign = value >> 31;
            // The reciprocal and correction are 16-bit unsigned; each product fits 32 bits.
            uint magnitude = (((uint)((value ^ sign) - sign) + corrections[i]) * reciprocals[i] >> 16) * scales[i] >> 16;
            output[i] = (short)(((int)magnitude ^ sign) - sign);
            nonZero |= (magnitude != 0 ? 1UL : 0UL) << i;
        }

        return nonZero;
    }

    /// <summary><see cref="ColumnsQuantiseScalar"/> with four columns in a vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ulong ColumnsQuantiseVector(Span<int> data, ReadOnlySpan<uint> divisors, Span<short> output)
    {
        // The slices check the lengths once; the loads and stores below go unchecked.
        ref int first = ref MemoryMarshal.GetReference(data[..64]);
        ref uint table = ref MemoryMarshal.GetReference(divisors[..DivisorsLength]);
        ref short target = ref MemoryMarshal.GetReference(output[..64]);
        for (int c = 0; c < 8; c += 4)
        {
            var d0 = Vector128.LoadUnsafe(ref first, (nuint)(c));
            var d1 = Vector128.LoadUnsafe(ref first, (nuint)(8 + c));
            var d2 = Vector128.LoadUnsafe(ref first, (nuint)(16 + c));
            var d3 = Vector128.LoadUnsafe(ref first, (nuint)(24 + c));
            var d4 = Vector128.LoadUnsafe(ref first, (nuint)(32 + c));
            var d5 = Vector128.LoadUnsafe(ref first, (nuint)(40 + c));
            var d6 = Vector128.LoadUnsafe(ref first, (nuint)(48 + c));
            var d7 = Vector128.LoadUnsafe(ref first, (nuint)(56 + c));

            var tmp0 = d0 + d7;
            var tmp7 = d0 - d7;
            var tmp1 = d1 + d6;
            var tmp6 = d1 - d6;
            var tmp2 = d2 + d5;
            var tmp5 = d2 - d5;
            var tmp3 = d3 + d4;
            var tmp4 = d3 - d4;

            var tmp10 = tmp0 + tmp3;
            var tmp13 = tmp0 - tmp3;
            var tmp11 = tmp1 + tmp2;
            var tmp12 = tmp1 - tmp2;

            // The rounding term of each descale, added once on the way.
            var roundEven = Vector128.Create(1 << (Pass1Bits - 1));
            var round = Vector128.Create(1 << (ConstBits + Pass1Bits - 1));
            Quantise((tmp10 + tmp11 + roundEven) >> Pass1Bits, ref table, c, ref first);
            Quantise((tmp10 - tmp11 + roundEven) >> Pass1Bits, ref table, 32 + c, ref first);
            var z1 = (tmp12 + tmp13) * Fix0541196100 + round;
            Quantise((z1 + tmp13 * Fix0765366865) >> (ConstBits + Pass1Bits), ref table, 16 + c, ref first);
            Quantise((z1 + tmp12 * -Fix1847759065) >> (ConstBits + Pass1Bits), ref table, 48 + c, ref first);

            var z2 = tmp5 + tmp6;
            var z3 = tmp4 + tmp6;
            var z4 = tmp5 + tmp7;
            z1 = tmp4 + tmp7;
            var z5 = (z3 + z4) * Fix1175875602 + round;
            z1 *= -Fix0899976223;
            z2 *= -Fix2562915447;
            z3 = z3 * -Fix1961570560 + z5;
            z4 = z4 * -Fix0390180644 + z5;

            Quantise((tmp4 * Fix0298631336 + z1 + z3) >> (ConstBits + Pass1Bits), ref table, 56 + c, ref first);
            Quantise((tmp5 * Fix2053119869 + z2 + z4) >> (ConstBits + Pass1Bits), ref table, 40 + c, ref first);
            Quantise((tmp6 * Fix3072711026 + z2 + z3) >> (ConstBits + Pass1Bits), ref table, 24 + c, ref first);
            Quantise((tmp7 * Fix1501321110 + z1 + z4) >> (ConstBits + Pass1Bits), ref table, 8 + c, ref first);
        }

        ulong nonZero = 0;
        for (int r = 0; r < 8; r++)
        {
            var row = Vector128.Narrow(Vector128.LoadUnsafe(ref first, (nuint)(r * 8)), Vector128.LoadUnsafe(ref first, (nuint)(r * 8 + 4)));
            row.StoreUnsafe(ref target, (nuint)(r * 8));
            nonZero |= (ulong)(~Vector128.Equals(row, Vector128<short>.Zero).ExtractMostSignificantBits() & 0xFF) << (r * 8);
        }

        return nonZero;
    }

    /// <summary>Quantises the four coefficients from place <paramref name="at"/> of the block and puts them back there: <paramref name="first"/> is the block, <paramref name="table"/> the divisors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Quantise(Vector128<int> values, ref uint table, int at, ref int first)
    {
        var sign = values >> 31;
        var magnitude = ((values ^ sign) - sign).AsUInt32() + Vector128.LoadUnsafe(ref table, (nuint)(64 + at));
        magnitude = (magnitude * Vector128.LoadUnsafe(ref table, (nuint)(at))) >> 16;
        magnitude = (magnitude * Vector128.LoadUnsafe(ref table, (nuint)(128 + at))) >> 16;
        ((magnitude.AsInt32() ^ sign) - sign).StoreUnsafe(ref first, (nuint)(at));
    }

    /// <summary>
    /// compute_reciprocal for 16-bit DCT elements, for each entry of a quantisation table
    /// (natural order): dividing by a divisor (the table value times 8, the scaling the DCT
    /// leaves) becomes ((x + correction) * reciprocal >> 16) * scale >> 16, rounding as
    /// libjpeg-turbo rounds. <paramref name="divisors"/> takes the 64 reciprocals, then the 64
    /// corrections, then the 64 scales, each in the block's layout. A scale is 2^16 over 2^shift
    /// for libjpeg-turbo's shift, as its SIMD quantisers have it, so that no step shifts each
    /// coefficient by its own count.
    /// </summary>
    public static void Divisors(ReadOnlySpan<byte> table, Span<uint> divisors)
    {
        var natural = JpegDecoder.NaturalOrder;
        var layout = ZigzagToLayout;
        for (int k = 0; k < 64; k++)
        {
            int divisor = table[natural[k]] << 3;
            int b = 31 - int.LeadingZeroCount(divisor);
            int r = 16 + b;
            uint fq = (uint)((1L << r) / divisor);
            uint fr = (uint)((1L << r) % divisor);
            uint c = (uint)divisor / 2;
            if (fr == 0)
            {
                fq >>= 1;
                r--;
            }
            else if (fr <= (uint)divisor / 2)
            {
                c++;
            }
            else
            {
                fq++;
            }

            int at = layout[k];
            divisors[at] = fq & 0xFFFF;
            divisors[64 + at] = c & 0xFFFF;
            divisors[128 + at] = 1u << (32 - r);
        }
    }
}
