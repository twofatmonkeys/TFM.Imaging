namespace TFM.Imaging.Jpeg;

/// <summary>
/// The forward DCT and quantiser of libjpeg as libjpeg-turbo ships it: the accurate integer DCT
/// (jfdctint.c, jpeg_fdct_islow) and quantisation by reciprocal multiplication (jcdctmgr.c,
/// compute_reciprocal and quantize, with 16-bit DCT elements as in libjpeg-turbo's SIMD builds),
/// so the quantised coefficients match libjpeg-turbo's exactly.
/// </summary>
internal static class JpegFdct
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

    private static int Descale(long x, int n) => (int)((x + (1L << (n - 1))) >> n);

    /// <summary>
    /// Transforms an 8x8 block of samples already centred on 0 (sample minus 128), in place. The
    /// result is scaled up by 8, which the quantiser's divisors (table value times 8) undo.
    /// </summary>
    public static void Forward(Span<int> data)
    {
        // Pass 1: rows. Results are scaled up by 2^Pass1Bits.
        for (int r = 0; r < 64; r += 8)
        {
            var d = data.Slice(r, 8);
            long tmp0 = d[0] + d[7], tmp7 = d[0] - d[7];
            long tmp1 = d[1] + d[6], tmp6 = d[1] - d[6];
            long tmp2 = d[2] + d[5], tmp5 = d[2] - d[5];
            long tmp3 = d[3] + d[4], tmp4 = d[3] - d[4];

            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3;
            long tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;

            d[0] = (int)((tmp10 + tmp11) << Pass1Bits);
            d[4] = (int)((tmp10 - tmp11) << Pass1Bits);
            long z1 = (tmp12 + tmp13) * Fix0541196100;
            d[2] = Descale(z1 + tmp13 * Fix0765366865, ConstBits - Pass1Bits);
            d[6] = Descale(z1 + tmp12 * -Fix1847759065, ConstBits - Pass1Bits);

            Odd(tmp4, tmp5, tmp6, tmp7, out long o7, out long o5, out long o3, out long o1);
            d[7] = Descale(o7, ConstBits - Pass1Bits);
            d[5] = Descale(o5, ConstBits - Pass1Bits);
            d[3] = Descale(o3, ConstBits - Pass1Bits);
            d[1] = Descale(o1, ConstBits - Pass1Bits);
        }

        // Pass 2: columns. Removes the Pass1Bits scaling, leaving the result scaled by 8.
        for (int c = 0; c < 8; c++)
        {
            long tmp0 = data[c] + data[56 + c], tmp7 = data[c] - data[56 + c];
            long tmp1 = data[8 + c] + data[48 + c], tmp6 = data[8 + c] - data[48 + c];
            long tmp2 = data[16 + c] + data[40 + c], tmp5 = data[16 + c] - data[40 + c];
            long tmp3 = data[24 + c] + data[32 + c], tmp4 = data[24 + c] - data[32 + c];

            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3;
            long tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;

            data[c] = Descale(tmp10 + tmp11, Pass1Bits);
            data[32 + c] = Descale(tmp10 - tmp11, Pass1Bits);
            long z1 = (tmp12 + tmp13) * Fix0541196100;
            data[16 + c] = Descale(z1 + tmp13 * Fix0765366865, ConstBits + Pass1Bits);
            data[48 + c] = Descale(z1 + tmp12 * -Fix1847759065, ConstBits + Pass1Bits);

            Odd(tmp4, tmp5, tmp6, tmp7, out long o7, out long o5, out long o3, out long o1);
            data[56 + c] = Descale(o7, ConstBits + Pass1Bits);
            data[40 + c] = Descale(o5, ConstBits + Pass1Bits);
            data[24 + c] = Descale(o3, ConstBits + Pass1Bits);
            data[8 + c] = Descale(o1, ConstBits + Pass1Bits);
        }
    }

    /// <summary>The odd part of jpeg_fdct_islow: outputs for positions 7, 5, 3 and 1.</summary>
    private static void Odd(long tmp4, long tmp5, long tmp6, long tmp7, out long o7, out long o5, out long o3, out long o1)
    {
        long z1 = tmp4 + tmp7;
        long z2 = tmp5 + tmp6;
        long z3 = tmp4 + tmp6;
        long z4 = tmp5 + tmp7;
        long z5 = (z3 + z4) * Fix1175875602;

        tmp4 *= Fix0298631336;
        tmp5 *= Fix2053119869;
        tmp6 *= Fix3072711026;
        tmp7 *= Fix1501321110;
        z1 *= -Fix0899976223;
        z2 *= -Fix2562915447;
        z3 *= -Fix1961570560;
        z4 *= -Fix0390180644;

        z3 += z5;
        z4 += z5;

        o7 = tmp4 + z1 + z3;
        o5 = tmp5 + z2 + z4;
        o3 = tmp6 + z2 + z3;
        o1 = tmp7 + z1 + z4;
    }

    /// <summary>
    /// One quantiser step for one table entry: a reciprocal, a rounding correction and the whole
    /// shift (libjpeg-turbo's shift plus the 16 bits of the reciprocal).
    /// </summary>
    public readonly record struct Divisor(uint Reciprocal, uint Correction, int Shift);

    /// <summary>
    /// compute_reciprocal for 16-bit DCT elements: dividing by <paramref name="divisor"/> becomes
    /// (x + correction) * reciprocal >> shift, rounding as libjpeg-turbo rounds.
    /// </summary>
    public static Divisor Reciprocal(int divisor)
    {
        if (divisor == 1)
            return new Divisor(1, 0, 0);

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

        return new Divisor(fq & 0xFFFF, c & 0xFFFF, r);
    }

    /// <summary>
    /// Quantises a transformed block (natural order) into <paramref name="output"/> in zigzag
    /// order, with <paramref name="divisors"/> in zigzag order too. Returns which coefficients
    /// are not zero: bit k for zigzag position k.
    /// </summary>
    public static ulong Quantise(ReadOnlySpan<int> data, ReadOnlySpan<Divisor> divisors, Span<short> output)
    {
        var natural = JpegDecoder.NaturalOrder;
        ulong nonZero = 0;
        for (int k = 0; k < 64; k++)
        {
            int value = data[natural[k]];
            var d = divisors[k];
            int sign = value >> 31;
            // The reciprocal and correction are 16-bit unsigned; the sum and product are 32-bit.
            uint magnitude = (uint)((value ^ sign) - sign + (int)d.Correction) * d.Reciprocal >> d.Shift;
            output[k] = (short)(((int)magnitude ^ sign) - sign);
            nonZero |= (magnitude != 0 ? 1UL : 0UL) << k;
        }

        return nonZero;
    }
}
