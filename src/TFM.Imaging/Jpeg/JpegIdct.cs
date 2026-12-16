using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Inverse DCTs ported from the Independent JPEG Group's libjpeg as libjpeg-turbo ships it: the
/// accurate integer 8x8 (jidctint.c, jpeg_idct_islow) and the reduced-size 4x4, 2x2 and 1x1
/// (jidctred.c), with the same fixed-point constants, rounding and output range table, so the
/// samples match libjpeg-turbo's exactly. libjpeg-turbo's SIMD versions are bit-exact with these.
/// </summary>
/// <remarks>
/// Coefficients are in natural (row-major) order, not yet dequantised; <c>quant</c> holds the
/// quantisation table in the same order.
/// </remarks>
internal static class JpegIdct
{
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

    private const int Fix0211164243 = 1730;
    private const int Fix0509795579 = 4176;
    private const int Fix0601344887 = 4926;
    private const int Fix0720959822 = 5906;
    private const int Fix0850430095 = 6967;
    private const int Fix1061594337 = 8697;
    private const int Fix1272758580 = 10426;
    private const int Fix1451774981 = 11893;
    private const int Fix2172734803 = 17799;
    private const int Fix3624509785 = 29692;

    /// <summary>
    /// libjpeg's post-IDCT range limit (jdmaster.c, prepare_range_limit_table), indexed by the
    /// IDCT output masked to 10 bits: the output plus 128, clamped to 0 to 255, for outputs
    /// within -384 to 511; wildly out of range outputs from corrupt data wrap as libjpeg's do.
    /// </summary>
    private static readonly byte[] RangeLimit = BuildRangeLimit();

    private static byte[] BuildRangeLimit()
    {
        var table = new byte[1024];
        for (int i = 0; i < 1024; i++)
        {
            table[i] = i switch
            {
                < 128 => (byte)(i + 128),
                < 512 => 255,
                < 896 => 0,
                _ => (byte)(i - 896)
            };
        }

        return table;
    }

    private static int Descale(long x, int n) => (int)((x + (1L << (n - 1))) >> n);

    private static byte Limit(int x) => RangeLimit[x & 1023];

    /// <summary>The accurate 8x8 IDCT into an 8x8 block of <paramref name="output"/> rows <paramref name="stride"/> apart.</summary>
    public static void Idct8x8(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride) =>
        Idct8x8(coef, quant, output, stride, Vector256.IsHardwareAccelerated);

    /// <summary>
    /// As above, with the vector path switched off when <paramref name="vectorised"/> is false,
    /// for tests. The vector path takes the blocks whose arithmetic fits 32 bits, which is every
    /// block of a sound file, and leaves the rest to the scalar code.
    /// </summary>
    internal static void Idct8x8(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride, bool vectorised)
    {
        if (vectorised && Idct8x8Vector(coef, quant, output, stride))
            return;

        Span<int> ws = stackalloc int[64];

        // Pass 1: columns from the coefficients into the work array, scaled up by 2^Pass1Bits.
        for (int c = 0; c < 8; c++)
        {
            if (coef[8 + c] == 0 && coef[16 + c] == 0 && coef[24 + c] == 0 && coef[32 + c] == 0 &&
                coef[40 + c] == 0 && coef[48 + c] == 0 && coef[56 + c] == 0)
            {
                int dc = coef[c] * quant[c] << Pass1Bits;
                for (int r = 0; r < 64; r += 8)
                    ws[r + c] = dc;
                continue;
            }

            long z2 = coef[16 + c] * quant[16 + c];
            long z3 = coef[48 + c] * quant[48 + c];
            long z1 = (z2 + z3) * Fix0541196100;
            long tmp2 = z1 + z3 * -Fix1847759065;
            long tmp3 = z1 + z2 * Fix0765366865;

            z2 = coef[c] * quant[c];
            z3 = coef[32 + c] * quant[32 + c];
            long tmp0 = (z2 + z3) << ConstBits;
            long tmp1 = (z2 - z3) << ConstBits;

            long tmp10 = tmp0 + tmp3;
            long tmp13 = tmp0 - tmp3;
            long tmp11 = tmp1 + tmp2;
            long tmp12 = tmp1 - tmp2;

            tmp0 = coef[56 + c] * quant[56 + c];
            tmp1 = coef[40 + c] * quant[40 + c];
            tmp2 = coef[24 + c] * quant[24 + c];
            tmp3 = coef[8 + c] * quant[8 + c];
            Odd(ref tmp0, ref tmp1, ref tmp2, ref tmp3);

            const int shift = ConstBits - Pass1Bits;
            ws[c] = Descale(tmp10 + tmp3, shift);
            ws[56 + c] = Descale(tmp10 - tmp3, shift);
            ws[8 + c] = Descale(tmp11 + tmp2, shift);
            ws[48 + c] = Descale(tmp11 - tmp2, shift);
            ws[16 + c] = Descale(tmp12 + tmp1, shift);
            ws[40 + c] = Descale(tmp12 - tmp1, shift);
            ws[24 + c] = Descale(tmp13 + tmp0, shift);
            ws[32 + c] = Descale(tmp13 - tmp0, shift);
        }

        // Pass 2: rows from the work array into samples, descaled by 2^(Pass1Bits + 3) more.
        for (int r = 0; r < 8; r++)
        {
            var w = ws.Slice(r * 8, 8);
            var o = output.Slice(r * stride, 8);
            if (w[1] == 0 && w[2] == 0 && w[3] == 0 && w[4] == 0 && w[5] == 0 && w[6] == 0 && w[7] == 0)
            {
                o.Fill(Limit(Descale(w[0], Pass1Bits + 3)));
                continue;
            }

            long z2 = w[2];
            long z3 = w[6];
            long z1 = (z2 + z3) * Fix0541196100;
            long tmp2 = z1 + z3 * -Fix1847759065;
            long tmp3 = z1 + z2 * Fix0765366865;

            long tmp0 = ((long)w[0] + w[4]) << ConstBits;
            long tmp1 = ((long)w[0] - w[4]) << ConstBits;

            long tmp10 = tmp0 + tmp3;
            long tmp13 = tmp0 - tmp3;
            long tmp11 = tmp1 + tmp2;
            long tmp12 = tmp1 - tmp2;

            tmp0 = w[7];
            tmp1 = w[5];
            tmp2 = w[3];
            tmp3 = w[1];
            Odd(ref tmp0, ref tmp1, ref tmp2, ref tmp3);

            const int shift = ConstBits + Pass1Bits + 3;
            o[0] = Limit(Descale(tmp10 + tmp3, shift));
            o[7] = Limit(Descale(tmp10 - tmp3, shift));
            o[1] = Limit(Descale(tmp11 + tmp2, shift));
            o[6] = Limit(Descale(tmp11 - tmp2, shift));
            o[2] = Limit(Descale(tmp12 + tmp1, shift));
            o[5] = Limit(Descale(tmp12 - tmp1, shift));
            o[3] = Limit(Descale(tmp13 + tmp0, shift));
            o[4] = Limit(Descale(tmp13 - tmp0, shift));
        }
    }

    /// <summary>The largest dequantised coefficient the vector IDCT takes: its column pass then fits 32 bits.</summary>
    private const int VectorLimit = 1 << 14;

    /// <summary>
    /// The 8x8 IDCT with a row of the block in each Vector256 of 32-bit lanes. Returns false,
    /// having written nothing, when a dequantised coefficient is too large for 32-bit arithmetic
    /// to match the scalar code's 64 bits.
    /// </summary>
    /// <remarks>
    /// The column pass is lane arithmetic on the eight rows. With every coefficient within
    /// <see cref="VectorLimit"/> none of its sums leaves 32 bits (the largest is under 104,000
    /// times a coefficient), so its results are the scalar code's. The row pass needs only bits
    /// 18 to 27 of each sum, for the 10-bit index of libjpeg's range limit table, and those are
    /// the same in 32-bit arithmetic that wraps. The table itself is the index taken as a signed
    /// 10-bit number plus 128, held to a byte.
    /// </remarks>
    private static bool Idct8x8Vector(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
        // The slices check the lengths once; the loads and stores below go unchecked.
        ref short c = ref MemoryMarshal.GetReference(coef[..64]);
        ref ushort q = ref MemoryMarshal.GetReference(quant[..64]);
        output = output[..(7 * stride + 8)];

        var c0 = Vector128.LoadUnsafe(ref c);
        var c1 = Vector128.LoadUnsafe(ref c, 8);
        var c2 = Vector128.LoadUnsafe(ref c, 16);
        var c3 = Vector128.LoadUnsafe(ref c, 24);
        var c4 = Vector128.LoadUnsafe(ref c, 32);
        var c5 = Vector128.LoadUnsafe(ref c, 40);
        var c6 = Vector128.LoadUnsafe(ref c, 48);
        var c7 = Vector128.LoadUnsafe(ref c, 56);

        // Only a DC term, as in every flat part of a picture: one value for the whole block.
        var ac = c1 | c2 | c3 | c4 | c5 | c6 | c7 | c0.WithElement(0, (short)0);
        if (ac == Vector128<short>.Zero)
        {
            int dc = coef[0] * quant[0] << Pass1Bits;
            ulong eight = Limit(Descale(dc, Pass1Bits + 3)) * 0x0101010101010101ul;
            for (int r = 0; r < 8; r++)
                MemoryMarshal.Write(output.Slice(r * stride, 8), eight);
            return true;
        }

        var v0 = Dequantise(c0, ref q, 0);
        var v1 = Dequantise(c1, ref q, 8);
        var v2 = Dequantise(c2, ref q, 16);
        var v3 = Dequantise(c3, ref q, 24);
        var v4 = Dequantise(c4, ref q, 32);
        var v5 = Dequantise(c5, ref q, 40);
        var v6 = Dequantise(c6, ref q, 48);
        var v7 = Dequantise(c7, ref q, 56);

        if ((Outside(v0) | Outside(v1) | Outside(v2) | Outside(v3) | Outside(v4) | Outside(v5) | Outside(v6) | Outside(v7)) != Vector256<uint>.Zero)
            return false;

        // Pass 1: the columns, a lane each.
        Pass(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, ConstBits - Pass1Bits);

        // Turn the rows of the work array into its columns, so that pass 2 is lane arithmetic too.
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Pass(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7, ConstBits + Pass1Bits + 3);

        // Each vector is now a column of samples with a lane per row: four columns pack into the
        // four bytes of a 32-bit lane, and the two halves of a row into 64 bits.
        var left = Sample(v0) | Sample(v1) << 8 | Sample(v2) << 16 | Sample(v3) << 24;
        var right = Sample(v4) | Sample(v5) << 8 | Sample(v6) << 16 | Sample(v7) << 24;
        var top = Vector256.WidenLower(left.AsUInt32()) | Vector256.WidenLower(right.AsUInt32()) << 32;
        var bottom = Vector256.WidenUpper(left.AsUInt32()) | Vector256.WidenUpper(right.AsUInt32()) << 32;
        MemoryMarshal.Write(output, top.GetElement(0));
        MemoryMarshal.Write(output[stride..], top.GetElement(1));
        MemoryMarshal.Write(output[(2 * stride)..], top.GetElement(2));
        MemoryMarshal.Write(output[(3 * stride)..], top.GetElement(3));
        MemoryMarshal.Write(output[(4 * stride)..], bottom.GetElement(0));
        MemoryMarshal.Write(output[(5 * stride)..], bottom.GetElement(1));
        MemoryMarshal.Write(output[(6 * stride)..], bottom.GetElement(2));
        MemoryMarshal.Write(output[(7 * stride)..], bottom.GetElement(3));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Dequantise(Vector128<short> row, ref ushort quant, nuint at) =>
        Vector256.WidenLower(row.ToVector256Unsafe()) * Vector256.WidenLower(Vector128.LoadUnsafe(ref quant, at).ToVector256Unsafe()).AsInt32();

    /// <summary>libjpeg's range limit of a descaled sample: its low 10 bits as a signed number, plus 128, held to a byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Sample(Vector256<int> v) =>
        Vector256.Min(Vector256.Max(((v << 22) >> 22) + Vector256.Create(128), Vector256<int>.Zero), Vector256.Create(255));

    /// <summary>
    /// One pass of jpeg_idct_islow over eight vectors, inputs 0 to 7 in and outputs 0 to 7 out,
    /// descaled by <paramref name="shift"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3,
        ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7, int shift)
    {
        var z1 = (v2 + v6) * Fix0541196100;
        var tmp2 = z1 + v6 * -Fix1847759065;
        var tmp3 = z1 + v2 * Fix0765366865;

        // The rounding of the descale goes in with the even part, which every output takes once.
        var tmp0 = ((v0 + v4) << ConstBits) + Vector256.Create(1 << (shift - 1));
        var tmp1 = ((v0 - v4) << ConstBits) + Vector256.Create(1 << (shift - 1));

        var tmp10 = tmp0 + tmp3;
        var tmp13 = tmp0 - tmp3;
        var tmp11 = tmp1 + tmp2;
        var tmp12 = tmp1 - tmp2;

        // The odd part: inputs 7, 5, 3 and 1.
        var o0 = v7;
        var o1 = v5;
        var o2 = v3;
        var o3 = v1;
        z1 = o0 + o3;
        var z2 = o1 + o2;
        var z3 = o0 + o2;
        var z4 = o1 + o3;
        var z5 = (z3 + z4) * Fix1175875602;
        z1 *= -Fix0899976223;
        z2 *= -Fix2562915447;
        z3 = z3 * -Fix1961570560 + z5;
        z4 = z4 * -Fix0390180644 + z5;
        o0 = o0 * Fix0298631336 + z1 + z3;
        o1 = o1 * Fix2053119869 + z2 + z4;
        o2 = o2 * Fix3072711026 + z2 + z3;
        o3 = o3 * Fix1501321110 + z1 + z4;

        v0 = (tmp10 + o3) >> shift;
        v7 = (tmp10 - o3) >> shift;
        v1 = (tmp11 + o2) >> shift;
        v6 = (tmp11 - o2) >> shift;
        v2 = (tmp12 + o1) >> shift;
        v5 = (tmp12 - o1) >> shift;
        v3 = (tmp13 + o0) >> shift;
        v4 = (tmp13 - o0) >> shift;
    }

    /// <summary>
    /// Turns eight vectors of eight into the eight vectors of their lanes, with masks, shifts and
    /// single-vector shuffles: the vector API has no two-source shuffle.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3,
        ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {
        // Pairs of lanes: the even lanes of two vectors side by side, and the odd.
        Pairs(v0, v1, out var even01, out var odd01);
        Pairs(v2, v3, out var even23, out var odd23);
        Pairs(v4, v5, out var even45, out var odd45);
        Pairs(v6, v7, out var even67, out var odd67);

        // Fours: lanes 0 and 4 of four vectors, then 2 and 6; and from the odd pairs 1 and 5, 3 and 7.
        Fours(even01, even23, out var a04, out var a26);
        Fours(odd01, odd23, out var a15, out var a37);
        Fours(even45, even67, out var b04, out var b26);
        Fours(odd45, odd67, out var b15, out var b37);

        v0 = Vector256.Create(a04.GetLower(), b04.GetLower()).AsInt32();
        v1 = Vector256.Create(a15.GetLower(), b15.GetLower()).AsInt32();
        v2 = Vector256.Create(a26.GetLower(), b26.GetLower()).AsInt32();
        v3 = Vector256.Create(a37.GetLower(), b37.GetLower()).AsInt32();
        v4 = Vector256.Create(a04.GetUpper(), b04.GetUpper()).AsInt32();
        v5 = Vector256.Create(a15.GetUpper(), b15.GetUpper()).AsInt32();
        v6 = Vector256.Create(a26.GetUpper(), b26.GetUpper()).AsInt32();
        v7 = Vector256.Create(a37.GetUpper(), b37.GetUpper()).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pairs(Vector256<int> a, Vector256<int> b, out Vector256<ulong> even, out Vector256<ulong> odd)
    {
        var low = Vector256.Create(0x00000000FFFFFFFFul);
        even = (a.AsUInt64() & low) | (b.AsUInt64() << 32);
        odd = (a.AsUInt64() >> 32) | (b.AsUInt64() & ~low);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fours(Vector256<ulong> a, Vector256<ulong> b, out Vector256<ulong> first, out Vector256<ulong> second)
    {
        // a and b each hold pairs for lanes 0, 2, 4, 6 (or 1, 3, 5, 7) in their four elements.
        var takeA = Vector256.Create(ulong.MaxValue, 0, ulong.MaxValue, 0);
        first = Vector256.ConditionalSelect(takeA, a, Vector256.Shuffle(b, Vector256.Create(0ul, 0, 2, 2)));
        second = Vector256.ConditionalSelect(takeA, Vector256.Shuffle(a, Vector256.Create(1ul, 1, 3, 3)), b);
    }

    /// <summary>The odd part of jpeg_idct_islow: inputs 7, 5, 3, 1 in, outputs tmp0 to tmp3 out.</summary>
    private static void Odd(ref long tmp0, ref long tmp1, ref long tmp2, ref long tmp3)
    {
        long z1 = tmp0 + tmp3;
        long z2 = tmp1 + tmp2;
        long z3 = tmp0 + tmp2;
        long z4 = tmp1 + tmp3;
        long z5 = (z3 + z4) * Fix1175875602;

        tmp0 *= Fix0298631336;
        tmp1 *= Fix2053119869;
        tmp2 *= Fix3072711026;
        tmp3 *= Fix1501321110;
        z1 *= -Fix0899976223;
        z2 *= -Fix2562915447;
        z3 *= -Fix1961570560;
        z4 *= -Fix0390180644;

        z3 += z5;
        z4 += z5;

        tmp0 += z1 + z3;
        tmp1 += z2 + z4;
        tmp2 += z2 + z3;
        tmp3 += z1 + z4;
    }

    /// <summary>jpeg_idct_4x4: a 4x4 block from the same 8x8 coefficients, for decoding at half size.</summary>
    public static void Idct4x4(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride) =>
        Idct4x4(coef, quant, output, stride, Vector256.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void Idct4x4(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride, bool vectorised)
    {
        if (vectorised && Idct4x4Vector(coef, quant, output, stride))
            return;

        Span<int> ws = stackalloc int[32];

        for (int c = 0; c < 8; c++)
        {
            // Column 4 is not used by the second pass.
            if (c == 4)
                continue;

            if (coef[8 + c] == 0 && coef[16 + c] == 0 && coef[24 + c] == 0 &&
                coef[40 + c] == 0 && coef[48 + c] == 0 && coef[56 + c] == 0)
            {
                int dc = coef[c] * quant[c] << Pass1Bits;
                ws[c] = ws[8 + c] = ws[16 + c] = ws[24 + c] = dc;
                continue;
            }

            long tmp0 = (long)(coef[c] * quant[c]) << (ConstBits + 1);
            long tmp2 = (long)(coef[16 + c] * quant[16 + c]) * Fix1847759065 + (long)(coef[48 + c] * quant[48 + c]) * -Fix0765366865;
            long tmp10 = tmp0 + tmp2;
            long tmp12 = tmp0 - tmp2;

            Odd4((long)(coef[56 + c] * quant[56 + c]), (long)(coef[40 + c] * quant[40 + c]),
                (long)(coef[24 + c] * quant[24 + c]), (long)(coef[8 + c] * quant[8 + c]), out tmp0, out tmp2);

            const int shift = ConstBits - Pass1Bits + 1;
            ws[c] = Descale(tmp10 + tmp2, shift);
            ws[24 + c] = Descale(tmp10 - tmp2, shift);
            ws[8 + c] = Descale(tmp12 + tmp0, shift);
            ws[16 + c] = Descale(tmp12 - tmp0, shift);
        }

        for (int r = 0; r < 4; r++)
        {
            var w = ws.Slice(r * 8, 8);
            var o = output.Slice(r * stride, 4);
            if (w[1] == 0 && w[2] == 0 && w[3] == 0 && w[5] == 0 && w[6] == 0 && w[7] == 0)
            {
                o.Fill(Limit(Descale(w[0], Pass1Bits + 3)));
                continue;
            }

            long tmp0 = (long)w[0] << (ConstBits + 1);
            long tmp2 = (long)w[2] * Fix1847759065 + (long)w[6] * -Fix0765366865;
            long tmp10 = tmp0 + tmp2;
            long tmp12 = tmp0 - tmp2;

            Odd4(w[7], w[5], w[3], w[1], out tmp0, out tmp2);

            const int shift = ConstBits + Pass1Bits + 3 + 1;
            o[0] = Limit(Descale(tmp10 + tmp2, shift));
            o[3] = Limit(Descale(tmp10 - tmp2, shift));
            o[1] = Limit(Descale(tmp12 + tmp0, shift));
            o[2] = Limit(Descale(tmp12 - tmp0, shift));
        }
    }

    private static void Odd4(long z1, long z2, long z3, long z4, out long tmp0, out long tmp2)
    {
        tmp0 = z1 * -Fix0211164243 + z2 * Fix1451774981 + z3 * -Fix2172734803 + z4 * Fix1061594337;
        tmp2 = z1 * -Fix0509795579 + z2 * -Fix0601344887 + z3 * Fix0899976223 + z4 * Fix2562915447;
    }

    /// <summary>
    /// The 4x4 IDCT in 32-bit lanes, on the terms of <see cref="Idct8x8Vector"/>: false, with
    /// nothing written, when a coefficient it uses is beyond <see cref="VectorLimit"/>.
    /// </summary>
    /// <remarks>
    /// The scalar code's shortcuts for a column or a row with only its first term give what its
    /// full arithmetic gives, so this does the full arithmetic everywhere. The column sums stay
    /// under 79,000 times a coefficient, within 32 bits; the row pass needs bits 19 to 28 of
    /// each sum. Row 4 and column 4 of the coefficients are not used.
    /// </remarks>
    private static bool Idct4x4Vector(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
        ref short c = ref MemoryMarshal.GetReference(coef[..64]);
        ref ushort q = ref MemoryMarshal.GetReference(quant[..64]);
        output = output[..(3 * stride + 4)];

        var c0 = Vector128.LoadUnsafe(ref c);
        var c1 = Vector128.LoadUnsafe(ref c, 8);
        var c2 = Vector128.LoadUnsafe(ref c, 16);
        var c3 = Vector128.LoadUnsafe(ref c, 24);
        var c5 = Vector128.LoadUnsafe(ref c, 40);
        var c6 = Vector128.LoadUnsafe(ref c, 48);
        var c7 = Vector128.LoadUnsafe(ref c, 56);

        // Only a DC term: one value for the whole block.
        var ac = c1 | c2 | c3 | c5 | c6 | c7 | c0.WithElement(0, (short)0);
        if (ac == Vector128<short>.Zero)
        {
            int dc = coef[0] * quant[0] << Pass1Bits;
            uint four = Limit(Descale(dc, Pass1Bits + 3)) * 0x01010101u;
            for (int r = 0; r < 4; r++)
                MemoryMarshal.Write(output.Slice(r * stride, 4), four);
            return true;
        }

        var v0 = Dequantise(c0, ref q, 0);
        var v1 = Dequantise(c1, ref q, 8);
        var v2 = Dequantise(c2, ref q, 16);
        var v3 = Dequantise(c3, ref q, 24);
        var v5 = Dequantise(c5, ref q, 40);
        var v6 = Dequantise(c6, ref q, 48);
        var v7 = Dequantise(c7, ref q, 56);
        if ((Outside(v0) | Outside(v1) | Outside(v2) | Outside(v3) | Outside(v5) | Outside(v6) | Outside(v7)) != Vector256<uint>.Zero)
            return false;

        // Pass 1: the columns, a lane each, to four rows of the work array.
        Pass4(v0, v1, v2, v3, v5, v6, v7, ConstBits - Pass1Bits + 1, out var w0, out var w1, out var w2, out var w3);

        // The four rows turned into their columns, four lanes used in each, so that pass 2 is
        // lane arithmetic too.
        Vector256<int> w4 = Vector256<int>.Zero, w5 = Vector256<int>.Zero, w6 = Vector256<int>.Zero, w7 = Vector256<int>.Zero;
        Transpose(ref w0, ref w1, ref w2, ref w3, ref w4, ref w5, ref w6, ref w7);
        Pass4(w0, w1, w2, w3, w5, w6, w7, ConstBits + Pass1Bits + 3 + 1, out var p0, out var p1, out var p2, out var p3);

        // Each vector is a column of samples with a lane per row: the four pack into a lane's bytes.
        var rows = (Sample(p0) | Sample(p1) << 8 | Sample(p2) << 16 | Sample(p3) << 24).AsUInt32();
        MemoryMarshal.Write(output, rows.GetElement(0));
        MemoryMarshal.Write(output[stride..], rows.GetElement(1));
        MemoryMarshal.Write(output[(2 * stride)..], rows.GetElement(2));
        MemoryMarshal.Write(output[(3 * stride)..], rows.GetElement(3));
        return true;
    }

    /// <summary>All ones in the lanes whose coefficient is beyond <see cref="VectorLimit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Outside(Vector256<int> v) =>
        Vector256.GreaterThan((v + Vector256.Create(VectorLimit)).AsUInt32(), Vector256.Create((uint)(2 * VectorLimit)));

    /// <summary>One pass of jpeg_idct_4x4 over seven vectors (input 4 is not used), descaled by <paramref name="shift"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4(Vector256<int> v0, Vector256<int> v1, Vector256<int> v2, Vector256<int> v3, Vector256<int> v5, Vector256<int> v6, Vector256<int> v7,
        int shift, out Vector256<int> w0, out Vector256<int> w1, out Vector256<int> w2, out Vector256<int> w3)
    {
        var tmp0 = (v0 << (ConstBits + 1)) + Vector256.Create(1 << (shift - 1));
        var tmp2 = v2 * Fix1847759065 + v6 * -Fix0765366865;
        var tmp10 = tmp0 + tmp2;
        var tmp12 = tmp0 - tmp2;

        var odd0 = v7 * -Fix0211164243 + v5 * Fix1451774981 + v3 * -Fix2172734803 + v1 * Fix1061594337;
        var odd2 = v7 * -Fix0509795579 + v5 * -Fix0601344887 + v3 * Fix0899976223 + v1 * Fix2562915447;

        w0 = (tmp10 + odd2) >> shift;
        w3 = (tmp10 - odd2) >> shift;
        w1 = (tmp12 + odd0) >> shift;
        w2 = (tmp12 - odd0) >> shift;
    }

    /// <summary>jpeg_idct_2x2: a 2x2 block, for decoding at quarter size.</summary>
    public static void Idct2x2(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride) =>
        Idct2x2(coef, quant, output, stride, Vector256.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void Idct2x2(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride, bool vectorised)
    {
        if (vectorised && Idct2x2Vector(coef, quant, output, stride))
            return;

        Span<int> ws = stackalloc int[16];

        for (int c = 0; c < 8; c++)
        {
            // Columns 2, 4 and 6 are not used by the second pass.
            if (c is 2 or 4 or 6)
                continue;

            if (coef[8 + c] == 0 && coef[24 + c] == 0 && coef[40 + c] == 0 && coef[56 + c] == 0)
            {
                int dc = coef[c] * quant[c] << Pass1Bits;
                ws[c] = ws[8 + c] = dc;
                continue;
            }

            long tmp10 = (long)(coef[c] * quant[c]) << (ConstBits + 2);
            long tmp0 = Odd2(coef[56 + c] * quant[56 + c], coef[40 + c] * quant[40 + c],
                coef[24 + c] * quant[24 + c], coef[8 + c] * quant[8 + c]);

            const int shift = ConstBits - Pass1Bits + 2;
            ws[c] = Descale(tmp10 + tmp0, shift);
            ws[8 + c] = Descale(tmp10 - tmp0, shift);
        }

        for (int r = 0; r < 2; r++)
        {
            var w = ws.Slice(r * 8, 8);
            var o = output.Slice(r * stride, 2);
            if (w[1] == 0 && w[3] == 0 && w[5] == 0 && w[7] == 0)
            {
                o.Fill(Limit(Descale(w[0], Pass1Bits + 3)));
                continue;
            }

            long tmp10 = (long)w[0] << (ConstBits + 2);
            long tmp0 = Odd2(w[7], w[5], w[3], w[1]);

            const int shift = ConstBits + Pass1Bits + 3 + 2;
            o[0] = Limit(Descale(tmp10 + tmp0, shift));
            o[1] = Limit(Descale(tmp10 - tmp0, shift));
        }
    }

    private static long Odd2(long z7, long z5, long z3, long z1) =>
        z7 * -Fix0720959822 + z5 * Fix0850430095 + z3 * -Fix1272758580 + z1 * Fix3624509785;

    /// <summary>
    /// The 2x2 IDCT in 32-bit lanes, on the terms of <see cref="Idct4x4Vector"/>. Its column sums
    /// stay under 86,000 times a coefficient; its row pass needs bits 20 to 29 of each sum. Only
    /// rows and columns 0, 1, 3, 5 and 7 of the coefficients are used.
    /// </summary>
    private static bool Idct2x2Vector(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
        ref short c = ref MemoryMarshal.GetReference(coef[..64]);
        ref ushort q = ref MemoryMarshal.GetReference(quant[..64]);
        output = output[..(stride + 2)];

        var c0 = Vector128.LoadUnsafe(ref c);
        var c1 = Vector128.LoadUnsafe(ref c, 8);
        var c3 = Vector128.LoadUnsafe(ref c, 24);
        var c5 = Vector128.LoadUnsafe(ref c, 40);
        var c7 = Vector128.LoadUnsafe(ref c, 56);

        var ac = c1 | c3 | c5 | c7 | c0.WithElement(0, (short)0);
        if (ac == Vector128<short>.Zero)
        {
            int dc = coef[0] * quant[0] << Pass1Bits;
            byte level = Limit(Descale(dc, Pass1Bits + 3));
            output[0] = output[1] = output[stride] = output[stride + 1] = level;
            return true;
        }

        var v0 = Dequantise(c0, ref q, 0);
        var v1 = Dequantise(c1, ref q, 8);
        var v3 = Dequantise(c3, ref q, 24);
        var v5 = Dequantise(c5, ref q, 40);
        var v7 = Dequantise(c7, ref q, 56);
        if ((Outside(v0) | Outside(v1) | Outside(v3) | Outside(v5) | Outside(v7)) != Vector256<uint>.Zero)
            return false;

        // Pass 1: the columns, a lane each, to the two rows of the work array.
        const int shift = ConstBits - Pass1Bits + 2;
        var tmp10 = (v0 << (ConstBits + 2)) + Vector256.Create(1 << (shift - 1));
        var odd = v7 * -Fix0720959822 + v5 * Fix0850430095 + v3 * -Fix1272758580 + v1 * Fix3624509785;
        Row2((tmp10 + odd) >> shift, output);
        Row2((tmp10 - odd) >> shift, output[stride..]);
        return true;
    }

    /// <summary>Pass 2 of the 2x2 IDCT for one row of the work array: its odd part is one sum over the lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row2(Vector256<int> w, Span<byte> output)
    {
        const int shift = ConstBits + Pass1Bits + 3 + 2;
        int tmp10 = (w.ToScalar() << (ConstBits + 2)) + (1 << (shift - 1));
        int odd = Vector256.Sum(w * Vector256.Create(0, Fix3624509785, 0, -Fix1272758580, 0, Fix0850430095, 0, -Fix0720959822));
        output[1] = Limit((tmp10 - odd) >> shift);
        output[0] = Limit((tmp10 + odd) >> shift);
    }

    /// <summary>jpeg_idct_1x1: the DC term alone, for decoding at an eighth of the size.</summary>
    public static void Idct1x1(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output) =>
        output[0] = Limit(Descale(coef[0] * quant[0], 3));
}
