using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.Gif;

/// <summary>
/// Takes a frame's rows in the order the LZW data carries them and puts each one where it belongs
/// on the canvas: undoing the interlace, clipping to the canvas, and packing the indices to the
/// output depth. Only the columns and rows that land on the canvas are touched.
/// </summary>
internal ref struct GifRowWriter
{
    private readonly Span<byte> _output;
    private readonly Span<byte> _canvasRow;
    private readonly int _stride;
    private readonly int _depth;
    private readonly int _left;
    private readonly int _top;
    private readonly int _canvasHeight;
    private readonly int _visibleWidth;
    private readonly int _visibleRows;
    private readonly int _frameHeight;
    private readonly bool _interlaced;
    private readonly bool _direct;
    private readonly bool _checkBeyond;
    private readonly byte _lastTableIndex;

    private int _y;
    private int _pass;
    private int _rowsSeen;
    private int _visibleRowsWritten;

    /// <remarks>
    /// <c>canvasRow</c> is a canvas wide row already holding the outside index, used to pack a
    /// frame row that does not span the canvas; empty when every frame row does or the depth is 8.
    /// <c>checkBeyond</c> says whether an index past the colour table is possible, so rows must be
    /// checked for one. It is not for a well formed file, whose code size matches its table, so the
    /// check costs nothing there.
    /// </remarks>
    public GifRowWriter(Span<byte> output, int stride, int depth, Span<byte> canvasRow, in GifLayout layout,
        bool interlaced, bool checkBeyond, int tableEntries)
    {
        _output = output;
        _stride = stride;
        _depth = depth;
        _canvasRow = canvasRow;
        _left = layout.Left;
        _top = layout.Top;
        _canvasHeight = layout.CanvasHeight;
        _visibleWidth = layout.VisibleWidth;
        _visibleRows = layout.VisibleRows;
        _frameHeight = layout.FrameHeight;
        _direct = layout.Left == 0 && layout.VisibleWidth == layout.CanvasWidth;
        _interlaced = interlaced;
        _checkBeyond = checkBeyond;
        _lastTableIndex = (byte)(tableEntries - 1);
    }

    /// <summary>Whether every row that lands on the canvas has been written.</summary>
    public readonly bool Done => _visibleRowsWritten == _visibleRows || _rowsSeen == _frameHeight;

    /// <summary>Whether a written row held an index past the colour table.</summary>
    public bool Beyond { get; private set; }

    /// <summary>The highest index past the colour table that was written, when <see cref="Beyond"/>.</summary>
    public int MaxBeyond { get; private set; }

    /// <summary>Writes the next frame row in stream order. <paramref name="row"/> starts at the frame's left edge.</summary>
    public void Write(ReadOnlySpan<byte> row)
    {
        if (_rowsSeen == _frameHeight)
            return;

        int canvasY = _top + _y;
        _rowsSeen++;
        Advance();
        if (canvasY >= _canvasHeight)
            return;

        _visibleRowsWritten++;
        var visible = row[.._visibleWidth];
        if (_checkBeyond && visible.IndexOfAnyExceptInRange((byte)0, _lastTableIndex) >= 0)
            NoteBeyond(visible);

        var target = _output.Slice(canvasY * _stride, _stride);
        if (_depth == 8)
        {
            visible.CopyTo(target[_left..]);
        }
        else if (_direct)
        {
            Pack(visible, target, _depth);
        }
        else
        {
            visible.CopyTo(_canvasRow[_left..]);
            Pack(_canvasRow, target, _depth);
        }
    }

    /// <summary>Packs one byte per index into rows of 1, 2 or 4 bits per index, most significant bits first.</summary>
    public static void Pack(ReadOnlySpan<byte> indices, Span<byte> target, int depth) =>
        Pack(indices, target, depth, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void Pack(ReadOnlySpan<byte> indices, Span<byte> target, int depth, bool vectorised)
    {
        int n = indices.Length;
        int i = 0;
        if (depth == 4 && vectorised)
            i = PackNibbles(indices, target);
        int o = i / 2;

        switch (depth)
        {
            case 1:
                for (; i + 8 <= n; i += 8)
                {
                    var s = indices.Slice(i, 8);
                    target[o++] = (byte)((s[0] << 7) | (s[1] << 6) | (s[2] << 5) | (s[3] << 4) |
                                         (s[4] << 3) | (s[5] << 2) | (s[6] << 1) | s[7]);
                }
                break;
            case 2:
                for (; i + 4 <= n; i += 4)
                {
                    var s = indices.Slice(i, 4);
                    target[o++] = (byte)((s[0] << 6) | (s[1] << 4) | (s[2] << 2) | s[3]);
                }
                break;
            case 4:
                for (; i + 2 <= n; i += 2)
                    target[o++] = (byte)((indices[i] << 4) | indices[i + 1]);
                break;
            default:
                indices.CopyTo(target);
                return;
        }

        if (i < n)
        {
            int last = 0;
            for (int shift = 8 - depth; i < n; i++, shift -= depth)
                last |= indices[i] << shift;
            target[o] = (byte)last;
        }
    }

    /// <summary>
    /// Packs sixteen indices a step to 4 bits each and returns how many it packed, leaving a tail
    /// shorter than sixteen. It is its own method so that it alone is compiled fully optimised
    /// on first use: a row writer is called once per row, too seldom to be optimised within the
    /// first images of a process.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int PackNibbles(ReadOnlySpan<byte> indices, Span<byte> target)
    {
        // Never past either span, whatever their lengths: sixteen indices make eight bytes.
        int count = Math.Min(indices.Length, 2 * target.Length);
        ref byte source = ref MemoryMarshal.GetReference(indices);
        ref byte packed = ref MemoryMarshal.GetReference(target);
        int i = 0;
        for (; i + 16 <= count; i += 16)
        {
            // The first of each pair, shifted up, ORed with the second.
            var pairs = Vector128.LoadUnsafe(ref source, (nuint)i);
            var first = Vector128.Shuffle(pairs, Vector128.Create((byte)0, 2, 4, 6, 8, 10, 12, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80));
            var second = Vector128.Shuffle(pairs, Vector128.Create((byte)1, 3, 5, 7, 9, 11, 13, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref packed, i / 2), ((first << 4) | second).AsUInt64().ToScalar());
        }

        return i;
    }

    private void Advance()
    {
        if (!_interlaced)
        {
            _y++;
            return;
        }

        // Interlaced rows come in four passes: every 8th row from 0, every 8th from 4, every
        // 4th from 2, then every 2nd from 1. A short frame can leave whole passes empty.
        _y += InterlaceStep[_pass];
        while (_y >= _frameHeight && _pass < 3)
        {
            _pass++;
            _y = InterlaceStart[_pass];
        }
    }

    private void NoteBeyond(ReadOnlySpan<byte> visible)
    {
        // Only damaged or unusual files get here, so a plain scan is fine.
        int max = 0;
        foreach (byte index in visible)
        {
            if (index > max)
                max = index;
        }

        Beyond = true;
        MaxBeyond = Math.Max(MaxBeyond, max);
    }

    private static ReadOnlySpan<byte> InterlaceStart => [0, 4, 2, 1];

    private static ReadOnlySpan<byte> InterlaceStep => [8, 8, 4, 2];
}
