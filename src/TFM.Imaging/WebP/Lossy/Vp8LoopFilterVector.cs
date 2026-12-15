// The filters are libwebp's, from src/dsp/dec.c, as ported in Vp8Dsp.cs.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The normal VP8 loop filters of <see cref="Vp8Dsp"/>, eight positions along an edge at a time.
/// </summary>
/// <remarks>
/// Every sample is widened to a 16-bit lane and put through the scalar code's own arithmetic, in
/// which no intermediate value leaves the 16-bit range, so the results are the same bit for bit
/// without leaning on any one instruction set's saturating byte operations. The scalar code
/// decides per position whether to filter and which filter to use; here both filters are computed
/// for all eight positions and the decisions become masks.
/// </remarks>
internal static class Vp8LoopFilterVector
{
    /// <summary>Whether these filters should be used instead of the scalar ones.</summary>
    public static bool IsSupported => Vector128.IsHardwareAccelerated;

    /// <summary>The four samples each side of an edge, at eight positions along it.</summary>
    private struct Taps
    {
        public Vector128<short> P3, P2, P1, P0, Q0, Q1, Q2, Q3;
    }

    // ---------------------------------------------------------------- public filters

    /// <summary>Normal filter on the top macroblock edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void VFilter16(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh) =>
        AcrossRows16(p, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);

    /// <summary>Normal filter on the left macroblock edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void HFilter16(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        AcrossColumns(p, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
        AcrossColumns(p, o + 8 * stride, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
    }

    /// <summary>Normal filter on the three inner horizontal edges.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void VFilter16Inner(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        for (int k = 1; k <= 3; k++)
            AcrossRows16(p, o + 4 * k * stride, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
    }

    /// <summary>Normal filter on the three inner vertical edges.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void HFilter16Inner(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        for (int k = 1; k <= 3; k++)
        {
            AcrossColumns(p, o + 4 * k, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
            AcrossColumns(p, o + 4 * k + 8 * stride, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void VFilter8(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        AcrossRows8(u, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
        AcrossRows8(v, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void HFilter8(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        AcrossColumns(u, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
        AcrossColumns(v, o, stride, thresh, ithresh, hevThresh, macroblockEdge: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void VFilter8Inner(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        AcrossRows8(u, o + 4 * stride, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
        AcrossRows8(v, o + 4 * stride, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void HFilter8Inner(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh)
    {
        AcrossColumns(u, o + 4, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
        AcrossColumns(v, o + 4, stride, thresh, ithresh, hevThresh, macroblockEdge: false);
    }

    // ---------------------------------------------------------------- edges between rows

    /// <summary>Sixteen positions along the edge above row <paramref name="o"/>: the taps are whole rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AcrossRows16(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh, bool macroblockEdge)
    {
        var p3 = Vector128.Create<byte>(p.Slice(o - 4 * stride, 16));
        var p2 = Vector128.Create<byte>(p.Slice(o - 3 * stride, 16));
        var p1 = Vector128.Create<byte>(p.Slice(o - 2 * stride, 16));
        var p0 = Vector128.Create<byte>(p.Slice(o - stride, 16));
        var q0 = Vector128.Create<byte>(p.Slice(o, 16));
        var q1 = Vector128.Create<byte>(p.Slice(o + stride, 16));
        var q2 = Vector128.Create<byte>(p.Slice(o + 2 * stride, 16));
        var q3 = Vector128.Create<byte>(p.Slice(o + 3 * stride, 16));

        Taps low, high;
        low.P3 = Vector128.WidenLower(p3).AsInt16();
        low.P2 = Vector128.WidenLower(p2).AsInt16();
        low.P1 = Vector128.WidenLower(p1).AsInt16();
        low.P0 = Vector128.WidenLower(p0).AsInt16();
        low.Q0 = Vector128.WidenLower(q0).AsInt16();
        low.Q1 = Vector128.WidenLower(q1).AsInt16();
        low.Q2 = Vector128.WidenLower(q2).AsInt16();
        low.Q3 = Vector128.WidenLower(q3).AsInt16();
        high.P3 = Vector128.WidenUpper(p3).AsInt16();
        high.P2 = Vector128.WidenUpper(p2).AsInt16();
        high.P1 = Vector128.WidenUpper(p1).AsInt16();
        high.P0 = Vector128.WidenUpper(p0).AsInt16();
        high.Q0 = Vector128.WidenUpper(q0).AsInt16();
        high.Q1 = Vector128.WidenUpper(q1).AsInt16();
        high.Q2 = Vector128.WidenUpper(q2).AsInt16();
        high.Q3 = Vector128.WidenUpper(q3).AsInt16();

        // Not short-circuited: both halves must be filtered.
        bool changed = Filter(ref low, thresh, ithresh, hevThresh, macroblockEdge)
            | Filter(ref high, thresh, ithresh, hevThresh, macroblockEdge);
        if (!changed)
            return;

        if (macroblockEdge)
        {
            Vector128.Narrow(low.P2, high.P2).AsByte().CopyTo(p.Slice(o - 3 * stride, 16));
            Vector128.Narrow(low.Q2, high.Q2).AsByte().CopyTo(p.Slice(o + 2 * stride, 16));
        }

        Vector128.Narrow(low.P1, high.P1).AsByte().CopyTo(p.Slice(o - 2 * stride, 16));
        Vector128.Narrow(low.P0, high.P0).AsByte().CopyTo(p.Slice(o - stride, 16));
        Vector128.Narrow(low.Q0, high.Q0).AsByte().CopyTo(p.Slice(o, 16));
        Vector128.Narrow(low.Q1, high.Q1).AsByte().CopyTo(p.Slice(o + stride, 16));
    }

    /// <summary>Eight positions along the edge above row <paramref name="o"/> of a chroma plane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AcrossRows8(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh, bool macroblockEdge)
    {
        Taps taps;
        taps.P3 = Load8(p, o - 4 * stride);
        taps.P2 = Load8(p, o - 3 * stride);
        taps.P1 = Load8(p, o - 2 * stride);
        taps.P0 = Load8(p, o - stride);
        taps.Q0 = Load8(p, o);
        taps.Q1 = Load8(p, o + stride);
        taps.Q2 = Load8(p, o + 2 * stride);
        taps.Q3 = Load8(p, o + 3 * stride);

        if (!Filter(ref taps, thresh, ithresh, hevThresh, macroblockEdge))
            return;

        if (macroblockEdge)
        {
            Store8(p, o - 3 * stride, taps.P2);
            Store8(p, o + 2 * stride, taps.Q2);
        }

        Store8(p, o - 2 * stride, taps.P1);
        Store8(p, o - stride, taps.P0);
        Store8(p, o, taps.Q0);
        Store8(p, o + stride, taps.Q1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8(ReadOnlySpan<byte> p, int at) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(MemoryMarshal.Read<ulong>(p.Slice(at, 8))).AsByte()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8(Span<byte> p, int at, Vector128<short> samples) =>
        MemoryMarshal.Write(p.Slice(at, 8), Vector128.Narrow(samples, samples).AsUInt64().ToScalar());

    // ---------------------------------------------------------------- edges between columns

    /// <summary>
    /// Eight positions down the edge left of column <paramref name="o"/>, one per row. The taps of
    /// a position are eight neighbouring bytes of its row, so the eight rows are transposed into
    /// the eight tap vectors and, once filtered, back.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AcrossColumns(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh, bool macroblockEdge)
    {
        int at = o - 4;
        var rows01 = Vector128.Create(Row(p, at), Row(p, at + stride)).AsByte();
        var rows23 = Vector128.Create(Row(p, at + 2 * stride), Row(p, at + 3 * stride)).AsByte();
        var rows45 = Vector128.Create(Row(p, at + 4 * stride), Row(p, at + 5 * stride)).AsByte();
        var rows67 = Vector128.Create(Row(p, at + 6 * stride), Row(p, at + 7 * stride)).AsByte();

        // Each of these holds two columns: the first of the eight rows' bytes then the second.
        // A shuffle index with its top bit set gives zero, so the four parts can be ORed together.
        var columns01 =
            Vector128.Shuffle(rows01, Vector128.Create((byte)0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows23, Vector128.Create((byte)0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80)) |
            Vector128.Shuffle(rows67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9));
        var columns23 =
            Vector128.Shuffle(rows01, Vector128.Create((byte)2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows23, Vector128.Create((byte)0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80)) |
            Vector128.Shuffle(rows67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11));
        var columns45 =
            Vector128.Shuffle(rows01, Vector128.Create((byte)4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows23, Vector128.Create((byte)0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80)) |
            Vector128.Shuffle(rows67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13));
        var columns67 =
            Vector128.Shuffle(rows01, Vector128.Create((byte)6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows23, Vector128.Create((byte)0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(rows45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80)) |
            Vector128.Shuffle(rows67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15));

        Taps taps;
        taps.P3 = Vector128.WidenLower(columns01).AsInt16();
        taps.P2 = Vector128.WidenUpper(columns01).AsInt16();
        taps.P1 = Vector128.WidenLower(columns23).AsInt16();
        taps.P0 = Vector128.WidenUpper(columns23).AsInt16();
        taps.Q0 = Vector128.WidenLower(columns45).AsInt16();
        taps.Q1 = Vector128.WidenUpper(columns45).AsInt16();
        taps.Q2 = Vector128.WidenLower(columns67).AsInt16();
        taps.Q3 = Vector128.WidenUpper(columns67).AsInt16();

        if (!Filter(ref taps, thresh, ithresh, hevThresh, macroblockEdge))
            return;

        columns01 = Vector128.Narrow(taps.P3, taps.P2).AsByte();
        columns23 = Vector128.Narrow(taps.P1, taps.P0).AsByte();
        columns45 = Vector128.Narrow(taps.Q0, taps.Q1).AsByte();
        columns67 = Vector128.Narrow(taps.Q2, taps.Q3).AsByte();

        // The same transposition back: each result holds two rows.
        rows01 =
            Vector128.Shuffle(columns01, Vector128.Create((byte)0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns23, Vector128.Create((byte)0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9, 0x80, 0x80)) |
            Vector128.Shuffle(columns67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 1, 9));
        rows23 =
            Vector128.Shuffle(columns01, Vector128.Create((byte)2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns23, Vector128.Create((byte)0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11, 0x80, 0x80)) |
            Vector128.Shuffle(columns67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 2, 10, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 3, 11));
        rows45 =
            Vector128.Shuffle(columns01, Vector128.Create((byte)4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns23, Vector128.Create((byte)0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13, 0x80, 0x80)) |
            Vector128.Shuffle(columns67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 4, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 5, 13));
        rows67 =
            Vector128.Shuffle(columns01, Vector128.Create((byte)6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns23, Vector128.Create((byte)0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80, 0x80, 0x80)) |
            Vector128.Shuffle(columns45, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15, 0x80, 0x80)) |
            Vector128.Shuffle(columns67, Vector128.Create((byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 6, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 7, 15));

        StoreRows(p, at, stride, rows01);
        StoreRows(p, at + 2 * stride, stride, rows23);
        StoreRows(p, at + 4 * stride, stride, rows45);
        StoreRows(p, at + 6 * stride, stride, rows67);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Row(ReadOnlySpan<byte> p, int at) => MemoryMarshal.Read<ulong>(p.Slice(at, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRows(Span<byte> p, int at, int stride, Vector128<byte> rows)
    {
        var words = rows.AsUInt64();
        MemoryMarshal.Write(p.Slice(at, 8), words.ToScalar());
        MemoryMarshal.Write(p.Slice(at + stride, 8), words.GetElement(1));
    }

    // ---------------------------------------------------------------- the filters

    /// <summary>
    /// Filters eight positions in place and returns whether any of them changed. On a macroblock
    /// edge this is Vp8Dsp's FilterLoop26 (DoFilter2 where the edge variance is high, otherwise
    /// DoFilter6), on an inner edge its FilterLoop24 (DoFilter2 or DoFilter4).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Filter(ref Taps t, int thresh, int ithresh, int hevThresh, bool macroblockEdge)
    {
        var p1 = t.P1;
        var p0 = t.P0;
        var q0 = t.Q0;
        var q1 = t.Q1;

        // NeedsFilter2: the step across the edge is small, and so is every step beside it.
        var p1p0 = Vector128.Abs(p1 - p0);
        var q1q0 = Vector128.Abs(q1 - q0);
        var across = (Vector128.Abs(p0 - q0) << 2) + Vector128.Abs(p1 - q1);
        var beside = Vector128.Max(
            Vector128.Max(Vector128.Max(Vector128.Abs(t.P3 - t.P2), Vector128.Abs(t.P2 - p1)), p1p0),
            Vector128.Max(Vector128.Max(Vector128.Abs(t.Q3 - t.Q2), Vector128.Abs(t.Q2 - q1)), q1q0));
        var mask = Vector128.LessThanOrEqual(across, Vector128.Create((short)(2 * thresh + 1)))
            & Vector128.LessThanOrEqual(beside, Vector128.Create((short)ithresh));
        if (mask == Vector128<short>.Zero)
            return false;

        var hev = Vector128.GreaterThan(Vector128.Max(p1p0, q1q0), Vector128.Create((short)hevThresh));
        var step = q0 - p0;
        var step3 = step + step + step;
        var outer = Clamp(p1 - q1, -128, 127);
        var zero = Vector128<short>.Zero;
        var white = Vector128.Create((short)255);

        if (macroblockEdge)
        {
            // DoFilter2 where hev, DoFilter6 elsewhere. Both start from the same a.
            var a = step3 + outer;
            var a1 = Clamp((a + Vector128.Create((short)4)) >> 3, -16, 15);
            var a2 = Clamp((a + Vector128.Create((short)3)) >> 3, -16, 15);
            var w = Clamp(a, -128, 127);
            var round = Vector128.Create((short)63);
            var w1 = (w * Vector128.Create((short)27) + round) >> 7;
            var w2 = (w * Vector128.Create((short)18) + round) >> 7;
            var w3 = (w * Vector128.Create((short)9) + round) >> 7;

            var wide = Vector128.AndNot(mask, hev);
            w2 &= wide;
            w3 &= wide;
            t.P2 = Vector128.Min(Vector128.Max(t.P2 + w3, zero), white);
            t.P1 = Vector128.Min(Vector128.Max(p1 + w2, zero), white);
            t.P0 = Vector128.Min(Vector128.Max(p0 + (Vector128.ConditionalSelect(hev, a2, w1) & mask), zero), white);
            t.Q0 = Vector128.Min(Vector128.Max(q0 - (Vector128.ConditionalSelect(hev, a1, w1) & mask), zero), white);
            t.Q1 = Vector128.Min(Vector128.Max(q1 - w2, zero), white);
            t.Q2 = Vector128.Min(Vector128.Max(t.Q2 - w3, zero), white);
        }
        else
        {
            // DoFilter2 where hev, DoFilter4 elsewhere, which differ in whether a includes the
            // outer taps and whether p1 and q1 move.
            var a = step3 + (outer & hev);
            var a1 = Clamp((a + Vector128.Create((short)4)) >> 3, -16, 15);
            var a2 = Clamp((a + Vector128.Create((short)3)) >> 3, -16, 15);
            var a3 = ((a1 + Vector128.Create((short)1)) >> 1) & Vector128.AndNot(mask, hev);
            t.P1 = Vector128.Min(Vector128.Max(p1 + a3, zero), white);
            t.P0 = Vector128.Min(Vector128.Max(p0 + (a2 & mask), zero), white);
            t.Q0 = Vector128.Min(Vector128.Max(q0 - (a1 & mask), zero), white);
            t.Q1 = Vector128.Min(Vector128.Max(q1 - a3, zero), white);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> v, short min, short max) =>
        Vector128.Min(Vector128.Max(v, Vector128.Create(min)), Vector128.Create(max));
}
