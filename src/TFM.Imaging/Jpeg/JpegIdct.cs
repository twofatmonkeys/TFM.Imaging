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
    public static void Idct8x8(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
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
    public static void Idct4x4(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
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

    /// <summary>jpeg_idct_2x2: a 2x2 block, for decoding at quarter size.</summary>
    public static void Idct2x2(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output, int stride)
    {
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

    /// <summary>jpeg_idct_1x1: the DC term alone, for decoding at an eighth of the size.</summary>
    public static void Idct1x1(ReadOnlySpan<short> coef, ReadOnlySpan<ushort> quant, Span<byte> output) =>
        output[0] = Limit(Descale(coef[0] * quant[0], 3));
}
