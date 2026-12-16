// Ported from libwebp 1.6.0 src/dsp/enc.c (the portable C versions) and src/dsp/quant.h.
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The encoder's pixel kernels: forward transforms, the prediction of every intra mode into
/// libwebp's prediction cache, distortion metrics and quantisation. The inverse transforms are the
/// decoder's (<see cref="Vp8Dsp"/>), so the encoder reconstructs exactly what a decoder will.
/// </summary>
/// <remarks>
/// libwebp's SIMD versions are bit exact with these portable ones. Blocks are addressed as a span
/// and an offset with stride <see cref="Bps"/>, like libwebp's pointers into its work buffers.
/// </remarks>
internal static class Vp8EncoderDsp
{
    public const int Bps = Vp8Dsp.Bps;

    // Layout of the prediction cache (libwebp's yuv_p): the four 16x16 luma predictions, the four
    // chroma predictions (U and V side by side), then the ten 4x4 predictions and a scratch block.
    public const int I16DC16 = 0;
    public const int I16TM16 = I16DC16 + 16;
    public const int I16VE16 = 16 * Bps;
    public const int I16HE16 = I16VE16 + 16;
    public const int C8DC8 = 2 * 16 * Bps;
    public const int C8TM8 = C8DC8 + 16;
    public const int C8VE8 = 2 * 16 * Bps + 8 * Bps;
    public const int C8HE8 = C8VE8 + 16;
    public const int I4DC4 = 3 * 16 * Bps;
    public const int I4HD4 = 3 * 16 * Bps + 4 * Bps;
    public const int I4TMP = I4HD4 + 8;
    public const int PredSize = 32 * Bps + 16 * Bps + 8 * Bps;

    /// <summary>Offsets of the 16x16 and chroma predictions, indexed by mode (DC, TM, V, H).</summary>
    public static ReadOnlySpan<ushort> I16ModeOffsets => [I16DC16, I16TM16, I16VE16, I16HE16];

    public static ReadOnlySpan<ushort> UvModeOffsets => [C8DC8, C8TM8, C8VE8, C8HE8];

    /// <summary>Offsets of the ten 4x4 predictions, indexed by B_DC_PRED to B_HU_PRED.</summary>
    public static ReadOnlySpan<ushort> I4ModeOffsets =>
        [I4DC4, I4DC4 + 4, I4DC4 + 8, I4DC4 + 12, I4DC4 + 16, I4DC4 + 20, I4DC4 + 24, I4DC4 + 28, I4HD4, I4HD4 + 4];

    /// <summary>Top-left offsets of the 16 luma blocks, then the 4 U and 4 V blocks (VP8DspScan).</summary>
    public static ReadOnlySpan<ushort> Scan =>
    [
        0 + 0 * Bps, 4 + 0 * Bps, 8 + 0 * Bps, 12 + 0 * Bps,
        0 + 4 * Bps, 4 + 4 * Bps, 8 + 4 * Bps, 12 + 4 * Bps,
        0 + 8 * Bps, 4 + 8 * Bps, 8 + 8 * Bps, 12 + 8 * Bps,
        0 + 12 * Bps, 4 + 12 * Bps, 8 + 12 * Bps, 12 + 12 * Bps,
        0 + 0 * Bps, 4 + 0 * Bps, 0 + 4 * Bps, 4 + 4 * Bps,
        8 + 0 * Bps, 12 + 0 * Bps, 8 + 4 * Bps, 12 + 4 * Bps,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clip8(int v) => (v & ~0xFF) == 0 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

    // ---------------------------------------------------------------- transforms

    /// <summary>Forward DCT of the 4x4 difference src - ref (FTransform_C).</summary>
    public static void FTransform(ReadOnlySpan<byte> src, int srcOff, ReadOnlySpan<byte> reference, int refOff, Span<short> output) =>
        FTransform(src, srcOff, reference, refOff, output, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void FTransform(ReadOnlySpan<byte> src, int srcOff, ReadOnlySpan<byte> reference, int refOff, Span<short> output, bool vectorised)
    {
        if (vectorised)
        {
            FTransformVector(src, srcOff, reference, refOff, output);
            return;
        }

        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++, srcOff += Bps, refOff += Bps)
        {
            int d0 = src[srcOff] - reference[refOff];
            int d1 = src[srcOff + 1] - reference[refOff + 1];
            int d2 = src[srcOff + 2] - reference[refOff + 2];
            int d3 = src[srcOff + 3] - reference[refOff + 3];
            int a0 = d0 + d3;
            int a1 = d1 + d2;
            int a2 = d1 - d2;
            int a3 = d0 - d3;
            tmp[0 + i * 4] = (a0 + a1) * 8;
            tmp[1 + i * 4] = (a2 * 2217 + a3 * 5352 + 1812) >> 9;
            tmp[2 + i * 4] = (a0 - a1) * 8;
            tmp[3 + i * 4] = (a3 * 2217 - a2 * 5352 + 937) >> 9;
        }

        for (int i = 0; i < 4; i++)
        {
            int a0 = tmp[0 + i] + tmp[12 + i];
            int a1 = tmp[4 + i] + tmp[8 + i];
            int a2 = tmp[4 + i] - tmp[8 + i];
            int a3 = tmp[0 + i] - tmp[12 + i];
            output[0 + i] = (short)((a0 + a1 + 7) >> 4);
            output[4 + i] = (short)(((a2 * 2217 + a3 * 5352 + 12000) >> 16) + (a3 != 0 ? 1 : 0));
            output[8 + i] = (short)((a0 - a1 + 7) >> 4);
            output[12 + i] = (short)((a3 * 2217 - a2 * 5352 + 51000) >> 16);
        }
    }

    /// <summary>
    /// <see cref="FTransform(ReadOnlySpan{byte}, int, ReadOnlySpan{byte}, int, Span{short}, bool)"/>
    /// with the four rows in the lanes of a vector. A row's four bytes load as one 32-bit lane, so
    /// shifting the lanes gives each column across the rows and the row pass is plain lane
    /// arithmetic; the results are then turned so that the column pass is too.
    /// </summary>
    private static void FTransformVector(ReadOnlySpan<byte> src, int srcOff, ReadOnlySpan<byte> reference, int refOff, Span<short> output)
    {
        var s = Vector128.Create(
            MemoryMarshal.Read<uint>(src.Slice(srcOff, 4)), MemoryMarshal.Read<uint>(src.Slice(srcOff + Bps, 4)),
            MemoryMarshal.Read<uint>(src.Slice(srcOff + 2 * Bps, 4)), MemoryMarshal.Read<uint>(src.Slice(srcOff + 3 * Bps, 4)));
        var r = Vector128.Create(
            MemoryMarshal.Read<uint>(reference.Slice(refOff, 4)), MemoryMarshal.Read<uint>(reference.Slice(refOff + Bps, 4)),
            MemoryMarshal.Read<uint>(reference.Slice(refOff + 2 * Bps, 4)), MemoryMarshal.Read<uint>(reference.Slice(refOff + 3 * Bps, 4)));
        var low = Vector128.Create(0xFFu);
        var d0 = ((s & low) - (r & low)).AsInt32();
        var d1 = (((s >> 8) & low) - ((r >> 8) & low)).AsInt32();
        var d2 = (((s >> 16) & low) - ((r >> 16) & low)).AsInt32();
        var d3 = ((s >> 24) - (r >> 24)).AsInt32();

        var a0 = d0 + d3;
        var a1 = d1 + d2;
        var a2 = d1 - d2;
        var a3 = d0 - d3;
        var t0 = (a0 + a1) << 3;
        var t1 = (a2 * 2217 + a3 * 5352 + Vector128.Create(1812)) >> 9;
        var t2 = (a0 - a1) << 3;
        var t3 = (a3 * 2217 - a2 * 5352 + Vector128.Create(937)) >> 9;

        // Turn the four vectors (one per result, a lane per row) into one per row.
        Transpose(t0, t1, t2, t3, out var p0, out var p1, out var p2, out var p3);

        a0 = p0 + p3;
        a1 = p1 + p2;
        a2 = p1 - p2;
        a3 = p0 - p3;
        var o0 = (a0 + a1 + Vector128.Create(7)) >> 4;

        // One more where a3 is not zero: one, less one where it is.
        var o1 = ((a2 * 2217 + a3 * 5352 + Vector128.Create(12000)) >> 16) + Vector128<int>.One + Vector128.Equals(a3, Vector128<int>.Zero);
        var o2 = (a0 - a1 + Vector128.Create(7)) >> 4;
        var o3 = (a3 * 2217 - a2 * 5352 + Vector128.Create(51000)) >> 16;

        ref short target = ref MemoryMarshal.GetReference(output[..16]);
        Vector128.Narrow(o0, o1).StoreUnsafe(ref target);
        Vector128.Narrow(o2, o3).StoreUnsafe(ref target, 8);
    }

    /// <summary>
    /// Turns four vectors of four into the four vectors of their first, second, third and fourth
    /// lanes, with 64-bit masks and shifts: the vector API has no two-source shuffle.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(Vector128<int> v0, Vector128<int> v1, Vector128<int> v2, Vector128<int> v3,
        out Vector128<int> t0, out Vector128<int> t1, out Vector128<int> t2, out Vector128<int> t3)
    {
        var even = Vector128.Create(0x00000000FFFFFFFFul);
        var low01 = (v0.AsUInt64() & even) | (v1.AsUInt64() << 32);
        var high01 = (v0.AsUInt64() >> 32) | (v1.AsUInt64() & ~even);
        var low23 = (v2.AsUInt64() & even) | (v3.AsUInt64() << 32);
        var high23 = (v2.AsUInt64() >> 32) | (v3.AsUInt64() & ~even);
        t0 = Vector128.Create(low01.ToScalar(), low23.ToScalar()).AsInt32();
        t1 = Vector128.Create(high01.ToScalar(), high23.ToScalar()).AsInt32();
        t2 = Vector128.Create(low01.GetElement(1), low23.GetElement(1)).AsInt32();
        t3 = Vector128.Create(high01.GetElement(1), high23.GetElement(1)).AsInt32();
    }

    /// <summary>Two horizontally adjacent blocks, into output[0..15] and output[16..31].</summary>
    public static void FTransform2(ReadOnlySpan<byte> src, int srcOff, ReadOnlySpan<byte> reference, int refOff, Span<short> output)
    {
        FTransform(src, srcOff, reference, refOff, output);
        FTransform(src, srcOff + 4, reference, refOff + 4, output[16..]);
    }

    /// <summary>
    /// Forward Walsh-Hadamard transform of the sixteen luma DCs, read from every 16th coefficient
    /// of <paramref name="input"/> (FTransformWHT_C).
    /// </summary>
    public static void FTransformWht(ReadOnlySpan<short> input, Span<short> output)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0, at = 0; i < 4; i++, at += 64)
        {
            int a0 = input[at + 0 * 16] + input[at + 2 * 16];
            int a1 = input[at + 1 * 16] + input[at + 3 * 16];
            int a2 = input[at + 1 * 16] - input[at + 3 * 16];
            int a3 = input[at + 0 * 16] - input[at + 2 * 16];
            tmp[0 + i * 4] = a0 + a1;
            tmp[1 + i * 4] = a3 + a2;
            tmp[2 + i * 4] = a3 - a2;
            tmp[3 + i * 4] = a0 - a1;
        }

        for (int i = 0; i < 4; i++)
        {
            int a0 = tmp[0 + i] + tmp[8 + i];
            int a1 = tmp[4 + i] + tmp[12 + i];
            int a2 = tmp[4 + i] - tmp[12 + i];
            int a3 = tmp[0 + i] - tmp[8 + i];
            int b0 = a0 + a1;
            int b1 = a3 + a2;
            int b2 = a3 - a2;
            int b3 = a0 - a1;
            output[0 + i] = (short)(b0 >> 1);
            output[4 + i] = (short)(b1 >> 1);
            output[8 + i] = (short)(b2 >> 1);
            output[12 + i] = (short)(b3 >> 1);
        }
    }

    /// <summary>
    /// Inverse DCT of one block (two side by side when <paramref name="two"/> is set) added to the
    /// prediction at <paramref name="refOff"/>, written at <paramref name="dstOff"/> (ITransform_C).
    /// The prediction is copied first and the decoder's in place transform applied, which is the
    /// same arithmetic.
    /// </summary>
    public static void ITransform(ReadOnlySpan<byte> reference, int refOff, ReadOnlySpan<short> input, Span<byte> dst, int dstOff, bool two) =>
        ITransform(reference, refOff, input, dst, dstOff, two, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void ITransform(ReadOnlySpan<byte> reference, int refOff, ReadOnlySpan<short> input, Span<byte> dst, int dstOff, bool two, bool vectorised)
    {
        if (vectorised)
        {
            ITransformVector(reference, refOff, input, dst, dstOff);
            if (two)
                ITransformVector(reference, refOff + 4, input[16..], dst, dstOff + 4);
            return;
        }

        int width = two ? 8 : 4;
        for (int y = 0; y < 4; y++)
            reference.Slice(refOff + y * Bps, width).CopyTo(dst[(dstOff + y * Bps)..]);
        Vp8Dsp.Transform(input, dst, dstOff, two);
    }

    /// <summary>
    /// The decoder's inverse DCT (<see cref="Vp8Dsp.TransformOne"/>) of one block added to its
    /// prediction, with a vector per coefficient row: the column pass is lane arithmetic, the
    /// results are turned for the row pass, and each output column comes out as a lane per row,
    /// which packs straight into the four bytes of each row.
    /// </summary>
    private static void ITransformVector(ReadOnlySpan<byte> reference, int refOff, ReadOnlySpan<short> input, Span<byte> dst, int dstOff)
    {
        ref short coefficients = ref MemoryMarshal.GetReference(input[..16]);
        var low = Vector128.LoadUnsafe(ref coefficients);
        var high = Vector128.LoadUnsafe(ref coefficients, 8);
        var r0 = Vector128.WidenLower(low);
        var r1 = Vector128.WidenUpper(low);
        var r2 = Vector128.WidenLower(high);
        var r3 = Vector128.WidenUpper(high);

        var a = r0 + r2;
        var b = r0 - r2;
        var c = Mul2(r1) - Mul1(r3);
        var d = Mul1(r1) + Mul2(r3);
        Transpose(a + d, b + c, b - c, a - d, out var q0, out var q1, out var q2, out var q3);

        // The rounding of the final >> 3 is folded into dc.
        var dc = q0 + Vector128.Create(4);
        a = dc + q2;
        b = dc - q2;
        c = Mul2(q1) - Mul1(q3);
        d = Mul1(q1) + Mul2(q3);

        // The prediction's rows load as one 32-bit lane each, so shifting gives its columns.
        var prediction = Vector128.Create(
            MemoryMarshal.Read<uint>(reference.Slice(refOff, 4)), MemoryMarshal.Read<uint>(reference.Slice(refOff + Bps, 4)),
            MemoryMarshal.Read<uint>(reference.Slice(refOff + 2 * Bps, 4)), MemoryMarshal.Read<uint>(reference.Slice(refOff + 3 * Bps, 4))).AsInt32();
        var byteMask = Vector128.Create(0xFF);
        var rows = Clip8((prediction & byteMask) + ((a + d) >> 3))
            | Clip8(((prediction >>> 8) & byteMask) + ((b + c) >> 3)) << 8
            | Clip8(((prediction >>> 16) & byteMask) + ((b - c) >> 3)) << 16
            | Clip8((prediction >>> 24) + ((a - d) >> 3)) << 24;

        MemoryMarshal.Write(dst.Slice(dstOff, 4), rows.GetElement(0));
        MemoryMarshal.Write(dst.Slice(dstOff + Bps, 4), rows.GetElement(1));
        MemoryMarshal.Write(dst.Slice(dstOff + 2 * Bps, 4), rows.GetElement(2));
        MemoryMarshal.Write(dst.Slice(dstOff + 3 * Bps, 4), rows.GetElement(3));
    }

    // The fixed point multipliers of the inverse DCT, as Vp8Dsp has them.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mul1(Vector128<int> v) => ((v * 20091) >> 16) + v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mul2(Vector128<int> v) => (v * 35468) >> 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Clip8(Vector128<int> v) => Vector128.Min(Vector128.Max(v, Vector128<int>.Zero), Vector128.Create(255));

    // ---------------------------------------------------------------- intra predictions

    private static void Fill(Span<byte> dst, int o, byte value, int size)
    {
        for (int j = 0; j < size; j++)
            dst.Slice(o + j * Bps, size).Fill(value);
    }

    // 'top' holds the samples above, 'left' the corner at [0] and the samples to the left from [1].
    private static void VerticalPred(Span<byte> dst, int o, ReadOnlySpan<byte> top, bool hasTop, int size)
    {
        if (hasTop)
        {
            for (int j = 0; j < size; j++)
                top[..size].CopyTo(dst[(o + j * Bps)..]);
        }
        else
        {
            Fill(dst, o, 127, size);
        }
    }

    private static void HorizontalPred(Span<byte> dst, int o, ReadOnlySpan<byte> left, bool hasLeft, int size)
    {
        if (hasLeft)
        {
            for (int j = 0; j < size; j++)
                dst.Slice(o + j * Bps, size).Fill(left[1 + j]);
        }
        else
        {
            Fill(dst, o, 129, size);
        }
    }

    private static void TrueMotion(Span<byte> dst, int o, ReadOnlySpan<byte> left, bool hasLeft, ReadOnlySpan<byte> top, bool hasTop, int size)
    {
        if (hasLeft)
        {
            if (hasTop)
            {
                int corner = left[0];
                for (int y = 0; y < size; y++)
                {
                    int row = o + y * Bps;
                    int l = left[1 + y] - corner;
                    for (int x = 0; x < size; x++)
                        dst[row + x] = Clip8(top[x] + l);
                }
            }
            else
            {
                HorizontalPred(dst, o, left, true, size);
            }
        }
        else if (hasTop)
        {
            // Without left samples (129) and with the corner at 129 too, TM is a vertical copy.
            VerticalPred(dst, o, top, true, size);
        }
        else
        {
            Fill(dst, o, 129, size);
        }
    }

    private static void DcMode(Span<byte> dst, int o, ReadOnlySpan<byte> left, bool hasLeft, ReadOnlySpan<byte> top, bool hasTop, int size, int round, int shift)
    {
        int dc = 0;
        if (hasTop)
        {
            for (int j = 0; j < size; j++)
                dc += top[j];
            if (hasLeft)
            {
                for (int j = 0; j < size; j++)
                    dc += left[1 + j];
            }
            else
            {
                dc += dc;
            }

            dc = (dc + round) >> shift;
        }
        else if (hasLeft)
        {
            for (int j = 0; j < size; j++)
                dc += left[1 + j];
            dc += dc;
            dc = (dc + round) >> shift;
        }
        else
        {
            dc = 0x80;
        }

        Fill(dst, o, (byte)dc, size);
    }

    /// <summary>
    /// The four 16x16 predictions (Intra16Preds_C). <paramref name="left"/> is the corner then 16
    /// samples; <paramref name="top"/> 16 samples. A missing side gives libwebp's 127 / 129 borders.
    /// </summary>
    public static void PredictLuma16(Span<byte> dst, int o, ReadOnlySpan<byte> left, bool hasLeft, ReadOnlySpan<byte> top, bool hasTop)
    {
        DcMode(dst, o + I16DC16, left, hasLeft, top, hasTop, 16, 16, 5);
        VerticalPred(dst, o + I16VE16, top, hasTop, 16);
        HorizontalPred(dst, o + I16HE16, left, hasLeft, 16);
        TrueMotion(dst, o + I16TM16, left, hasLeft, top, hasTop, 16);
    }

    /// <summary>
    /// The four chroma predictions for U and V (IntraChromaPreds_C). <paramref name="left"/> is the
    /// U corner and 8 U samples, then from [16] the V corner and 8 V samples; <paramref name="top"/>
    /// is 8 U then 8 V samples.
    /// </summary>
    public static void PredictChroma8(Span<byte> dst, int o, ReadOnlySpan<byte> left, bool hasLeft, ReadOnlySpan<byte> top, bool hasTop)
    {
        for (int ch = 0; ch < 2; ch++)
        {
            var l = hasLeft ? left[(16 * ch)..] : left;
            var t = hasTop ? top[(8 * ch)..] : top;
            int at = o + 8 * ch;
            DcMode(dst, at + C8DC8, l, hasLeft, t, hasTop, 8, 8, 4);
            VerticalPred(dst, at + C8VE8, t, hasTop, 8);
            HorizontalPred(dst, at + C8HE8, l, hasLeft, 8);
            TrueMotion(dst, at + C8TM8, l, hasLeft, t, hasTop, 8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Avg2(int a, int b) => (byte)((a + b + 1) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> d, int o, int x, int y, byte v) => d[o + x + y * Bps] = v;

    /// <summary>
    /// The ten 4x4 predictions (Intra4Preds_C). <paramref name="b"/>[<paramref name="t"/>] is the
    /// first sample above the block: left samples at t - 2 down to t - 5, the corner at t - 1, the
    /// top at t to t + 3 and the top right at t + 4 to t + 7.
    /// </summary>
    public static void PredictLuma4(Span<byte> dst, int o, ReadOnlySpan<byte> b, int t)
    {
        int x0 = b[t - 1], i = b[t - 2], j = b[t - 3], k = b[t - 4], l = b[t - 5];
        int a = b[t], bb = b[t + 1], c = b[t + 2], d = b[t + 3];
        int e = b[t + 4], f = b[t + 5], g = b[t + 6], h = b[t + 7];

        // DC4
        int dc = 4;
        for (int n = 0; n < 4; n++)
            dc += b[t + n] + b[t - 5 + n];
        Fill(dst, o + I4ModeOffsets[Vp8Dsp.BDcPred], (byte)(dc >> 3), 4);

        // TM4
        int tm = o + I4ModeOffsets[Vp8Dsp.BTmPred];
        for (int y = 0; y < 4; y++)
        {
            int left = b[t - 2 - y] - x0;
            for (int x = 0; x < 4; x++)
                dst[tm + y * Bps + x] = Clip8(b[t + x] + left);
        }

        // VE4
        int ve = o + I4ModeOffsets[Vp8Dsp.BVePred];
        byte v0 = Avg3(x0, a, bb), v1 = Avg3(a, bb, c), v2 = Avg3(bb, c, d), v3 = Avg3(c, d, e);
        for (int y = 0; y < 4; y++)
        {
            Put(dst, ve, 0, y, v0);
            Put(dst, ve, 1, y, v1);
            Put(dst, ve, 2, y, v2);
            Put(dst, ve, 3, y, v3);
        }

        // HE4
        int he = o + I4ModeOffsets[Vp8Dsp.BHePred];
        dst.Slice(he, 4).Fill(Avg3(x0, i, j));
        dst.Slice(he + Bps, 4).Fill(Avg3(i, j, k));
        dst.Slice(he + 2 * Bps, 4).Fill(Avg3(j, k, l));
        dst.Slice(he + 3 * Bps, 4).Fill(Avg3(k, l, l));

        // RD4
        int rd = o + I4ModeOffsets[Vp8Dsp.BRdPred];
        Put(dst, rd, 0, 3, Avg3(j, k, l));
        byte v = Avg3(i, j, k);
        Put(dst, rd, 0, 2, v); Put(dst, rd, 1, 3, v);
        v = Avg3(x0, i, j);
        Put(dst, rd, 0, 1, v); Put(dst, rd, 1, 2, v); Put(dst, rd, 2, 3, v);
        v = Avg3(a, x0, i);
        Put(dst, rd, 0, 0, v); Put(dst, rd, 1, 1, v); Put(dst, rd, 2, 2, v); Put(dst, rd, 3, 3, v);
        v = Avg3(bb, a, x0);
        Put(dst, rd, 1, 0, v); Put(dst, rd, 2, 1, v); Put(dst, rd, 3, 2, v);
        v = Avg3(c, bb, a);
        Put(dst, rd, 2, 0, v); Put(dst, rd, 3, 1, v);
        Put(dst, rd, 3, 0, Avg3(d, c, bb));

        // VR4
        int vr = o + I4ModeOffsets[Vp8Dsp.BVrPred];
        v = Avg2(x0, a);
        Put(dst, vr, 0, 0, v); Put(dst, vr, 1, 2, v);
        v = Avg2(a, bb);
        Put(dst, vr, 1, 0, v); Put(dst, vr, 2, 2, v);
        v = Avg2(bb, c);
        Put(dst, vr, 2, 0, v); Put(dst, vr, 3, 2, v);
        Put(dst, vr, 3, 0, Avg2(c, d));
        Put(dst, vr, 0, 3, Avg3(k, j, i));
        Put(dst, vr, 0, 2, Avg3(j, i, x0));
        v = Avg3(i, x0, a);
        Put(dst, vr, 0, 1, v); Put(dst, vr, 1, 3, v);
        v = Avg3(x0, a, bb);
        Put(dst, vr, 1, 1, v); Put(dst, vr, 2, 3, v);
        v = Avg3(a, bb, c);
        Put(dst, vr, 2, 1, v); Put(dst, vr, 3, 3, v);
        Put(dst, vr, 3, 1, Avg3(bb, c, d));

        // LD4
        int ld = o + I4ModeOffsets[Vp8Dsp.BLdPred];
        Put(dst, ld, 0, 0, Avg3(a, bb, c));
        v = Avg3(bb, c, d);
        Put(dst, ld, 1, 0, v); Put(dst, ld, 0, 1, v);
        v = Avg3(c, d, e);
        Put(dst, ld, 2, 0, v); Put(dst, ld, 1, 1, v); Put(dst, ld, 0, 2, v);
        v = Avg3(d, e, f);
        Put(dst, ld, 3, 0, v); Put(dst, ld, 2, 1, v); Put(dst, ld, 1, 2, v); Put(dst, ld, 0, 3, v);
        v = Avg3(e, f, g);
        Put(dst, ld, 3, 1, v); Put(dst, ld, 2, 2, v); Put(dst, ld, 1, 3, v);
        v = Avg3(f, g, h);
        Put(dst, ld, 3, 2, v); Put(dst, ld, 2, 3, v);
        Put(dst, ld, 3, 3, Avg3(g, h, h));

        // VL4
        int vl = o + I4ModeOffsets[Vp8Dsp.BVlPred];
        Put(dst, vl, 0, 0, Avg2(a, bb));
        v = Avg2(bb, c);
        Put(dst, vl, 1, 0, v); Put(dst, vl, 0, 2, v);
        v = Avg2(c, d);
        Put(dst, vl, 2, 0, v); Put(dst, vl, 1, 2, v);
        v = Avg2(d, e);
        Put(dst, vl, 3, 0, v); Put(dst, vl, 2, 2, v);
        Put(dst, vl, 0, 1, Avg3(a, bb, c));
        v = Avg3(bb, c, d);
        Put(dst, vl, 1, 1, v); Put(dst, vl, 0, 3, v);
        v = Avg3(c, d, e);
        Put(dst, vl, 2, 1, v); Put(dst, vl, 1, 3, v);
        v = Avg3(d, e, f);
        Put(dst, vl, 3, 1, v); Put(dst, vl, 2, 3, v);
        Put(dst, vl, 3, 2, Avg3(e, f, g));
        Put(dst, vl, 3, 3, Avg3(f, g, h));

        // HD4
        int hd = o + I4ModeOffsets[Vp8Dsp.BHdPred];
        v = Avg2(i, x0);
        Put(dst, hd, 0, 0, v); Put(dst, hd, 2, 1, v);
        v = Avg2(j, i);
        Put(dst, hd, 0, 1, v); Put(dst, hd, 2, 2, v);
        v = Avg2(k, j);
        Put(dst, hd, 0, 2, v); Put(dst, hd, 2, 3, v);
        Put(dst, hd, 0, 3, Avg2(l, k));
        Put(dst, hd, 3, 0, Avg3(a, bb, c));
        Put(dst, hd, 2, 0, Avg3(x0, a, bb));
        v = Avg3(i, x0, a);
        Put(dst, hd, 1, 0, v); Put(dst, hd, 3, 1, v);
        v = Avg3(j, i, x0);
        Put(dst, hd, 1, 1, v); Put(dst, hd, 3, 2, v);
        v = Avg3(k, j, i);
        Put(dst, hd, 1, 2, v); Put(dst, hd, 3, 3, v);
        Put(dst, hd, 1, 3, Avg3(l, k, j));

        // HU4
        int hu = o + I4ModeOffsets[Vp8Dsp.BHuPred];
        Put(dst, hu, 0, 0, Avg2(i, j));
        v = Avg2(j, k);
        Put(dst, hu, 2, 0, v); Put(dst, hu, 0, 1, v);
        v = Avg2(k, l);
        Put(dst, hu, 2, 1, v); Put(dst, hu, 0, 2, v);
        Put(dst, hu, 1, 0, Avg3(i, j, k));
        v = Avg3(j, k, l);
        Put(dst, hu, 3, 0, v); Put(dst, hu, 1, 1, v);
        v = Avg3(k, l, l);
        Put(dst, hu, 3, 1, v); Put(dst, hu, 1, 2, v);
        byte last = (byte)l;
        Put(dst, hu, 3, 2, last); Put(dst, hu, 2, 2, last);
        Put(dst, hu, 0, 3, last); Put(dst, hu, 1, 3, last); Put(dst, hu, 2, 3, last); Put(dst, hu, 3, 3, last);
    }

    // ---------------------------------------------------------------- metrics

    /// <summary>Sum of squared differences of a w x h block (GetSSE).</summary>
    public static int Sse(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, int w, int h) =>
        Sse(a, aOff, b, bOff, w, h, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector paths (blocks 4 by 4 and rows of 16) switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static int Sse(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, int w, int h, bool vectorised)
    {
        if (vectorised && w == 16)
        {
            var sum = Vector128<uint>.Zero;
            for (int y = 0; y < h; y++, aOff += Bps, bOff += Bps)
                sum += SquaredDifferences(Vector128.Create<byte>(a.Slice(aOff, 16)), Vector128.Create<byte>(b.Slice(bOff, 16)));
            return (int)Vector128.Sum(sum);
        }

        if (vectorised && w == 4 && h == 4)
        {
            // The four rows of each block in one vector.
            var blockA = Vector128.Create(
                MemoryMarshal.Read<uint>(a.Slice(aOff, 4)), MemoryMarshal.Read<uint>(a.Slice(aOff + Bps, 4)),
                MemoryMarshal.Read<uint>(a.Slice(aOff + 2 * Bps, 4)), MemoryMarshal.Read<uint>(a.Slice(aOff + 3 * Bps, 4))).AsByte();
            var blockB = Vector128.Create(
                MemoryMarshal.Read<uint>(b.Slice(bOff, 4)), MemoryMarshal.Read<uint>(b.Slice(bOff + Bps, 4)),
                MemoryMarshal.Read<uint>(b.Slice(bOff + 2 * Bps, 4)), MemoryMarshal.Read<uint>(b.Slice(bOff + 3 * Bps, 4))).AsByte();
            return (int)Vector128.Sum(SquaredDifferences(blockA, blockB));
        }

        int count = 0;
        for (int y = 0; y < h; y++, aOff += Bps, bOff += Bps)
        {
            for (int x = 0; x < w; x++)
            {
                int diff = a[aOff + x] - b[bOff + x];
                count += diff * diff;
            }
        }

        return count;
    }

    /// <summary>The squares of the sixteen byte differences, summed four to a 32-bit lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> SquaredDifferences(Vector128<byte> a, Vector128<byte> b)
    {
        // A difference's magnitude fits a byte and its square 16 bits.
        var difference = Vector128.Max(a, b) - Vector128.Min(a, b);
        var low = Vector128.WidenLower(difference);
        var high = Vector128.WidenUpper(difference);
        low *= low;
        high *= high;
        return Vector128.WidenLower(low) + Vector128.WidenUpper(low) + Vector128.WidenLower(high) + Vector128.WidenUpper(high);
    }

    /// <summary>Luma weights of the texture distortion (kWeightY).</summary>
    public static ReadOnlySpan<ushort> WeightY => [38, 32, 20, 9, 32, 28, 17, 7, 20, 17, 10, 4, 9, 7, 4, 2];

    // Weighted sum of the absolute Hadamard coefficients of a 4x4 block (TTransform).
    private static int TTransform(ReadOnlySpan<byte> input, int o, ReadOnlySpan<ushort> w)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++, o += Bps)
        {
            int a0 = input[o] + input[o + 2];
            int a1 = input[o + 1] + input[o + 3];
            int a2 = input[o + 1] - input[o + 3];
            int a3 = input[o] - input[o + 2];
            tmp[0 + i * 4] = a0 + a1;
            tmp[1 + i * 4] = a3 + a2;
            tmp[2 + i * 4] = a3 - a2;
            tmp[3 + i * 4] = a0 - a1;
        }

        int sum = 0;
        for (int i = 0; i < 4; i++)
        {
            int a0 = tmp[0 + i] + tmp[8 + i];
            int a1 = tmp[4 + i] + tmp[12 + i];
            int a2 = tmp[4 + i] - tmp[12 + i];
            int a3 = tmp[0 + i] - tmp[8 + i];
            int b0 = a0 + a1;
            int b1 = a3 + a2;
            int b2 = a3 - a2;
            int b3 = a0 - a1;
            sum += w[0 + i] * Math.Abs(b0);
            sum += w[4 + i] * Math.Abs(b1);
            sum += w[8 + i] * Math.Abs(b2);
            sum += w[12 + i] * Math.Abs(b3);
        }

        return sum;
    }

    /// <summary>Texture distortion of a 4x4 block (Disto4x4_C).</summary>
    public static int TDisto4x4(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, ReadOnlySpan<ushort> w) =>
        TDisto4x4(a, aOff, b, bOff, w, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static int TDisto4x4(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, ReadOnlySpan<ushort> w, bool vectorised)
    {
        if (vectorised)
            return TDisto4x4Vector(a, aOff, b, bOff, w);

        int sum1 = TTransform(a, aOff, w);
        int sum2 = TTransform(b, bOff, w);
        return Math.Abs(sum2 - sum1) >> 5;
    }

    /// <summary>
    /// <see cref="TDisto4x4(ReadOnlySpan{byte}, int, ReadOnlySpan{byte}, int, ReadOnlySpan{ushort}, bool)"/>
    /// with both blocks in one set of 16-bit lanes, the first block's row in the low four and the
    /// second's in the high four. The Hadamard transform is exact in integers, so it is taken
    /// down the columns first, where the rows are whole vectors, then along each row; and the
    /// difference of the two weighted sums is the weighted sum of the differences.
    /// </summary>
    private static int TDisto4x4Vector(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, ReadOnlySpan<ushort> w)
    {
        var row0 = TwoRows(a, aOff, b, bOff);
        var row1 = TwoRows(a, aOff + Bps, b, bOff + Bps);
        var row2 = TwoRows(a, aOff + 2 * Bps, b, bOff + 2 * Bps);
        var row3 = TwoRows(a, aOff + 3 * Bps, b, bOff + 3 * Bps);

        var a0 = row0 + row2;
        var a1 = row1 + row3;
        var a2 = row1 - row3;
        var a3 = row0 - row2;

        w = w[..16];
        var sum = WeightedDifference(a0 + a1, w)
            + WeightedDifference(a3 + a2, w[4..])
            + WeightedDifference(a3 - a2, w[8..])
            + WeightedDifference(a0 - a1, w[12..]);
        return Math.Abs(Vector128.Sum(sum)) >> 5;
    }

    /// <summary>Four pixels of each of two blocks, widened: the first block's in the low lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> TwoRows(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff)
    {
        ulong both = MemoryMarshal.Read<uint>(a.Slice(aOff, 4)) | (ulong)MemoryMarshal.Read<uint>(b.Slice(bOff, 4)) << 32;
        return Vector128.WidenLower(Vector128.CreateScalarUnsafe(both).AsByte()).AsInt16();
    }

    /// <summary>
    /// The row transform of one row of column sums of both blocks, then the weighted difference
    /// of the absolute coefficients, second block less first. <paramref name="weights"/> starts
    /// at the row's four weights.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> WeightedDifference(Vector128<short> row, ReadOnlySpan<ushort> weights)
    {
        // x0 + x2, x1 + x3, x0 - x2, x1 - x3 in each half: the row with its halves' pairs
        // swapped, plus or minus the row.
        var swapped = Vector128.Shuffle(row.AsByte(), Vector128.Create((byte)4, 5, 6, 7, 0, 1, 2, 3, 12, 13, 14, 15, 8, 9, 10, 11)).AsInt16();
        var negateUpperPair = Vector128.Create((short)0, 0, -1, -1, 0, 0, -1, -1);
        var pairs = swapped + ((row ^ negateUpperPair) - negateUpperPair);

        // Then the sums and differences of neighbours: coefficients 0, 3, 1 and 2 of the row.
        swapped = Vector128.Shuffle(pairs.AsByte(), Vector128.Create((byte)2, 3, 0, 1, 6, 7, 4, 5, 10, 11, 8, 9, 14, 15, 12, 13)).AsInt16();
        var negateOdd = Vector128.Create((short)0, -1, 0, -1, 0, -1, 0, -1);
        var coefficients = Vector128.Abs(swapped + ((pairs ^ negateOdd) - negateOdd));

        var weight = Vector128.WidenLower(Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(MemoryMarshal.AsBytes(weights[..4]))).AsUInt16()).AsInt32();
        weight = Vector128.Shuffle(weight, Vector128.Create(0, 3, 1, 2));
        return (Vector128.WidenUpper(coefficients) - Vector128.WidenLower(coefficients)) * weight;
    }

    /// <summary>Texture distortion of a 16x16 block (Disto16x16_C).</summary>
    public static int TDisto16x16(ReadOnlySpan<byte> a, int aOff, ReadOnlySpan<byte> b, int bOff, ReadOnlySpan<ushort> w)
    {
        int d = 0;
        for (int y = 0; y < 16 * Bps; y += 4 * Bps)
        {
            for (int x = 0; x < 16; x += 4)
                d += TDisto4x4(a, aOff + x + y, b, bOff + x + y, w);
        }

        return d;
    }

    public const int MaxCoeffThresh = 31;

    /// <summary>
    /// Histogram of the transformed residual of blocks [start, end) of <see cref="Scan"/>, reduced to
    /// its maximum count and its last non-empty bin (CollectHistogram_C, VP8SetHistogramData).
    /// </summary>
    public static (int MaxValue, int LastNonZero) CollectHistogram(ReadOnlySpan<byte> reference, int refOff, ReadOnlySpan<byte> pred, int predOff, int start, int end)
    {
        Span<int> distribution = stackalloc int[MaxCoeffThresh + 1];
        distribution.Clear();
        Span<short> output = stackalloc short[16];
        var scan = Scan;
        for (int j = start; j < end; j++)
        {
            FTransform(reference, refOff + scan[j], pred, predOff + scan[j], output);
            for (int k = 0; k < 16; k++)
            {
                int coefficient = output[k];
                int v = ((coefficient ^ (coefficient >> 31)) - (coefficient >> 31)) >> 3;
                distribution[Math.Min(v, MaxCoeffThresh)]++;
            }
        }

        int maxValue = 0, lastNonZero = 1;
        for (int k = 0; k <= MaxCoeffThresh; k++)
        {
            int value = distribution[k];
            if (value > 0)
            {
                if (value > maxValue)
                    maxValue = value;
                lastNonZero = k;
            }
        }

        return (maxValue, lastNonZero);
    }

    // ---------------------------------------------------------------- quantisation

    public const int QFix = 17;
    public const int MaxLevel = 2047;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int QuantDiv(uint n, uint iq, uint b) => (int)((n * iq + b) >> QFix);

    /// <summary>
    /// Quantises one block in zigzag order into <paramref name="output"/> and replaces
    /// <paramref name="input"/> with the dequantised values. Returns true when any level is non-zero
    /// (QuantizeBlock_C).
    /// </summary>
    public static bool QuantizeBlock(Span<short> input, Span<short> output, Vp8Matrix m) =>
        QuantizeBlock(input, output, m, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static bool QuantizeBlock(Span<short> input, Span<short> output, Vp8Matrix m, bool vectorised)
    {
        if (vectorised)
            return QuantizeBlockVector(input, output, m);

        var zigzag = Vp8Tables.Zigzag;
        int last = -1;
        for (int n = 0; n < 16; n++)
        {
            int j = zigzag[n];
            bool sign = input[j] < 0;
            uint coeff = (uint)((sign ? -input[j] : input[j]) + m.Sharpen[j]);
            if (coeff > m.ZThresh[j])
            {
                uint q = m.Q[j];
                int level = QuantDiv(coeff, m.IQ[j], m.Bias[j]);
                if (level > MaxLevel)
                    level = MaxLevel;
                if (sign)
                    level = -level;
                input[j] = (short)(level * (int)q);
                output[n] = (short)level;
                if (level != 0)
                    last = n;
            }
            else
            {
                output[n] = 0;
                input[j] = 0;
            }
        }

        return last >= 0;
    }

    /// <summary>
    /// <see cref="QuantizeBlock(Span{short}, Span{short}, Vp8Matrix, bool)"/> with four
    /// coefficients to a vector of 32-bit lanes, where the scalar form's products fit as they do
    /// there. Whether a coefficient passes its threshold is a mask, not a branch.
    /// </summary>
    private static bool QuantizeBlockVector(Span<short> input, Span<short> output, Vp8Matrix m)
    {
        // The slices check the lengths once; the loads and stores below go unchecked.
        ref short coefficients = ref MemoryMarshal.GetReference(input[..16]);
        ref short levels = ref MemoryMarshal.GetReference(output[..16]);
        ref ushort q = ref MemoryMarshal.GetReference(m.Q.AsSpan(0, 16));
        ref ushort iq = ref MemoryMarshal.GetReference(m.IQ.AsSpan(0, 16));
        ref ushort sharpen = ref MemoryMarshal.GetReference(m.Sharpen.AsSpan(0, 16));
        ref uint bias = ref MemoryMarshal.GetReference(m.Bias.AsSpan(0, 16));
        ref uint zthresh = ref MemoryMarshal.GetReference(m.ZThresh.AsSpan(0, 16));

        Quantize4(Vector128.WidenLower(Vector128.LoadUnsafe(ref coefficients)), Vector128.WidenLower(Vector128.LoadUnsafe(ref q)),
            Vector128.WidenLower(Vector128.LoadUnsafe(ref iq)), Vector128.WidenLower(Vector128.LoadUnsafe(ref sharpen)),
            Vector128.LoadUnsafe(ref bias), Vector128.LoadUnsafe(ref zthresh), out var level0, out var value0);
        Quantize4(Vector128.WidenUpper(Vector128.LoadUnsafe(ref coefficients)), Vector128.WidenUpper(Vector128.LoadUnsafe(ref q)),
            Vector128.WidenUpper(Vector128.LoadUnsafe(ref iq)), Vector128.WidenUpper(Vector128.LoadUnsafe(ref sharpen)),
            Vector128.LoadUnsafe(ref bias, 4), Vector128.LoadUnsafe(ref zthresh, 4), out var level1, out var value1);
        Quantize4(Vector128.WidenLower(Vector128.LoadUnsafe(ref coefficients, 8)), Vector128.WidenLower(Vector128.LoadUnsafe(ref q, 8)),
            Vector128.WidenLower(Vector128.LoadUnsafe(ref iq, 8)), Vector128.WidenLower(Vector128.LoadUnsafe(ref sharpen, 8)),
            Vector128.LoadUnsafe(ref bias, 8), Vector128.LoadUnsafe(ref zthresh, 8), out var level2, out var value2);
        Quantize4(Vector128.WidenUpper(Vector128.LoadUnsafe(ref coefficients, 8)), Vector128.WidenUpper(Vector128.LoadUnsafe(ref q, 8)),
            Vector128.WidenUpper(Vector128.LoadUnsafe(ref iq, 8)), Vector128.WidenUpper(Vector128.LoadUnsafe(ref sharpen, 8)),
            Vector128.LoadUnsafe(ref bias, 12), Vector128.LoadUnsafe(ref zthresh, 12), out var level3, out var value3);

        // The dequantised values go back in place; the levels go out in zigzag order.
        Vector128.Narrow(value0, value1).StoreUnsafe(ref coefficients);
        Vector128.Narrow(value2, value3).StoreUnsafe(ref coefficients, 8);
        var low = Vector128.Narrow(level0, level1);
        var high = Vector128.Narrow(level2, level3);

        // Zigzag is 0, 1, 4, 8, 5, 2, 3, 6, then 9, 12, 13, 10, 7, 11, 14, 15: each half comes
        // from its own half of the block but for one level, 8 in the first and 7 in the second.
        Vector128.Shuffle(low.AsByte(), Vector128.Create((byte)0, 1, 2, 3, 8, 9, 0x80, 0x80, 10, 11, 4, 5, 6, 7, 12, 13)).AsInt16()
            .WithElement(3, high.GetElement(0)).StoreUnsafe(ref levels);
        Vector128.Shuffle(high.AsByte(), Vector128.Create((byte)2, 3, 8, 9, 10, 11, 4, 5, 0x80, 0x80, 6, 7, 12, 13, 14, 15)).AsInt16()
            .WithElement(4, low.GetElement(7)).StoreUnsafe(ref levels, 8);
        return (low | high) != Vector128<short>.Zero;
    }

    /// <summary>One vector of <see cref="QuantizeBlockVector"/>: the signed levels and the values they dequantise to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Quantize4(Vector128<int> coefficients, Vector128<uint> q, Vector128<uint> iq, Vector128<uint> sharpen,
        Vector128<uint> bias, Vector128<uint> zthresh, out Vector128<int> levels, out Vector128<int> values)
    {
        var sign = coefficients >> 31;
        var coefficient = ((coefficients ^ sign) - sign).AsUInt32() + sharpen;
        var level = Vector128.Min((coefficient * iq + bias) >> QFix, Vector128.Create((uint)MaxLevel));
        level &= Vector128.GreaterThan(coefficient, zthresh);
        levels = (level.AsInt32() ^ sign) - sign;
        values = levels * q.AsInt32();
    }

    /// <summary>Two consecutive blocks; bit 0 and bit 1 of the result say which have levels (Quantize2Blocks_C).</summary>
    public static int Quantize2Blocks(Span<short> input, Span<short> output, Vp8Matrix m) =>
        (QuantizeBlock(input, output, m) ? 1 : 0) | (QuantizeBlock(input[16..], output[16..], m) ? 2 : 0);

    /// <summary>
    /// True when the blocks have at most <paramref name="thresh"/> non-zero AC levels in all (IsFlat_C).
    /// </summary>
    public static bool IsFlat(ReadOnlySpan<short> levels, int numBlocks, int thresh) =>
        IsFlat(levels, numBlocks, thresh, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static bool IsFlat(ReadOnlySpan<short> levels, int numBlocks, int thresh, bool vectorised)
    {
        if (vectorised)
        {
            // Count the non-zero levels of each block from two compares, the DC left out.
            ref short first = ref MemoryMarshal.GetReference(levels[..(16 * numBlocks)]);
            int count = 0;
            for (int b = 0; b < numBlocks; b++)
            {
                uint zeros = Vector128.Equals(Vector128.LoadUnsafe(ref first, (nuint)(16 * b)), Vector128<short>.Zero).ExtractMostSignificantBits()
                    | Vector128.Equals(Vector128.LoadUnsafe(ref first, (nuint)(16 * b + 8)), Vector128<short>.Zero).ExtractMostSignificantBits() << 8;
                count += BitOperations.PopCount(~zeros & 0xFFFE);
            }

            return count <= thresh;
        }

        int score = 0;
        for (int b = 0; b < numBlocks; b++)
        {
            for (int i = 1; i < 16; i++)
            {
                if (levels[16 * b + i] != 0 && ++score > thresh)
                    return false;
            }
        }

        return true;
    }

    /// <summary>True when every sample of the 16x16 block equals the first (IsFlatSource16).</summary>
    public static bool IsFlatSource16(ReadOnlySpan<byte> src, int o)
    {
        byte v = src[o];
        for (int y = 0; y < 16; y++)
        {
            if (src.Slice(o + y * Bps, 16).ContainsAnyExcept(v))
                return false;
        }

        return true;
    }
}

/// <summary>Quantisation steps, reciprocals and rounding of one block type in one segment (VP8Matrix).</summary>
internal sealed class Vp8Matrix
{
    public readonly ushort[] Q = new ushort[16];
    public readonly ushort[] IQ = new ushort[16];
    public readonly uint[] Bias = new uint[16];
    public readonly uint[] ZThresh = new uint[16];
    public readonly ushort[] Sharpen = new ushort[16];

    public void CopyFrom(Vp8Matrix other)
    {
        other.Q.CopyTo(Q, 0);
        other.IQ.CopyTo(IQ, 0);
        other.Bias.CopyTo(Bias, 0);
        other.ZThresh.CopyTo(ZThresh, 0);
        other.Sharpen.CopyTo(Sharpen, 0);
    }
}
