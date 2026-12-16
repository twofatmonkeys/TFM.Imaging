// The fixed-point logarithms, entropy estimates and prefix coding the lossless encoder bases its
// decisions on. A port of libwebp's src/dsp/lossless_enc.c (tables, FastLog2, entropy helpers),
// src/dsp/lossless_common.h (prefix codes, DivRound) and the entropy refinement and Huffman cost
// of src/enc/histogram_enc.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt). Costs are in bits
// scaled by 2^23, as in libwebp 1.5 and later, so every decision is integer arithmetic except
// the logarithm of counts of 65,536 and over, which libwebp also takes in double precision.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>The bit entropy of a population: libwebp's VP8LBitEntropy.</summary>
internal struct BitEntropy
{
    public ulong Entropy;
    public uint Sum;
    public int Nonzeros;
    public uint MaxValue;
    public uint NonzeroCode;
}

/// <summary>Run statistics for the Huffman header cost: libwebp's VP8LStreaks.</summary>
internal struct Streaks
{
    /// <summary>Index 0 counts zero runs longer than 3, index 1 non-zero runs longer than 3.</summary>
    public int Counts0, Counts1;

    /// <summary>[zero or not][run longer than 3 or not]: total symbols in such runs.</summary>
    public int Zero0, Zero1, NonZero0, NonZero1;
}

internal static class Vp8LEntropy
{
    public const int PrecisionBits = 23;
    public const ushort NonTrivialSymbol = 0xFFFF;
    public const int LiteralCodes = 256;
    public const int LengthCodes = 24;
    public const int DistanceCodes = 40;
    public const int CodeLengthCodes = 19;

    private const ulong Log2ReciprocalFixed = 12102203;
    private const double Log2ReciprocalFixedDouble = 12102203.161561485379934310913085937500;
    private const uint ApproxLogWithCorrectionMax = 65536;
    private const uint ApproxLogMax = 4096;
    private const int PrefixLookupSize = 512;

    /// <summary>
    /// Code, extra bit count and extra bits of every value below 512, packed as code | bits &lt;&lt; 8 |
    /// value &lt;&lt; 16. libwebp ships these as tables derived from the same formula; deriving them
    /// here keeps one source of truth.
    /// </summary>
    private static readonly uint[] Prefixes = BuildPrefixes();

    private static uint[] BuildPrefixes()
    {
        var table = new uint[PrefixLookupSize];
        for (int v = 1; v < PrefixLookupSize; v++)
        {
            PrefixEncodeNoTable(v, out int code, out int extraBits, out int extraValue);
            table[v] = (uint)(code | extraBits << 8 | extraValue << 16);
        }

        return table;
    }

    /// <summary>The number of codes in a green/length/cache alphabet with <paramref name="cacheBits"/> of colour cache.</summary>
    public static int NumCodes(int cacheBits) => LiteralCodes + LengthCodes + (cacheBits > 0 ? 1 << cacheBits : 0);

    public static int SubSampleSize(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    public static int Log2Floor(uint n) => BitOperations.Log2(n);

    /// <summary>a / b rounded half away from zero. Inlined so that a constant divisor becomes a multiply: as a call it is a 64-bit division each time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long DivRound(long a, long b) => (a < 0) == (b < 0) ? (a + b / 2) / b : (a - b / 2) / b;

    /// <summary>Each channel's difference modulo 256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SubPixels(uint a, uint b)
    {
        uint alphaGreen = 0x00FF00FFu + (a & 0xFF00FF00u) - (b & 0xFF00FF00u);
        uint redBlue = 0xFF00FF00u + (a & 0x00FF00FFu) - (b & 0x00FF00FFu);
        return (alphaGreen & 0xFF00FF00u) | (redBlue & 0x00FF00FFu);
    }

    /// <summary>log2(v) scaled by 2^23.</summary>
    public static uint FastLog2(uint v)
    {
        if (v < 256)
            return Log2Table[(int)v];
        if (v < ApproxLogWithCorrectionMax)
        {
            uint orig = v;
            int logCount = Log2Floor(v) - 7;
            uint y = 1u << logCount;
            v >>= logCount;
            uint log2 = Log2Table[(int)v] + ((uint)logCount << PrecisionBits);
            if (orig >= ApproxLogMax)
            {
                ulong correction = Log2ReciprocalFixed * (orig & (y - 1));
                log2 += (uint)DivRound((long)correction, orig);
            }

            return log2;
        }

        return (uint)(Log2ReciprocalFixedDouble * Math.Log(v) + .5);
    }

    /// <summary>v * log2(v) scaled by 2^23.</summary>
    public static ulong FastSLog2(uint v)
    {
        if (v < 256)
            return SLog2Table[(int)v];
        if (v < ApproxLogWithCorrectionMax)
        {
            ulong orig = v;
            int logCount = Log2Floor(v) - 7;
            uint y = 1u << logCount;
            v >>= logCount;
            ulong correction = Log2ReciprocalFixed * (orig & (y - 1));
            return orig * (Log2Table[(int)v] + ((ulong)logCount << PrecisionBits)) + correction;
        }

        return (ulong)(Log2ReciprocalFixedDouble * v * Math.Log(v) + .5);
    }

    /// <summary>Splits a length or distance (from 1) into its prefix code and extra bit count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefixEncodeBits(int value, out int code, out int extraBits)
    {
        if (value < PrefixLookupSize)
        {
            uint p = Prefixes[value];
            code = (int)(p & 0xFF);
            extraBits = (int)(p >> 8) & 0xFF;
            return;
        }

        PrefixEncodeNoTable(value, out code, out extraBits, out _);
    }

    /// <summary>Splits a length or distance (from 1) into its prefix code, extra bit count and extra bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefixEncode(int value, out int code, out int extraBits, out int extraValue)
    {
        if (value < PrefixLookupSize)
        {
            uint p = Prefixes[value];
            code = (int)(p & 0xFF);
            extraBits = (int)(p >> 8) & 0xFF;
            extraValue = (int)(p >> 16);
            return;
        }

        PrefixEncodeNoTable(value, out code, out extraBits, out extraValue);
    }

    private static void PrefixEncodeNoTable(int value, out int code, out int extraBits, out int extraValue)
    {
        value--;
        if (value < 2)
        {
            // Values 1 and 2 are codes 0 and 1 with no extra bits (libwebp's table has the same).
            code = value;
            extraBits = 0;
            extraValue = 0;
            return;
        }

        int highest = Log2Floor((uint)value);
        int second = (value >> (highest - 1)) & 1;
        extraBits = highest - 1;
        extraValue = value & ((1 << extraBits) - 1);
        code = 2 * highest + second;
    }

    /// <summary>Shannon entropy of a population, in bits scaled by 2^23.</summary>
    public static ulong ShannonEntropy(ReadOnlySpan<uint> x)
    {
        ulong result = 0;
        uint sum = 0;
        foreach (uint v in x)
        {
            if (v != 0)
            {
                sum += v;
                result += FastSLog2(v);
            }
        }

        return FastSLog2(sum) - result;
    }

    /// <summary>
    /// What <see cref="CombinedShannonEntropy"/> needs of its second population, which its
    /// callers hold fixed while they try many first populations against it: each count's
    /// v * log2(v) in <paramref name="slog"/>, their total, and the sum of the counts.
    /// </summary>
    public static void PrepareCombined(ReadOnlySpan<uint> y, Span<ulong> slog, out ulong total, out uint sum)
    {
        total = 0;
        sum = 0;
        for (int i = 0; i < 256; i++)
        {
            ulong v = FastSLog2(y[i]);
            slog[i] = v;
            total += v;
            sum += y[i];
        }
    }

    /// <summary>
    /// The entropy of {X} plus that of {X + Y}, for 256-entry populations: libwebp's
    /// CombinedShannonEntropy, with Y's terms taken from <see cref="PrepareCombined"/> so that
    /// only the symbols <paramref name="x"/> holds cost a logarithm. A symbol X lacks adds Y's
    /// own term in libwebp's sum, which is in the total already; every term is an integer, so
    /// the number is the same.
    /// </summary>
    public static ulong CombinedShannonEntropy(ReadOnlySpan<uint> x, ReadOnlySpan<uint> y, ReadOnlySpan<ulong> slogY, ulong totalY, uint sumY)
    {
        x = x[..256];
        y = y[..256];
        slogY = slogY[..256];
        // The symbols x holds are listed first, without a branch: which counts are zero is
        // different for every population, and a test of each count is mispredicted often.
        Span<byte> held = stackalloc byte[256];
        int count = 0;
        for (int i = 0; i < x.Length; i++)
        {
            held[count] = (byte)i;
            count += x[i] != 0 ? 1 : 0;
        }

        ulong result = totalY;
        uint sumX = 0;
        foreach (byte i in held[..count])
        {
            uint xi = x[i];
            sumX += xi;
            result += FastSLog2(xi) + FastSLog2(xi + y[i]) - slogY[i];
        }

        return FastSLog2(sumX) + FastSLog2(sumX + sumY) - result;
    }

    public static BitEntropy BitsEntropyUnrefined(ReadOnlySpan<uint> array)
    {
        var e = new BitEntropy { NonzeroCode = NonTrivialSymbol };
        for (int i = 0; i < array.Length; i++)
        {
            uint v = array[i];
            if (v == 0)
                continue;
            e.Sum += v;
            e.NonzeroCode = (uint)i;
            e.Nonzeros++;
            e.Entropy += FastSLog2(v);
            if (e.MaxValue < v)
                e.MaxValue = v;
        }

        e.Entropy = FastSLog2(e.Sum) - e.Entropy;
        return e;
    }

    /// <summary>The refined bit entropy of a population: libwebp's VP8LBitsEntropy.</summary>
    public static ulong BitsEntropy(ReadOnlySpan<uint> array) => Refine(BitsEntropyUnrefined(array));

    /// <summary>Bit entropy and run statistics of one population.</summary>
    public static void EntropyUnrefined(ReadOnlySpan<uint> x, out BitEntropy entropy, out Streaks streaks)
    {
        entropy = new BitEntropy { NonzeroCode = NonTrivialSymbol };
        streaks = default;
        int previousIndex = 0;
        uint previous = x[0];
        int i;
        for (i = 1; i < x.Length; i++)
        {
            uint v = x[i];
            if (v != previous)
                Streak(v, i, ref previous, ref previousIndex, ref entropy, ref streaks);
        }

        Streak(0, i, ref previous, ref previousIndex, ref entropy, ref streaks);
        entropy.Entropy = FastSLog2(entropy.Sum) - entropy.Entropy;
    }

    /// <summary>Bit entropy and run statistics of the sum of two populations of equal length.</summary>
    public static void CombinedEntropyUnrefined(ReadOnlySpan<uint> x, ReadOnlySpan<uint> y, out BitEntropy entropy, out Streaks streaks)
    {
        entropy = new BitEntropy { NonzeroCode = NonTrivialSymbol };
        streaks = default;
        int previousIndex = 0;
        uint previous = x[0] + y[0];
        int i;
        for (i = 1; i < x.Length; i++)
        {
            uint v = x[i] + y[i];
            if (v != previous)
                Streak(v, i, ref previous, ref previousIndex, ref entropy, ref streaks);
        }

        Streak(0, i, ref previous, ref previousIndex, ref entropy, ref streaks);
        entropy.Entropy = FastSLog2(entropy.Sum) - entropy.Entropy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Streak(uint value, int i, ref uint previous, ref int previousIndex, ref BitEntropy entropy, ref Streaks streaks)
    {
        int streak = i - previousIndex;
        bool longRun = streak > 3;
        if (previous != 0)
        {
            entropy.Sum += previous * (uint)streak;
            entropy.Nonzeros += streak;
            entropy.NonzeroCode = (uint)previousIndex;
            entropy.Entropy += FastSLog2(previous) * (ulong)streak;
            if (entropy.MaxValue < previous)
                entropy.MaxValue = previous;
            if (longRun)
            {
                streaks.Counts1++;
                streaks.NonZero1 += streak;
            }
            else
            {
                streaks.NonZero0 += streak;
            }
        }
        else if (longRun)
        {
            streaks.Counts0++;
            streaks.Zero1 += streak;
        }
        else
        {
            streaks.Zero0 += streak;
        }

        previous = value;
        previousIndex = i;
    }

    /// <summary>
    /// Mixes the Shannon entropy with the least a Huffman code can spend, which it never beats:
    /// libwebp's BitsEntropyRefine.
    /// </summary>
    public static ulong Refine(in BitEntropy e)
    {
        ulong mix;
        if (e.Nonzeros < 5)
        {
            if (e.Nonzeros <= 1)
                return 0;
            if (e.Nonzeros == 2)
                return (ulong)DivRound((long)(99 * ((ulong)e.Sum << PrecisionBits) + e.Entropy), 100);
            mix = e.Nonzeros == 3 ? 950u : 700u;
        }
        else
        {
            mix = 627;
        }

        ulong minLimit = (ulong)(2u * e.Sum - e.MaxValue) << PrecisionBits;
        minLimit = (ulong)DivRound((long)(mix * minLimit + (1000 - mix) * e.Entropy), 1000);
        return e.Entropy < minLimit ? minLimit : e.Entropy;
    }

    /// <summary>The estimated cost of storing a Huffman code with these run statistics.</summary>
    public static ulong FinalHuffmanCost(in Streaks s)
    {
        // Code length code lengths (19 times 3 bits), less a bias of 9.1 bits.
        ulong result = ((ulong)CodeLengthCodes * 3 << PrecisionBits) - (ulong)DivRound(91L << PrecisionBits, 10);
        uint extra = (uint)(s.Counts0 * 1600 + 240 * s.Zero1);
        extra += (uint)(s.Counts1 * 2640 + 720 * s.NonZero1);
        extra += (uint)(1840 * s.Zero0);
        extra += (uint)(3360 * s.NonZero0);
        return result + ((ulong)extra << (PrecisionBits - 10));
    }

    /// <summary>The bits spent on extra bits by a length or distance prefix histogram.</summary>
    public static uint ExtraCost(ReadOnlySpan<uint> population)
    {
        uint cost = population[4] + population[5];
        for (int i = 2; i < population.Length / 2 - 1; i++)
            cost += (uint)i * (population[2 * i + 2] + population[2 * i + 3]);
        return cost;
    }

    /// <summary>round(2^23 * log2(i)) for i below 256, as libwebp tabulates it.</summary>
    private static ReadOnlySpan<uint> Log2Table =>
    [
        0, 0, 8388608u, 13295629u, 16777216u, 19477745u, 21684237u, 23549800u,
        25165824u, 26591258u, 27866353u, 29019816u, 30072845u, 31041538u, 31938408u, 32773374u,
        33554432u, 34288123u, 34979866u, 35634199u, 36254961u, 36845429u, 37408424u, 37946388u,
        38461453u, 38955489u, 39430146u, 39886887u, 40327016u, 40751698u, 41161982u, 41558811u,
        41943040u, 42315445u, 42676731u, 43027545u, 43368474u, 43700062u, 44022807u, 44337167u,
        44643569u, 44942404u, 45234037u, 45518808u, 45797032u, 46069003u, 46334996u, 46595268u,
        46850061u, 47099600u, 47344097u, 47583753u, 47818754u, 48049279u, 48275495u, 48497560u,
        48715624u, 48929828u, 49140306u, 49347187u, 49550590u, 49750631u, 49947419u, 50141058u,
        50331648u, 50519283u, 50704053u, 50886044u, 51065339u, 51242017u, 51416153u, 51587818u,
        51757082u, 51924012u, 52088670u, 52251118u, 52411415u, 52569616u, 52725775u, 52879946u,
        53032177u, 53182516u, 53331012u, 53477707u, 53622645u, 53765868u, 53907416u, 54047327u,
        54185640u, 54322389u, 54457611u, 54591338u, 54723604u, 54854440u, 54983876u, 55111943u,
        55238669u, 55364082u, 55488208u, 55611074u, 55732705u, 55853126u, 55972361u, 56090432u,
        56207362u, 56323174u, 56437887u, 56551524u, 56664103u, 56775645u, 56886168u, 56995691u,
        57104232u, 57211808u, 57318436u, 57424133u, 57528914u, 57632796u, 57735795u, 57837923u,
        57939198u, 58039632u, 58139239u, 58238033u, 58336027u, 58433234u, 58529666u, 58625336u,
        58720256u, 58814437u, 58907891u, 59000628u, 59092661u, 59183999u, 59274652u, 59364632u,
        59453947u, 59542609u, 59630625u, 59718006u, 59804761u, 59890898u, 59976426u, 60061354u,
        60145690u, 60229443u, 60312620u, 60395229u, 60477278u, 60558775u, 60639726u, 60720140u,
        60800023u, 60879382u, 60958224u, 61036555u, 61114383u, 61191714u, 61268554u, 61344908u,
        61420785u, 61496188u, 61571124u, 61645600u, 61719620u, 61793189u, 61866315u, 61939001u,
        62011253u, 62083076u, 62154476u, 62225457u, 62296024u, 62366182u, 62435935u, 62505289u,
        62574248u, 62642816u, 62710997u, 62778797u, 62846219u, 62913267u, 62979946u, 63046260u,
        63112212u, 63177807u, 63243048u, 63307939u, 63372484u, 63436687u, 63500551u, 63564080u,
        63627277u, 63690146u, 63752690u, 63814912u, 63876816u, 63938405u, 63999682u, 64060650u,
        64121313u, 64181673u, 64241734u, 64301498u, 64360969u, 64420148u, 64479040u, 64537646u,
        64595970u, 64654014u, 64711782u, 64769274u, 64826495u, 64883447u, 64940132u, 64996553u,
        65052711u, 65108611u, 65164253u, 65219641u, 65274776u, 65329662u, 65384299u, 65438691u,
        65492840u, 65546747u, 65600416u, 65653847u, 65707044u, 65760008u, 65812741u, 65865245u,
        65917522u, 65969575u, 66021404u, 66073013u, 66124403u, 66175575u, 66226531u, 66277275u,
        66327806u, 66378127u, 66428240u, 66478146u, 66527847u, 66577345u, 66626641u, 66675737u,
        66724635u, 66773336u, 66821842u, 66870154u, 66918274u, 66966204u, 67013944u, 67061497u,
    ];

    /// <summary>round(2^23 * i * log2(i)) for i below 256, as libwebp tabulates it.</summary>
    private static ReadOnlySpan<ulong> SLog2Table =>
    [
        0, 0, 16777216ul, 39886887ul, 67108864ul, 97388723ul, 130105423ul, 164848600ul,
        201326592ul, 239321324ul, 278663526ul, 319217973ul, 360874141ul, 403539997ul, 447137711ul, 491600606ul,
        536870912ul, 582898099ul, 629637592ul, 677049776ul, 725099212ul, 773754010ul, 822985323ul, 872766924ul,
        923074875ul, 973887230ul, 1025183802ul, 1076945958ul, 1129156447ul, 1181799249ul, 1234859451ul, 1288323135ul,
        1342177280ul, 1396409681ul, 1451008871ul, 1505964059ul, 1561265072ul, 1616902301ul, 1672866655ul, 1729149526ul,
        1785742744ul, 1842638548ul, 1899829557ul, 1957308741ul, 2015069397ul, 2073105127ul, 2131409817ul, 2189977618ul,
        2248802933ul, 2307880396ul, 2367204859ul, 2426771383ul, 2486575220ul, 2546611805ul, 2606876748ul, 2667365819ul,
        2728074942ul, 2789000187ul, 2850137762ul, 2911484006ul, 2973035382ul, 3034788471ul, 3096739966ul, 3158886666ul,
        3221225472ul, 3283753383ul, 3346467489ul, 3409364969ul, 3472443085ul, 3535699182ul, 3599130679ul, 3662735070ul,
        3726509920ul, 3790452862ul, 3854561593ul, 3918833872ul, 3983267519ul, 4047860410ul, 4112610476ul, 4177515704ul,
        4242574127ul, 4307783833ul, 4373142952ul, 4438649662ul, 4504302186ul, 4570098787ul, 4636037770ul, 4702117480ul,
        4768336298ul, 4834692645ul, 4901184974ul, 4967811774ul, 5034571569ul, 5101462912ul, 5168484389ul, 5235634615ul,
        5302912235ul, 5370315922ul, 5437844376ul, 5505496324ul, 5573270518ul, 5641165737ul, 5709180782ul, 5777314477ul,
        5845565671ul, 5913933235ul, 5982416059ul, 6051013057ul, 6119723161ul, 6188545324ul, 6257478518ul, 6326521733ul,
        6395673979ul, 6464934282ul, 6534301685ul, 6603775250ul, 6673354052ul, 6743037185ul, 6812823756ul, 6882712890ul,
        6952703725ul, 7022795412ul, 7092987118ul, 7163278025ul, 7233667324ul, 7304154222ul, 7374737939ul, 7445417707ul,
        7516192768ul, 7587062379ul, 7658025806ul, 7729082328ul, 7800231234ul, 7871471825ul, 7942803410ul, 8014225311ul,
        8085736859ul, 8157337394ul, 8229026267ul, 8300802839ul, 8372666477ul, 8444616560ul, 8516652476ul, 8588773618ul,
        8660979393ul, 8733269211ul, 8805642493ul, 8878098667ul, 8950637170ul, 9023257446ul, 9095958945ul, 9168741125ul,
        9241603454ul, 9314545403ul, 9387566451ul, 9460666086ul, 9533843800ul, 9607099093ul, 9680431471ul, 9753840445ul,
        9827325535ul, 9900886263ul, 9974522161ul, 10048232765ul, 10122017615ul, 10195876260ul, 10269808253ul, 10343813150ul,
        10417890516ul, 10492039919ul, 10566260934ul, 10640553138ul, 10714916116ul, 10789349456ul, 10863852751ul, 10938425600ul,
        11013067604ul, 11087778372ul, 11162557513ul, 11237404645ul, 11312319387ul, 11387301364ul, 11462350205ul, 11537465541ul,
        11612647010ul, 11687894253ul, 11763206912ul, 11838584638ul, 11914027082ul, 11989533899ul, 12065104750ul, 12140739296ul,
        12216437206ul, 12292198148ul, 12368021795ul, 12443907826ul, 12519855920ul, 12595865759ul, 12671937032ul, 12748069427ul,
        12824262637ul, 12900516358ul, 12976830290ul, 13053204134ul, 13129637595ul, 13206130381ul, 13282682202ul, 13359292772ul,
        13435961806ul, 13512689025ul, 13589474149ul, 13666316903ul, 13743217014ul, 13820174211ul, 13897188225ul, 13974258793ul,
        14051385649ul, 14128568535ul, 14205807192ul, 14283101363ul, 14360450796ul, 14437855239ul, 14515314443ul, 14592828162ul,
        14670396151ul, 14748018167ul, 14825693972ul, 14903423326ul, 14981205995ul, 15059041743ul, 15136930339ul, 15214871554ul,
        15292865160ul, 15370910930ul, 15449008641ul, 15527158071ul, 15605359001ul, 15683611210ul, 15761914485ul, 15840268608ul,
        15918673369ul, 15997128556ul, 16075633960ul, 16154189373ul, 16232794589ul, 16311449405ul, 16390153617ul, 16468907026ul,
        16547709431ul, 16626560636ul, 16705460444ul, 16784408661ul, 16863405094ul, 16942449552ul, 17021541845ul, 17100681785ul,
    ];
}
