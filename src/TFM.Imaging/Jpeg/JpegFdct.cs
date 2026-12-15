using System.Runtime.Intrinsics;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// The forward DCT and quantiser of libjpeg as libjpeg-turbo ships it: the accurate integer DCT
/// (jfdctint.c, jpeg_fdct_islow) and quantisation by reciprocal multiplication (jcdctmgr.c,
/// compute_reciprocal and quantize, with 16-bit DCT elements as in libjpeg-turbo's SIMD builds),
/// so the quantised coefficients match libjpeg-turbo's exactly.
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

    // jfdctint.c works in 32 bits (its JLONG is 32 bits wide in libjpeg-turbo's Windows builds):
    // with 8-bit samples every result fits, and a sum that wraps on the way still ends right.
    private static int Descale(int x, int n) => (x + (1 << (n - 1))) >> n;

    /// <summary>
    /// Transforms the 8x8 block of samples at the start of <paramref name="samples"/>, whose rows
    /// are <paramref name="stride"/> apart, and quantises it into <paramref name="output"/>
    /// (natural order) with a table from <see cref="Divisors"/>. Returns which coefficients are
    /// not zero: bit i for natural position i. <paramref name="work"/> is 64 values of scratch.
    /// <paramref name="vectorised"/> runs the column pass and the quantiser four coefficients a
    /// step; the result is the same either way.
    /// </summary>
    public static ulong ForwardQuantise(ReadOnlySpan<byte> samples, int stride, ReadOnlySpan<uint> divisors, Span<int> work, Span<short> output, bool vectorised)
    {
        Rows(samples, stride, work);
        return vectorised ? ColumnsQuantiseVector(work, divisors, output) : ColumnsQuantiseScalar(work, divisors, output);
    }

    /// <summary>
    /// Pass 1 of jpeg_fdct_islow, over the rows. The samples are centred on 0 first (sample
    /// minus 128); the results are scaled up by 2^Pass1Bits.
    /// </summary>
    private static void Rows(ReadOnlySpan<byte> samples, int stride, Span<int> data)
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

            d[0] = (tmp10 + tmp11) << Pass1Bits;
            d[4] = (tmp10 - tmp11) << Pass1Bits;
            int z1 = (tmp12 + tmp13) * Fix0541196100;
            d[2] = Descale(z1 + tmp13 * Fix0765366865, ConstBits - Pass1Bits);
            d[6] = Descale(z1 + tmp12 * -Fix1847759065, ConstBits - Pass1Bits);

            int z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            z1 = tmp4 + tmp7;
            int z5 = (z3 + z4) * Fix1175875602;
            z1 *= -Fix0899976223;
            z2 *= -Fix2562915447;
            z3 = z3 * -Fix1961570560 + z5;
            z4 = z4 * -Fix0390180644 + z5;

            d[7] = Descale(tmp4 * Fix0298631336 + z1 + z3, ConstBits - Pass1Bits);
            d[5] = Descale(tmp5 * Fix2053119869 + z2 + z4, ConstBits - Pass1Bits);
            d[3] = Descale(tmp6 * Fix3072711026 + z2 + z3, ConstBits - Pass1Bits);
            d[1] = Descale(tmp7 * Fix1501321110 + z1 + z4, ConstBits - Pass1Bits);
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
    private static ulong ColumnsQuantiseVector(Span<int> data, ReadOnlySpan<uint> divisors, Span<short> output)
    {
        for (int c = 0; c < 8; c += 4)
        {
            var d0 = Vector128.Create<int>(data.Slice(c, 4));
            var d1 = Vector128.Create<int>(data.Slice(8 + c, 4));
            var d2 = Vector128.Create<int>(data.Slice(16 + c, 4));
            var d3 = Vector128.Create<int>(data.Slice(24 + c, 4));
            var d4 = Vector128.Create<int>(data.Slice(32 + c, 4));
            var d5 = Vector128.Create<int>(data.Slice(40 + c, 4));
            var d6 = Vector128.Create<int>(data.Slice(48 + c, 4));
            var d7 = Vector128.Create<int>(data.Slice(56 + c, 4));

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
            Quantise((tmp10 + tmp11 + roundEven) >> Pass1Bits, divisors, c, data);
            Quantise((tmp10 - tmp11 + roundEven) >> Pass1Bits, divisors, 32 + c, data);
            var z1 = (tmp12 + tmp13) * Fix0541196100 + round;
            Quantise((z1 + tmp13 * Fix0765366865) >> (ConstBits + Pass1Bits), divisors, 16 + c, data);
            Quantise((z1 + tmp12 * -Fix1847759065) >> (ConstBits + Pass1Bits), divisors, 48 + c, data);

            var z2 = tmp5 + tmp6;
            var z3 = tmp4 + tmp6;
            var z4 = tmp5 + tmp7;
            z1 = tmp4 + tmp7;
            var z5 = (z3 + z4) * Fix1175875602 + round;
            z1 *= -Fix0899976223;
            z2 *= -Fix2562915447;
            z3 = z3 * -Fix1961570560 + z5;
            z4 = z4 * -Fix0390180644 + z5;

            Quantise((tmp4 * Fix0298631336 + z1 + z3) >> (ConstBits + Pass1Bits), divisors, 56 + c, data);
            Quantise((tmp5 * Fix2053119869 + z2 + z4) >> (ConstBits + Pass1Bits), divisors, 40 + c, data);
            Quantise((tmp6 * Fix3072711026 + z2 + z3) >> (ConstBits + Pass1Bits), divisors, 24 + c, data);
            Quantise((tmp7 * Fix1501321110 + z1 + z4) >> (ConstBits + Pass1Bits), divisors, 8 + c, data);
        }

        ulong nonZero = 0;
        for (int r = 0; r < 8; r++)
        {
            var row = Vector128.Narrow(Vector128.Create<int>(data.Slice(r * 8, 4)), Vector128.Create<int>(data.Slice(r * 8 + 4, 4)));
            row.CopyTo(output.Slice(r * 8, 8));
            nonZero |= (ulong)(~Vector128.Equals(row, Vector128<short>.Zero).ExtractMostSignificantBits() & 0xFF) << (r * 8);
        }

        return nonZero;
    }

    /// <summary>Quantises the four coefficients from natural position <paramref name="at"/> and puts them back in <paramref name="data"/>.</summary>
    private static void Quantise(Vector128<int> values, ReadOnlySpan<uint> divisors, int at, Span<int> data)
    {
        var sign = values >> 31;
        var magnitude = ((values ^ sign) - sign).AsUInt32() + Vector128.Create<uint>(divisors.Slice(64 + at, 4));
        magnitude = (magnitude * Vector128.Create<uint>(divisors.Slice(at, 4))) >> 16;
        magnitude = (magnitude * Vector128.Create<uint>(divisors.Slice(128 + at, 4))) >> 16;
        ((magnitude.AsInt32() ^ sign) - sign).CopyTo(data.Slice(at, 4));
    }

    /// <summary>
    /// compute_reciprocal for 16-bit DCT elements, for each entry of a quantisation table
    /// (natural order): dividing by a divisor (the table value times 8, the scaling the DCT
    /// leaves) becomes ((x + correction) * reciprocal >> 16) * scale >> 16, rounding as
    /// libjpeg-turbo rounds. <paramref name="divisors"/> takes the 64 reciprocals, then the 64
    /// corrections, then the 64 scales. A scale is 2^16 over 2^shift for libjpeg-turbo's shift,
    /// as its SIMD quantisers have it, so that no step shifts each coefficient by its own count.
    /// </summary>
    public static void Divisors(ReadOnlySpan<byte> table, Span<uint> divisors)
    {
        for (int i = 0; i < 64; i++)
        {
            int divisor = table[i] << 3;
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

            divisors[i] = fq & 0xFFFF;
            divisors[64 + i] = c & 0xFFFF;
            divisors[128 + i] = 1u << (32 - r);
        }
    }
}
