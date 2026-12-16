using TFM.Imaging.WebP.Lossy;

namespace TFM.Imaging.Tests;

/// <summary>
/// The VP8 encoder's building blocks against the decoder's inverses and against independent
/// reckonings: transforms, quantiser, boolean encoder, cost tables and colour conversion.
/// </summary>
public class Vp8EncoderDspTests
{
    private const int Bps = Vp8Dsp.Bps;

    [Fact]
    public void ForwardDct_ThenDecoderInverse_GivesTheSourceBack()
    {
        var random = new Random(1);
        var src = new byte[4 * Bps];
        var reference = new byte[4 * Bps];
        var dst = new byte[4 * Bps];
        var coeffs = new short[16];
        int worst = 0;
        for (int trial = 0; trial < 20000; trial++)
        {
            // Mostly small residuals, as prediction leaves them, and some full range ones.
            int spread = trial % 4 == 0 ? 256 : 40;
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    reference[y * Bps + x] = (byte)random.Next(256);
                    src[y * Bps + x] = (byte)Math.Clamp(reference[y * Bps + x] + random.Next(-spread, spread), 0, 255);
                }
            }

            Vp8EncoderDsp.FTransform(src, 0, reference, 0, coeffs);
            Vp8EncoderDsp.ITransform(reference, 0, coeffs, dst, 0, false);
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                    worst = Math.Max(worst, Math.Abs(src[y * Bps + x] - dst[y * Bps + x]));
            }
        }

        // The VP8 transform pair is not exactly invertible; libwebp's rounding keeps it within 1.
        Assert.True(worst <= 1, $"Round trip error {worst}.");
    }

    [Fact]
    public void ForwardWht_ThenDecoderInverse_GivesTheDcsBack()
    {
        var random = new Random(2);
        var blocks = new short[256];
        var y2 = new short[16];
        var back = new short[256];
        int worst = 0;
        for (int trial = 0; trial < 20000; trial++)
        {
            for (int i = 0; i < 16; i++)
                blocks[16 * i] = (short)random.Next(-2040, 2041);   // luma DCs are 12-bit signed
            Vp8EncoderDsp.FTransformWht(blocks, y2);
            Vp8Dsp.TransformWht(y2, back);
            for (int i = 0; i < 16; i++)
                worst = Math.Max(worst, Math.Abs(blocks[16 * i] - back[16 * i]));
        }

        Assert.True(worst <= 1, $"Round trip error {worst}.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Quantiser_ZeroThresholdIsExact_AndDequantisesWithinHalfAStep(int type)
    {
        var ac = Vp8Tables.AcTable;
        var dc = Vp8Tables.DcTable;
        for (int qi = 0; qi < 128; qi += 9)
        {
            var m = new Vp8Matrix();
            m.Q[0] = dc[qi];
            m.Q[1] = ac[qi];
            Vp8Encoder.ExpandMatrix(m, type);

            var input = new short[16];
            var levels = new short[16];
            for (int coeff = -2048; coeff <= 2047; coeff++)
            {
                input.AsSpan().Fill((short)coeff);
                Vp8EncoderDsp.QuantizeBlock(input, levels, m);
                for (int n = 0; n < 16; n++)
                {
                    int j = Vp8Tables.Zigzag[n];
                    int magnitude = Math.Abs(coeff) + m.Sharpen[j];
                    // Zero exactly at and below zthresh, as ExpandMatrix promises.
                    Assert.Equal(magnitude > m.ZThresh[j], levels[n] != 0);
                    Assert.Equal(levels[n] * m.Q[j], input[j]);
                    if (levels[n] != 0)
                        Assert.Equal(Math.Sign(coeff), Math.Sign(levels[n]));
                    // The biases (96..115 of 256) round below the midpoint, never by more than a step.
                    Assert.True(Math.Abs(magnitude - Math.Abs(input[j])) < m.Q[j], $"q {m.Q[j]}, coefficient {coeff}, level {levels[n]}");
                }
            }
        }
    }

    /// <summary>
    /// The vector quantiser must give the scalar one's levels (zigzag order), dequantised values
    /// and "has levels" answer for every matrix and coefficient, the short range's ends included.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Quantiser_VectorMatchesScalar(int type)
    {
        var random = new Random(60 + type);
        var ac = Vp8Tables.AcTable;
        var dc = Vp8Tables.DcTable;
        for (int qi = 0; qi < 128; qi++)
        {
            var m = new Vp8Matrix();
            m.Q[0] = dc[qi];
            m.Q[1] = ac[qi];
            Vp8Encoder.ExpandMatrix(m, type);

            for (int round = 0; round < 60; round++)
            {
                var block = new short[16];
                for (int i = 0; i < 16; i++)
                {
                    block[i] = (round % 4) switch
                    {
                        0 => (short)random.Next(-40, 41),
                        1 => (short)random.Next(-2048, 2048),
                        2 => (short)random.Next(short.MinValue, short.MaxValue + 1),
                        _ => random.Next(2) == 0 ? short.MinValue : short.MaxValue
                    };
                }

                // Guard values after each block show a store that runs past it.
                var expectedInput = new short[24];
                var actualInput = new short[24];
                var expectedLevels = new short[24];
                var actualLevels = new short[24];
                foreach (var buffer in (short[][])[expectedInput, actualInput, expectedLevels, actualLevels])
                    buffer.AsSpan(16).Fill(0x5A5A);
                block.CopyTo(expectedInput, 0);
                block.CopyTo(actualInput, 0);

                bool expected = Vp8EncoderDsp.QuantizeBlock(expectedInput.AsSpan(0, 16), expectedLevels.AsSpan(0, 16), m, vectorised: false);
                bool actual = Vp8EncoderDsp.QuantizeBlock(actualInput.AsSpan(0, 16), actualLevels.AsSpan(0, 16), m, vectorised: true);

                Assert.Equal(expected, actual);
                Assert.True(expectedLevels.AsSpan().SequenceEqual(actualLevels), $"levels, quantiser index {qi}, round {round}");
                Assert.True(expectedInput.AsSpan().SequenceEqual(actualInput), $"dequantised values, quantiser index {qi}, round {round}");
            }
        }
    }

    /// <summary>The vector texture distortion must give the scalar one's value for any two blocks.</summary>
    [Fact]
    public void TextureDistortion_VectorMatchesScalar()
    {
        var random = new Random(70);
        var a = new byte[4 * Bps + 8];
        var b = new byte[4 * Bps + 8];
        for (int round = 0; round < 20000; round++)
        {
            random.NextBytes(a);
            random.NextBytes(b);
            switch (round % 4)
            {
                case 1:
                    // A reconstruction close to its source, as the encoder compares.
                    for (int i = 0; i < a.Length; i++)
                        b[i] = (byte)Math.Clamp(a[i] + random.Next(-6, 7), 0, 255);
                    break;
                case 2:
                    // The largest coefficients: all 0 against all 255, and checkerboards.
                    for (int i = 0; i < a.Length; i++)
                    {
                        a[i] = (byte)((i & 1) == 0 ? 255 : 0);
                        b[i] = (byte)(round % 8 == 2 ? 255 : 0);
                    }

                    break;
            }

            int aOff = round % 5, bOff = round % 3;
            int expected = Vp8EncoderDsp.TDisto4x4(a, aOff, b, bOff, Vp8EncoderDsp.WeightY, vectorised: false);
            int actual = Vp8EncoderDsp.TDisto4x4(a, aOff, b, bOff, Vp8EncoderDsp.WeightY, vectorised: true);
            Assert.Equal(expected, actual);
        }
    }

    /// <summary>The vector forward transform must give the scalar one's coefficients for any source and prediction.</summary>
    [Fact]
    public void ForwardDct_VectorMatchesScalar()
    {
        var random = new Random(80);
        var src = new byte[4 * Bps + 8];
        var reference = new byte[4 * Bps + 8];
        for (int round = 0; round < 20000; round++)
        {
            random.NextBytes(src);
            random.NextBytes(reference);
            switch (round % 4)
            {
                case 1:
                    for (int i = 0; i < src.Length; i++)
                        reference[i] = (byte)Math.Clamp(src[i] + random.Next(-6, 7), 0, 255);
                    break;
                case 2:
                    // The largest differences, of either sign and alternating.
                    for (int i = 0; i < src.Length; i++)
                    {
                        src[i] = (byte)(((i >> (round % 3)) & 1) == 0 ? 255 : 0);
                        reference[i] = (byte)(round % 8 == 2 ? 255 - src[i] : 0);
                    }

                    break;
            }

            // Guard values after each block show a store that runs past it.
            int srcOff = round % 5, refOff = round % 3;
            var expected = new short[24];
            var actual = new short[24];
            expected.AsSpan(16).Fill(0x5A5A);
            actual.AsSpan(16).Fill(0x5A5A);
            Vp8EncoderDsp.FTransform(src, srcOff, reference, refOff, expected.AsSpan(0, 16), vectorised: false);
            Vp8EncoderDsp.FTransform(src, srcOff, reference, refOff, actual.AsSpan(0, 16), vectorised: true);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}");
        }
    }

    /// <summary>
    /// The vector inverse transform must reconstruct what the scalar one (the decoder's) does,
    /// for one block and for two side by side, clipping included.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InverseDct_VectorMatchesScalar(bool two)
    {
        var random = new Random(two ? 91 : 90);
        var reference = new byte[4 * Bps + 16];
        var coeffs = new short[32];
        for (int round = 0; round < 20000; round++)
        {
            random.NextBytes(reference);
            int spread = (round % 4) switch { 0 => 30, 1 => 600, 2 => 4000, _ => 32767 };
            for (int i = 0; i < coeffs.Length; i++)
                coeffs[i] = (short)(round % 5 == 4 && i % 16 > 2 ? 0 : random.Next(-spread, spread + 1));
            if (round % 7 == 0)
                reference.AsSpan().Fill((byte)(round % 2 == 0 ? 0 : 255));

            // Filled so that a store outside the block shows.
            int refOff = round % 5, dstOff = round % 3;
            var expected = new byte[4 * Bps + 16];
            var actual = new byte[4 * Bps + 16];
            expected.AsSpan().Fill(0xA5);
            actual.AsSpan().Fill(0xA5);
            Vp8EncoderDsp.ITransform(reference, refOff, coeffs, expected, dstOff, two, vectorised: false);
            Vp8EncoderDsp.ITransform(reference, refOff, coeffs, actual, dstOff, two, vectorised: true);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}");
        }
    }

    /// <summary>The vector sum of squared differences must be the scalar one for each block size the encoder uses.</summary>
    [Theory]
    [InlineData(4, 4)]
    [InlineData(16, 16)]
    [InlineData(16, 8)]
    public void SumOfSquaredDifferences_VectorMatchesScalar(int w, int h)
    {
        var random = new Random(100 + w + h);
        var a = new byte[16 * Bps + 8];
        var b = new byte[16 * Bps + 8];
        for (int round = 0; round < 4000; round++)
        {
            random.NextBytes(a);
            random.NextBytes(b);
            if (round % 3 == 1)
            {
                // The largest sum: every difference 255.
                a.AsSpan().Fill(round % 2 == 0 ? (byte)0 : (byte)255);
                b.AsSpan().Fill(round % 2 == 0 ? (byte)255 : (byte)0);
            }

            int aOff = round % 5, bOff = round % 3;
            int expected = Vp8EncoderDsp.Sse(a, aOff, b, bOff, w, h, vectorised: false);
            Assert.Equal(expected, Vp8EncoderDsp.Sse(a, aOff, b, bOff, w, h, vectorised: true));
            if (round % 3 == 1)
                Assert.Equal(w * h * 255 * 255, expected);
        }
    }

    /// <summary>The vector flatness test must answer as the scalar one, around every threshold.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(16)]
    public void IsFlat_VectorMatchesScalar(int numBlocks)
    {
        var random = new Random(110 + numBlocks);
        var levels = new short[16 * numBlocks];
        for (int round = 0; round < 6000; round++)
        {
            // From no levels to all of them; the DC, which does not count, set or not.
            int density = round % 17;
            for (int i = 0; i < levels.Length; i++)
                levels[i] = random.Next(16) < density ? (short)random.Next(-2047, 2048) : (short)0;
            for (int thresh = 0; thresh <= 16; thresh += round % 3 + 1)
                Assert.Equal(Vp8EncoderDsp.IsFlat(levels, numBlocks, thresh, vectorised: false), Vp8EncoderDsp.IsFlat(levels, numBlocks, thresh, vectorised: true));
        }
    }

    /// <summary>The vector search for a block's last level must answer as the scalar one, an empty block included.</summary>
    [Fact]
    public void LastNonZero_VectorMatchesScalar()
    {
        var random = new Random(120);
        var levels = new short[16];
        Assert.Equal(-1, Vp8EncoderProba.LastNonZero(levels, vectorised: true));
        for (int last = 0; last < 16; last++)
        {
            for (int round = 0; round < 200; round++)
            {
                Array.Clear(levels);
                for (int i = 0; i < last; i++)
                    levels[i] = random.Next(3) == 0 ? (short)random.Next(-2047, 2048) : (short)0;
                levels[last] = round % 2 == 0 ? (short)1 : (short)-2047;

                Assert.Equal(last, Vp8EncoderProba.LastNonZero(levels, vectorised: false));
                Assert.Equal(last, Vp8EncoderProba.LastNonZero(levels, vectorised: true));
            }
        }
    }

    [Fact]
    public void BoolWriter_IsReadBackByTheDecoder()
    {
        var random = new Random(3);
        var ops = new List<(int Kind, int Value, int Prob)>();
        for (int i = 0; i < 50000; i++)
        {
            int kind = random.Next(10);
            ops.Add(kind switch
            {
                < 6 => (0, random.Next(100) < 90 ? 1 : 0, random.Next(1, 256)),   // biased bits, long carries
                6 => (1, random.Next(2), 0),
                7 => (2, random.Next(1 << 8), 8),
                8 => (3, random.Next(-127, 128), 7),
                _ => (0, 1, 1),   // the least likely symbol, the largest renormalisation
            });
        }

        using var writer = new Vp8BitWriter(16);
        foreach (var (kind, value, prob) in ops)
        {
            switch (kind)
            {
                case 0: writer.PutBit(value, prob); break;
                case 1: writer.PutBitUniform(value); break;
                case 2: writer.PutBits((uint)value, prob); break;
                default: writer.PutSignedBits(value, prob); break;
            }
        }

        writer.Finish();
        var data = writer.Written.ToArray();

        var reader = new Vp8BoolDecoder(data);
        for (int i = 0; i < ops.Count; i++)
        {
            var (kind, value, prob) = ops[i];
            int read = kind switch
            {
                0 => reader.GetBit(prob),
                1 => reader.GetBit(0x80),
                2 => reader.GetValue(prob),
                _ => reader.GetBit(0x80) != 0 ? reader.GetSignedValue(prob) : 0,
            };
            Assert.True(value == read, $"Symbol {i} (kind {kind}): wrote {value}, read {read}.");
        }

        Assert.False(reader.Eof);
    }

    [Fact]
    public void EntropyCost_IsMinusLog2OfTheProbability()
    {
        var cost = Vp8EncoderTables.EntropyCost;
        // Probability 1 is costed as 2 (1792), libwebp's cap.
        for (int p = 2; p < 256; p++)
        {
            double bits = -Math.Log2(p / 256.0) * 256;
            Assert.True(Math.Abs(cost[p] - bits) <= 0.06 * bits + 8, $"p {p}: {cost[p]} against {bits:F1}.");
        }
    }

    /// <summary>
    /// The residual cost the mode decisions use, built from the level cost tables, equals the cost of
    /// walking the VP8 token tree (RFC 6386 section 13) and adding each coded bit's entropy cost,
    /// apart from one known gap in libwebp's fixed level costs (levels 9 and 10).
    /// </summary>
    [Fact]
    public void ResidualCost_EqualsTheTokenTreeCost()
    {
        using var proba = new Vp8EncoderProba();
        proba.CalculateLevelCosts();
        var random = new Random(4);
        var coeffs = new short[16];
        for (int trial = 0; trial < 20000; trial++)
        {
            int type = random.Next(4);
            int first = type == 0 ? 1 : 0;
            int ctx = random.Next(3);
            coeffs.AsSpan().Clear();
            int count = random.Next(17);
            for (int k = 0; k < count; k++)
            {
                int n = random.Next(first, 16);
                int magnitude = random.Next(4) switch { 0 => 1, 1 => random.Next(1, 12), 2 => random.Next(1, 80), _ => random.Next(1, 2048) };
                coeffs[n] = (short)(random.Next(2) == 0 ? magnitude : -magnitude);
            }

            int expected = TreeCost(proba.Coeffs, type, first, ctx, coeffs);
            Assert.Equal(expected, proba.GetResidualCost(ctx, type, first, coeffs));
        }
    }

    // An independent reckoning of a block's coding cost, node by node.
    private static int TreeCost(byte[] probs, int type, int first, int ctx, short[] coeffs)
    {
        int last = -1;
        for (int n = 15; n >= first; n--)
        {
            if (coeffs[n] != 0)
            {
                last = n;
                break;
            }
        }

        int cost = 0;
        bool checkEob = true;
        for (int n = first; n < 16; n++)
        {
            var p = probs.AsSpan(Vp8EncoderProba.Index(type, Vp8Tables.Bands[n], ctx), 11);
            if (checkEob)
            {
                cost += Vp8EncoderProba.BitCost(n <= last ? 1 : 0, p[0]);
                if (n > last)
                    break;
            }

            int v = Math.Abs((int)coeffs[n]);
            cost += Vp8EncoderProba.BitCost(v != 0 ? 1 : 0, p[1]);
            if (v == 0)
            {
                ctx = 0;
                checkEob = false;
                continue;
            }

            cost += Vp8EncoderProba.BitCost(v > 1 ? 1 : 0, p[2]);
            if (v > 1)
            {
                cost += Vp8EncoderProba.BitCost(v > 4 ? 1 : 0, p[3]);
                if (v <= 4)
                {
                    cost += Vp8EncoderProba.BitCost(v != 2 ? 1 : 0, p[4]);
                    if (v != 2)
                        cost += Vp8EncoderProba.BitCost(v == 4 ? 1 : 0, p[5]);
                }
                else
                {
                    cost += Vp8EncoderProba.BitCost(v > 10 ? 1 : 0, p[6]);
                    if (v <= 10)
                    {
                        cost += Vp8EncoderProba.BitCost(v > 6 ? 1 : 0, p[7]);
                        if (v <= 6)
                        {
                            cost += Vp8EncoderProba.BitCost(v == 6 ? 1 : 0, 159);
                        }
                        else
                        {
                            cost += Vp8EncoderProba.BitCost(v >= 9 ? 1 : 0, 165);
                            // libwebp's VP8LevelFixedCosts leaves out this bit for levels 9 and 10
                            // (640 for both); the encoder keeps libwebp's table, so do the same.
                            if (v < 9)
                                cost += Vp8EncoderProba.BitCost((v & 1) == 0 ? 1 : 0, 145);
                        }
                    }
                    else
                    {
                        int cat = v < 19 ? 0 : v < 35 ? 1 : v < 67 ? 2 : 3;
                        cost += Vp8EncoderProba.BitCost(cat >= 2 ? 1 : 0, p[8]);
                        cost += Vp8EncoderProba.BitCost(cat & 1, p[9 + (cat >> 1)]);
                        var table = cat switch { 0 => Vp8Tables.Cat3, 1 => Vp8Tables.Cat4, 2 => Vp8Tables.Cat5, _ => Vp8Tables.Cat6 };
                        int extra = v - (3 + (8 << cat));
                        for (int b = 0; b < table.Length; b++)
                            cost += Vp8EncoderProba.BitCost((extra >> (table.Length - 1 - b)) & 1, table[b]);
                    }
                }
            }

            cost += 256;   // the sign, at probability one half
            ctx = v == 1 ? 1 : 2;
            checkEob = true;
        }

        return cost;
    }

    [Fact]
    public void GammaTables_AreLibwebpsFormulas()
    {
        var toLinear = Vp8EncoderTables.GammaToLinear;
        for (int v = 0; v < 256; v++)
            Assert.Equal((int)(Math.Pow(1.0 / 255.0 * v, 0.80) * 4095 + .5), toLinear[v]);

        var toGamma = Vp8EncoderTables.LinearToGamma;
        double scale = (double)(1 << 7) / 4095;
        for (int v = 0; v <= 32; v++)
            Assert.Equal((int)(255.0 * Math.Pow(scale * v, 1.0 / 0.80) + .5), toGamma[v]);
    }

    [Fact]
    public void YuvConversion_OfGreysIsLimitedRangeLuma_AndNeutralChroma()
    {
        var rgb = new byte[256 * 2 * 3];
        for (int i = 0; i < 512; i++)
            rgb[3 * i] = rgb[3 * i + 1] = rgb[3 * i + 2] = (byte)(i & 255);
        var y = new byte[512];
        var u = new byte[128];
        var v = new byte[128];
        Vp8EncoderYuv.Convert(rgb, 256, 2, y, u, v);
        for (int i = 0; i < 256; i++)
            Assert.Equal(16 + (219 * i + 127) / 255, y[i], 1.0);   // BT.601: 16 to 235
        Assert.All(u, value => Assert.InRange(value, 127, 129));
        Assert.All(v, value => Assert.InRange(value, 127, 129));
    }

    [Fact]
    public void PhotoRgbHelper_MatchesThePythonGenerator()
    {
        var entry = Fixtures.Manifest("webp-lossy-encode")["source_photo_64x48.png"];
        using var source = ImageDecoder.DecodePixels(Fixtures.Load("webp-lossy-encode", "source_photo_64x48.png"));
        var generated = Vp8EncoderTests.PhotoRgb(64, 48, entry.GetProperty("seed").GetInt32());
        Assert.True(source.Pixels.Span.SequenceEqual(generated));
    }
}
