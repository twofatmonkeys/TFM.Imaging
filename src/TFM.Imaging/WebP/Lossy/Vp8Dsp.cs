// Ported from libwebp src/dsp/dec.c (the portable C versions) and src/dsp/dsp.h.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The VP8 pixel kernels: inverse transforms, intra predictors and loop filters, as libwebp's
/// portable C code. libwebp's SIMD versions are bit exact with these, so matching them matches
/// any libwebp build.
/// </summary>
/// <remarks>
/// Each kernel works on a span and an offset, the offset being the block's top-left sample, so
/// the samples above and to the left are reached with negative steps from it. Kernels are kept
/// separate and free of shared state so they can be given SIMD versions one at a time.
/// </remarks>
internal static class Vp8Dsp
{
    /// <summary>Stride of the macroblock work area, libwebp's BPS.</summary>
    public const int Bps = 32;

    // Fixed point multipliers of the inverse DCT: 20091 / 65536 + 1 = sqrt(2) cos(pi / 8) and
    // 35468 / 65536 = sqrt(2) sin(pi / 8).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mul1(int a) => ((a * 20091) >> 16) + a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mul2(int a) => (a * 35468) >> 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clip8(int v) => (v & ~0xFF) == 0 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> dst, int at, int v) => dst[at] = Clip8(dst[at] + (v >> 3));

    // ---------------------------------------------------------------- transforms (RFC 6386 14.3, 14.4)

    /// <summary>Inverse DCT of one 4x4 block, added to the prediction in place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformOne(ReadOnlySpan<short> input, Span<byte> dst, int o)
    {
        input = input[..16];

        // Vertical pass, one column of coefficients at a time: column i gives tmp[4i .. 4i+3].
        Column(input[0], input[4], input[8], input[12], out int t0, out int t1, out int t2, out int t3);
        Column(input[1], input[5], input[9], input[13], out int t4, out int t5, out int t6, out int t7);
        Column(input[2], input[6], input[10], input[14], out int t8, out int t9, out int t10, out int t11);
        Column(input[3], input[7], input[11], input[15], out int t12, out int t13, out int t14, out int t15);

        // Horizontal pass: output row i takes tmp[i], tmp[4+i], tmp[8+i], tmp[12+i].
        Row(dst, o, t0, t4, t8, t12);
        Row(dst, o + Bps, t1, t5, t9, t13);
        Row(dst, o + 2 * Bps, t2, t6, t10, t14);
        Row(dst, o + 3 * Bps, t3, t7, t11, t15);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Column(int i0, int i4, int i8, int i12, out int t0, out int t1, out int t2, out int t3)
    {
        int a = i0 + i8;
        int b = i0 - i8;
        int c = Mul2(i4) - Mul1(i12);
        int d = Mul1(i4) + Mul2(i12);
        t0 = a + d;
        t1 = b + c;
        t2 = b - c;
        t3 = a - d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row(Span<byte> dst, int row, int t0, int t4, int t8, int t12)
    {
        // The rounding of the final >> 3 is folded into dc.
        int dc = t0 + 4;
        int a = dc + t8;
        int b = dc - t8;
        int c = Mul2(t4) - Mul1(t12);
        int d = Mul1(t4) + Mul2(t12);
        Store(dst, row, a + d);
        Store(dst, row + 1, b + c);
        Store(dst, row + 2, b - c);
        Store(dst, row + 3, a - d);
    }

    /// <summary>One block, or two side by side when <paramref name="two"/> is set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Transform(ReadOnlySpan<short> input, Span<byte> dst, int o, bool two)
    {
        TransformOne(input, dst, o);
        if (two)
            TransformOne(input[16..], dst, o + 4);
    }

    /// <summary>Simplified inverse DCT for blocks where only coefficients 0, 1 and 4 are non-zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformAc3(ReadOnlySpan<short> input, Span<byte> dst, int o)
    {
        int a = input[0] + 4;
        int c4 = Mul2(input[4]);
        int d4 = Mul1(input[4]);
        int c1 = Mul2(input[1]);
        int d1 = Mul1(input[1]);
        Store2(dst, o, a + d4, d1, c1);
        Store2(dst, o + Bps, a + c4, d1, c1);
        Store2(dst, o + 2 * Bps, a - c4, d1, c1);
        Store2(dst, o + 3 * Bps, a - d4, d1, c1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2(Span<byte> dst, int row, int dc, int d, int c)
    {
        Store(dst, row, dc + d);
        Store(dst, row + 1, dc + c);
        Store(dst, row + 2, dc - c);
        Store(dst, row + 3, dc - d);
    }

    /// <summary>Inverse DCT of a block with only a DC coefficient.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformDc(ReadOnlySpan<short> input, Span<byte> dst, int o)
    {
        int dc = input[0] + 4;
        for (int j = 0; j < 4; j++)
        {
            int row = o + j * Bps;
            for (int i = 0; i < 4; i++)
                Store(dst, row + i, dc);
        }
    }

    /// <summary>The four 4x4 blocks of an 8x8 chroma block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformUv(ReadOnlySpan<short> input, Span<byte> dst, int o)
    {
        Transform(input, dst, o, true);
        Transform(input[32..], dst, o + 4 * Bps, true);
    }

    /// <summary>The four 4x4 blocks of an 8x8 chroma block, where each has only a DC coefficient.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformDcUv(ReadOnlySpan<short> input, Span<byte> dst, int o)
    {
        if (input[0] != 0)
            TransformDc(input, dst, o);
        if (input[16] != 0)
            TransformDc(input[16..], dst, o + 4);
        if (input[32] != 0)
            TransformDc(input[32..], dst, o + 4 * Bps);
        if (input[48] != 0)
            TransformDc(input[48..], dst, o + 4 * Bps + 4);
    }

    /// <summary>
    /// Inverse Walsh-Hadamard transform of the Y2 block, writing each result to the DC position of
    /// one of the sixteen luma blocks (every 16th coefficient).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void TransformWht(ReadOnlySpan<short> input, Span<short> output)
    {
        input = input[..16];
        output = output[..256];

        // Vertical pass: column c gives r0c..r3c, row r of the intermediate block.
        WhtColumn(input[0], input[4], input[8], input[12], out int r00, out int r10, out int r20, out int r30);
        WhtColumn(input[1], input[5], input[9], input[13], out int r01, out int r11, out int r21, out int r31);
        WhtColumn(input[2], input[6], input[10], input[14], out int r02, out int r12, out int r22, out int r32);
        WhtColumn(input[3], input[7], input[11], input[15], out int r03, out int r13, out int r23, out int r33);

        // Horizontal pass, row r writing the DC of blocks 4r to 4r + 3.
        WhtRow(output, 0, r00, r01, r02, r03);
        WhtRow(output, 64, r10, r11, r12, r13);
        WhtRow(output, 128, r20, r21, r22, r23);
        WhtRow(output, 192, r30, r31, r32, r33);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WhtColumn(int i0, int i4, int i8, int i12, out int r0, out int r1, out int r2, out int r3)
    {
        int a0 = i0 + i12;
        int a1 = i4 + i8;
        int a2 = i4 - i8;
        int a3 = i0 - i12;
        r0 = a0 + a1;
        r1 = a3 + a2;
        r2 = a0 - a1;
        r3 = a3 - a2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WhtRow(Span<short> output, int at, int t0, int t1, int t2, int t3)
    {
        int dc = t0 + 3;   // rounding of the final >> 3
        int a0 = dc + t3;
        int a1 = t1 + t2;
        int a2 = t1 - t2;
        int a3 = dc - t3;
        output[at] = (short)((a0 + a1) >> 3);
        output[at + 16] = (short)((a3 + a2) >> 3);
        output[at + 32] = (short)((a0 - a1) >> 3);
        output[at + 48] = (short)((a3 - a2) >> 3);
    }

    // ---------------------------------------------------------------- intra prediction (RFC 6386 12)

    // Mode numbers, as in the bitstream. 16x16 and chroma use DC, TM, V and H only, plus the three
    // edge variants of DC that the decoder substitutes on the top row and left column.
    public const int DcPred = 0, TmPred = 1, VPred = 2, HPred = 3;
    public const int DcPredNoTop = 4, DcPredNoLeft = 5, DcPredNoTopLeft = 6;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg2(int a, int b) => (byte)((a + b + 1) >> 1);

    /// <summary>
    /// TrueMotion: each sample is left + top - top-left, clipped. libwebp looks this up in a clip
    /// table indexed from -255 to 510; the clamp gives the same values.
    /// </summary>
    private static void TrueMotion(Span<byte> b, int o, int size)
    {
        int topLeft = b[o - Bps - 1];
        for (int y = 0; y < size; y++)
        {
            int row = o + y * Bps;
            int left = b[row - 1] - topLeft;
            for (int x = 0; x < size; x++)
                b[row + x] = Clip8(b[o - Bps + x] + left);
        }
    }

    private static void Fill(Span<byte> b, int o, int size, byte value)
    {
        for (int j = 0; j < size; j++)
            b.Slice(o + j * Bps, size).Fill(value);
    }

    public static void PredictLuma16(int mode, Span<byte> b, int o)
    {
        switch (mode)
        {
            case DcPred:
            {
                int dc = 16;
                for (int j = 0; j < 16; j++)
                    dc += b[o - 1 + j * Bps] + b[o + j - Bps];
                Fill(b, o, 16, (byte)(dc >> 5));
                break;
            }
            case TmPred:
                TrueMotion(b, o, 16);
                break;
            case VPred:
            {
                var top = b.Slice(o - Bps, 16);
                for (int j = 0; j < 16; j++)
                    top.CopyTo(b.Slice(o + j * Bps, 16));
                break;
            }
            case HPred:
                for (int j = 0; j < 16; j++)
                    b.Slice(o + j * Bps, 16).Fill(b[o + j * Bps - 1]);
                break;
            case DcPredNoTop:
            {
                int dc = 8;
                for (int j = 0; j < 16; j++)
                    dc += b[o - 1 + j * Bps];
                Fill(b, o, 16, (byte)(dc >> 4));
                break;
            }
            case DcPredNoLeft:
            {
                int dc = 8;
                for (int i = 0; i < 16; i++)
                    dc += b[o + i - Bps];
                Fill(b, o, 16, (byte)(dc >> 4));
                break;
            }
            default:
                Fill(b, o, 16, 0x80);
                break;
        }
    }

    public static void PredictChroma8(int mode, Span<byte> b, int o)
    {
        switch (mode)
        {
            case DcPred:
            {
                int dc = 8;
                for (int i = 0; i < 8; i++)
                    dc += b[o + i - Bps] + b[o - 1 + i * Bps];
                Fill(b, o, 8, (byte)(dc >> 4));
                break;
            }
            case TmPred:
                TrueMotion(b, o, 8);
                break;
            case VPred:
            {
                var top = b.Slice(o - Bps, 8);
                for (int j = 0; j < 8; j++)
                    top.CopyTo(b.Slice(o + j * Bps, 8));
                break;
            }
            case HPred:
                for (int j = 0; j < 8; j++)
                    b.Slice(o + j * Bps, 8).Fill(b[o + j * Bps - 1]);
                break;
            case DcPredNoTop:
            {
                int dc = 4;
                for (int i = 0; i < 8; i++)
                    dc += b[o - 1 + i * Bps];
                Fill(b, o, 8, (byte)(dc >> 3));
                break;
            }
            case DcPredNoLeft:
            {
                int dc = 4;
                for (int i = 0; i < 8; i++)
                    dc += b[o + i - Bps];
                Fill(b, o, 8, (byte)(dc >> 3));
                break;
            }
            default:
                Fill(b, o, 8, 0x80);
                break;
        }
    }

    // 4x4 sub-block modes, RFC 6386 section 12.3.
    public const int BDcPred = 0, BTmPred = 1, BVePred = 2, BHePred = 3, BRdPred = 4;
    public const int BVrPred = 5, BLdPred = 6, BVlPred = 7, BHdPred = 8, BHuPred = 9;

    public static void PredictLuma4(int mode, Span<byte> b, int o)
    {
        switch (mode)
        {
            case BDcPred:
            {
                int dc = 4;
                for (int i = 0; i < 4; i++)
                    dc += b[o + i - Bps] + b[o - 1 + i * Bps];
                Fill(b, o, 4, (byte)(dc >> 3));
                break;
            }
            case BTmPred:
                TrueMotion(b, o, 4);
                break;
            case BVePred:
                Ve4(b, o);
                break;
            case BHePred:
                He4(b, o);
                break;
            case BRdPred:
                Rd4(b, o);
                break;
            case BVrPred:
                Vr4(b, o);
                break;
            case BLdPred:
                Ld4(b, o);
                break;
            case BVlPred:
                Vl4(b, o);
                break;
            case BHdPred:
                Hd4(b, o);
                break;
            default:
                Hu4(b, o);
                break;
        }
    }

    private static void Ve4(Span<byte> b, int o)
    {
        int t = o - Bps;
        byte v0 = Avg3(b[t - 1], b[t], b[t + 1]);
        byte v1 = Avg3(b[t], b[t + 1], b[t + 2]);
        byte v2 = Avg3(b[t + 1], b[t + 2], b[t + 3]);
        byte v3 = Avg3(b[t + 2], b[t + 3], b[t + 4]);
        for (int i = 0; i < 4; i++)
        {
            int row = o + i * Bps;
            b[row] = v0;
            b[row + 1] = v1;
            b[row + 2] = v2;
            b[row + 3] = v3;
        }
    }

    private static void He4(Span<byte> b, int o)
    {
        int a = b[o - 1 - Bps];
        int bb = b[o - 1];
        int c = b[o - 1 + Bps];
        int d = b[o - 1 + 2 * Bps];
        int e = b[o - 1 + 3 * Bps];
        b.Slice(o, 4).Fill(Avg3(a, bb, c));
        b.Slice(o + Bps, 4).Fill(Avg3(bb, c, d));
        b.Slice(o + 2 * Bps, 4).Fill(Avg3(c, d, e));
        b.Slice(o + 3 * Bps, 4).Fill(Avg3(d, e, e));
    }

    private static void Rd4(Span<byte> b, int o)
    {
        int i = b[o - 1], j = b[o - 1 + Bps], k = b[o - 1 + 2 * Bps], l = b[o - 1 + 3 * Bps];
        int x = b[o - 1 - Bps];
        int a = b[o - Bps], bb = b[o + 1 - Bps], c = b[o + 2 - Bps], d = b[o + 3 - Bps];
        Put(b, o, 0, 3, Avg3(j, k, l));
        byte v = Avg3(i, j, k);
        Put(b, o, 1, 3, v); Put(b, o, 0, 2, v);
        v = Avg3(x, i, j);
        Put(b, o, 2, 3, v); Put(b, o, 1, 2, v); Put(b, o, 0, 1, v);
        v = Avg3(a, x, i);
        Put(b, o, 3, 3, v); Put(b, o, 2, 2, v); Put(b, o, 1, 1, v); Put(b, o, 0, 0, v);
        v = Avg3(bb, a, x);
        Put(b, o, 3, 2, v); Put(b, o, 2, 1, v); Put(b, o, 1, 0, v);
        v = Avg3(c, bb, a);
        Put(b, o, 3, 1, v); Put(b, o, 2, 0, v);
        Put(b, o, 3, 0, Avg3(d, c, bb));
    }

    private static void Ld4(Span<byte> b, int o)
    {
        int t = o - Bps;
        int a = b[t], bb = b[t + 1], c = b[t + 2], d = b[t + 3];
        int e = b[t + 4], f = b[t + 5], g = b[t + 6], h = b[t + 7];
        Put(b, o, 0, 0, Avg3(a, bb, c));
        byte v = Avg3(bb, c, d);
        Put(b, o, 1, 0, v); Put(b, o, 0, 1, v);
        v = Avg3(c, d, e);
        Put(b, o, 2, 0, v); Put(b, o, 1, 1, v); Put(b, o, 0, 2, v);
        v = Avg3(d, e, f);
        Put(b, o, 3, 0, v); Put(b, o, 2, 1, v); Put(b, o, 1, 2, v); Put(b, o, 0, 3, v);
        v = Avg3(e, f, g);
        Put(b, o, 3, 1, v); Put(b, o, 2, 2, v); Put(b, o, 1, 3, v);
        v = Avg3(f, g, h);
        Put(b, o, 3, 2, v); Put(b, o, 2, 3, v);
        Put(b, o, 3, 3, Avg3(g, h, h));
    }

    private static void Vr4(Span<byte> b, int o)
    {
        int i = b[o - 1], j = b[o - 1 + Bps], k = b[o - 1 + 2 * Bps];
        int x = b[o - 1 - Bps];
        int a = b[o - Bps], bb = b[o + 1 - Bps], c = b[o + 2 - Bps], d = b[o + 3 - Bps];
        byte v = Avg2(x, a);
        Put(b, o, 0, 0, v); Put(b, o, 1, 2, v);
        v = Avg2(a, bb);
        Put(b, o, 1, 0, v); Put(b, o, 2, 2, v);
        v = Avg2(bb, c);
        Put(b, o, 2, 0, v); Put(b, o, 3, 2, v);
        Put(b, o, 3, 0, Avg2(c, d));
        Put(b, o, 0, 3, Avg3(k, j, i));
        Put(b, o, 0, 2, Avg3(j, i, x));
        v = Avg3(i, x, a);
        Put(b, o, 0, 1, v); Put(b, o, 1, 3, v);
        v = Avg3(x, a, bb);
        Put(b, o, 1, 1, v); Put(b, o, 2, 3, v);
        v = Avg3(a, bb, c);
        Put(b, o, 2, 1, v); Put(b, o, 3, 3, v);
        Put(b, o, 3, 1, Avg3(bb, c, d));
    }

    private static void Vl4(Span<byte> b, int o)
    {
        int t = o - Bps;
        int a = b[t], bb = b[t + 1], c = b[t + 2], d = b[t + 3];
        int e = b[t + 4], f = b[t + 5], g = b[t + 6], h = b[t + 7];
        Put(b, o, 0, 0, Avg2(a, bb));
        byte v = Avg2(bb, c);
        Put(b, o, 1, 0, v); Put(b, o, 0, 2, v);
        v = Avg2(c, d);
        Put(b, o, 2, 0, v); Put(b, o, 1, 2, v);
        v = Avg2(d, e);
        Put(b, o, 3, 0, v); Put(b, o, 2, 2, v);
        Put(b, o, 0, 1, Avg3(a, bb, c));
        v = Avg3(bb, c, d);
        Put(b, o, 1, 1, v); Put(b, o, 0, 3, v);
        v = Avg3(c, d, e);
        Put(b, o, 2, 1, v); Put(b, o, 1, 3, v);
        v = Avg3(d, e, f);
        Put(b, o, 3, 1, v); Put(b, o, 2, 3, v);
        // VP8's VL4 departs from a pure diagonal for these two samples (RFC 6386 section 12.3).
        Put(b, o, 3, 2, Avg3(e, f, g));
        Put(b, o, 3, 3, Avg3(f, g, h));
    }

    private static void Hu4(Span<byte> b, int o)
    {
        int i = b[o - 1], j = b[o - 1 + Bps], k = b[o - 1 + 2 * Bps], l = b[o - 1 + 3 * Bps];
        Put(b, o, 0, 0, Avg2(i, j));
        byte v = Avg2(j, k);
        Put(b, o, 2, 0, v); Put(b, o, 0, 1, v);
        v = Avg2(k, l);
        Put(b, o, 2, 1, v); Put(b, o, 0, 2, v);
        Put(b, o, 1, 0, Avg3(i, j, k));
        v = Avg3(j, k, l);
        Put(b, o, 3, 0, v); Put(b, o, 1, 1, v);
        v = Avg3(k, l, l);
        Put(b, o, 3, 1, v); Put(b, o, 1, 2, v);
        byte last = (byte)l;
        Put(b, o, 3, 2, last); Put(b, o, 2, 2, last);
        Put(b, o, 0, 3, last); Put(b, o, 1, 3, last); Put(b, o, 2, 3, last); Put(b, o, 3, 3, last);
    }

    private static void Hd4(Span<byte> b, int o)
    {
        int i = b[o - 1], j = b[o - 1 + Bps], k = b[o - 1 + 2 * Bps], l = b[o - 1 + 3 * Bps];
        int x = b[o - 1 - Bps];
        int a = b[o - Bps], bb = b[o + 1 - Bps], c = b[o + 2 - Bps];
        byte v = Avg2(i, x);
        Put(b, o, 0, 0, v); Put(b, o, 2, 1, v);
        v = Avg2(j, i);
        Put(b, o, 0, 1, v); Put(b, o, 2, 2, v);
        v = Avg2(k, j);
        Put(b, o, 0, 2, v); Put(b, o, 2, 3, v);
        Put(b, o, 0, 3, Avg2(l, k));
        Put(b, o, 3, 0, Avg3(a, bb, c));
        Put(b, o, 2, 0, Avg3(x, a, bb));
        v = Avg3(i, x, a);
        Put(b, o, 1, 0, v); Put(b, o, 3, 1, v);
        v = Avg3(j, i, x);
        Put(b, o, 1, 1, v); Put(b, o, 3, 2, v);
        v = Avg3(k, j, i);
        Put(b, o, 1, 2, v); Put(b, o, 3, 3, v);
        Put(b, o, 1, 3, Avg3(l, k, j));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> b, int o, int x, int y, byte v) => b[o + x + y * Bps] = v;

    // ---------------------------------------------------------------- loop filters (RFC 6386 15)
    //
    // libwebp indexes clip tables (sclip1 over [-1020, 1020], sclip2 over [-112, 112], clip1 over
    // [-255, 511], abs0 over [-255, 255]); the arguments always fall inside those ranges, where
    // these clamps give identical results.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SClip1(int v) => v < -128 ? -128 : v > 127 ? 127 : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SClip2(int v) => v < -16 ? -16 : v > 15 ? 15 : v;

    // 4 samples in, 2 out: the simple filter and the high edge variance case.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DoFilter2(Span<byte> p, int o, int step)
    {
        int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
        int a = 3 * (q0 - p0) + SClip1(p1 - q1);
        int a1 = SClip2((a + 4) >> 3);
        int a2 = SClip2((a + 3) >> 3);
        p[o - step] = Clip8(p0 + a2);
        p[o] = Clip8(q0 - a1);
    }

    // 4 samples in, 4 out: inner edges.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DoFilter4(Span<byte> p, int o, int step)
    {
        int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
        int a = 3 * (q0 - p0);
        int a1 = SClip2((a + 4) >> 3);
        int a2 = SClip2((a + 3) >> 3);
        int a3 = (a1 + 1) >> 1;
        p[o - 2 * step] = Clip8(p1 + a3);
        p[o - step] = Clip8(p0 + a2);
        p[o] = Clip8(q0 - a1);
        p[o + step] = Clip8(q1 - a3);
    }

    // 6 samples in, 6 out: macroblock edges.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DoFilter6(Span<byte> p, int o, int step)
    {
        int p2 = p[o - 3 * step], p1 = p[o - 2 * step], p0 = p[o - step];
        int q0 = p[o], q1 = p[o + step], q2 = p[o + 2 * step];
        int a = SClip1(3 * (q0 - p0) + SClip1(p1 - q1));
        int a1 = (27 * a + 63) >> 7;
        int a2 = (18 * a + 63) >> 7;
        int a3 = (9 * a + 63) >> 7;
        p[o - 3 * step] = Clip8(p2 + a3);
        p[o - 2 * step] = Clip8(p1 + a2);
        p[o - step] = Clip8(p0 + a1);
        p[o] = Clip8(q0 - a1);
        p[o + step] = Clip8(q1 - a2);
        p[o + 2 * step] = Clip8(q2 - a3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Hev(ReadOnlySpan<byte> p, int o, int step, int thresh)
    {
        int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
        return Math.Abs(p1 - p0) > thresh || Math.Abs(q1 - q0) > thresh;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsFilter(ReadOnlySpan<byte> p, int o, int step, int t)
    {
        int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
        return 4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) <= t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsFilter2(ReadOnlySpan<byte> p, int o, int step, int t, int it)
    {
        int p3 = p[o - 4 * step], p2 = p[o - 3 * step], p1 = p[o - 2 * step], p0 = p[o - step];
        int q0 = p[o], q1 = p[o + step], q2 = p[o + 2 * step], q3 = p[o + 3 * step];
        if (4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) > t)
            return false;
        return Math.Abs(p3 - p2) <= it && Math.Abs(p2 - p1) <= it && Math.Abs(p1 - p0) <= it
            && Math.Abs(q3 - q2) <= it && Math.Abs(q2 - q1) <= it && Math.Abs(q1 - q0) <= it;
    }

    /// <summary>Simple filter across a horizontal edge (the samples above and below row o).</summary>
    public static void SimpleVFilter16(Span<byte> p, int o, int stride, int thresh)
    {
        int thresh2 = 2 * thresh + 1;
        for (int i = 0; i < 16; i++)
        {
            if (NeedsFilter(p, o + i, stride, thresh2))
                DoFilter2(p, o + i, stride);
        }
    }

    /// <summary>Simple filter across a vertical edge (the samples left and right of column o).</summary>
    public static void SimpleHFilter16(Span<byte> p, int o, int stride, int thresh)
    {
        int thresh2 = 2 * thresh + 1;
        for (int i = 0; i < 16; i++)
        {
            int at = o + i * stride;
            if (NeedsFilter(p, at, 1, thresh2))
                DoFilter2(p, at, 1);
        }
    }

    public static void SimpleVFilter16Inner(Span<byte> p, int o, int stride, int thresh)
    {
        for (int k = 1; k <= 3; k++)
            SimpleVFilter16(p, o + 4 * k * stride, stride, thresh);
    }

    public static void SimpleHFilter16Inner(Span<byte> p, int o, int stride, int thresh)
    {
        for (int k = 1; k <= 3; k++)
            SimpleHFilter16(p, o + 4 * k, stride, thresh);
    }

    // hstride steps across the edge, vstride along it.
    private static void FilterLoop26(Span<byte> p, int o, int hstride, int vstride, int size, int thresh, int ithresh, int hevThresh)
    {
        int thresh2 = 2 * thresh + 1;
        while (size-- > 0)
        {
            if (NeedsFilter2(p, o, hstride, thresh2, ithresh))
            {
                if (Hev(p, o, hstride, hevThresh))
                    DoFilter2(p, o, hstride);
                else
                    DoFilter6(p, o, hstride);
            }
            o += vstride;
        }
    }

    private static void FilterLoop24(Span<byte> p, int o, int hstride, int vstride, int size, int thresh, int ithresh, int hevThresh)
    {
        int thresh2 = 2 * thresh + 1;
        while (size-- > 0)
        {
            if (NeedsFilter2(p, o, hstride, thresh2, ithresh))
            {
                if (Hev(p, o, hstride, hevThresh))
                    DoFilter2(p, o, hstride);
                else
                    DoFilter4(p, o, hstride);
            }
            o += vstride;
        }
    }

    /// <summary>Normal filter on the top macroblock edge.</summary>
    public static void VFilter16(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh) =>
        FilterLoop26(p, o, stride, 1, 16, thresh, ithresh, hevThresh);

    /// <summary>Normal filter on the left macroblock edge.</summary>
    public static void HFilter16(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh) =>
        FilterLoop26(p, o, 1, stride, 16, thresh, ithresh, hevThresh);

    /// <summary>Normal filter on the three inner horizontal edges.</summary>
    public static void VFilter16Inner(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        for (int k = 1; k <= 3; k++)
            FilterLoop24(p, o + 4 * k * stride, stride, 1, 16, thresh, ithresh, hevThresh);
    }

    /// <summary>Normal filter on the three inner vertical edges.</summary>
    public static void HFilter16Inner(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        for (int k = 1; k <= 3; k++)
            FilterLoop24(p, o + 4 * k, 1, stride, 16, thresh, ithresh, hevThresh);
    }

    public static void VFilter8(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        FilterLoop26(u, o, stride, 1, 8, thresh, ithresh, hevThresh);
        FilterLoop26(v, o, stride, 1, 8, thresh, ithresh, hevThresh);
    }

    public static void HFilter8(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        FilterLoop26(u, o, 1, stride, 8, thresh, ithresh, hevThresh);
        FilterLoop26(v, o, 1, stride, 8, thresh, ithresh, hevThresh);
    }

    public static void VFilter8Inner(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        FilterLoop24(u, o + 4 * stride, stride, 1, 8, thresh, ithresh, hevThresh);
        FilterLoop24(v, o + 4 * stride, stride, 1, 8, thresh, ithresh, hevThresh);
    }

    public static void HFilter8Inner(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        FilterLoop24(u, o + 4, 1, stride, 8, thresh, ithresh, hevThresh);
        FilterLoop24(v, o + 4, 1, stride, 8, thresh, ithresh, hevThresh);
    }
}
