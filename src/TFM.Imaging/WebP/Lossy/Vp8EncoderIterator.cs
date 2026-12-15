// Ported from libwebp 1.6.0 src/enc/iterator_enc.c.
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The macroblock iterator (VP8EncIterator): the source, reconstructed and predicted samples of the
/// current macroblock, its neighbours' samples and contexts, and the walk over the frame. The
/// encoder runs one iteration at a time, so the iterator's state lives in the encoder.
/// </summary>
internal sealed partial class Vp8Encoder
{
    // Work buffer (libwebp's yuv_mem): source at InOff, two reconstruction buffers whose roles swap
    // (_outOff is the kept one, _out2Off the scratch), then the prediction cache at POff.
    private readonly byte[] _yuv = new byte[3 * YuvSize + Vp8EncoderDsp.PredSize];
    private int _outOff = YuvSize;
    private int _out2Off = 2 * YuvSize;

    // Left samples with the corner first: luma corner at 0 and samples 1-16, U corner at 32 and
    // samples 33-40, V corner at 48 and samples 49-56 (libwebp's y_left - 1, u_left - 1, v_left - 1).
    private readonly byte[] _left = new byte[64];
    private const int YLeft = 0;
    private const int ULeft = 32;

    // Where the top samples come from: the row above during coding, or the source during analysis.
    private byte[] _topY = [];
    private int _topYOff;
    private byte[] _topUv = [];
    private int _topUvOff;
    private readonly byte[] _analysisTop = new byte[32];

    private int _x, _y;
    private int _mb;           // index of the current macroblock in _mbInfo
    private int _predsAt;      // index of the current macroblock's first mode in _preds
    private int _nzAt;         // index of the current macroblock in _nz
    private int _countDown;

    private readonly int[] _topNz = new int[9];
    private readonly int[] _leftNz = new int[9];

    // Intra 4x4 boundary samples, in the snake order iterator_enc.c draws.
    private readonly byte[] _i4Boundary = new byte[37];
    private int _i4;
    private int _i4Top;

    private readonly sbyte[] _leftDerr = new sbyte[4];

    private static ReadOnlySpan<byte> TopLeftI4 => [17, 21, 25, 29, 13, 17, 21, 25, 9, 13, 17, 21, 5, 9, 13, 17];

    private void IteratorInit()
    {
        SetRow(0);
        _countDown = _mbW * _mbH;
        // InitTop
        _yTop.AsSpan(0, 16 * _mbW).Fill(127);
        _uvTop.AsSpan(0, 16 * _mbW).Fill(127);
        _nz.AsSpan(1, _mbW).Clear();
        if (_useErrorDiffusion)
            _topDerr.AsSpan(0, 4 * _mbW).Clear();
    }

    private void SetRow(int y)
    {
        _x = 0;
        _y = y;
        _predsAt = _predsOrigin + y * 4 * _predsW;
        _nzAt = 1;
        _mb = y * _mbW;
        _topY = _yTop;
        _topYOff = 0;
        _topUv = _uvTop;
        _topUvOff = 0;
        InitLeft();
    }

    private void InitLeft()
    {
        byte corner = (byte)(_y > 0 ? 129 : 127);
        _left[YLeft] = _left[ULeft] = _left[ULeft + 16] = corner;
        _left.AsSpan(YLeft + 1, 16).Fill(129);
        _left.AsSpan(ULeft + 1, 8).Fill(129);
        _left.AsSpan(ULeft + 17, 8).Fill(129);
        _leftNz[8] = 0;
        if (_useErrorDiffusion)
            Array.Clear(_leftDerr);
    }

    private bool Next()
    {
        if (++_x == _mbW)
        {
            SetRow(++_y);
        }
        else
        {
            _predsAt += 4;
            _mb++;
            _nzAt++;
            _topYOff += 16;
            _topUvOff += 16;
        }

        return 0 < --_countDown;
    }

    private static void ImportBlock(ReadOnlySpan<byte> src, int srcOff, int srcStride, Span<byte> dst, int dstOff, int w, int h, int size)
    {
        int i;
        for (i = 0; i < h; i++, srcOff += srcStride, dstOff += Bps)
        {
            src.Slice(srcOff, w).CopyTo(dst[dstOff..]);
            if (w < size)
                dst.Slice(dstOff + w, size - w).Fill(dst[dstOff + w - 1]);
        }

        for (; i < size; i++, dstOff += Bps)
            dst.Slice(dstOff - Bps, size).CopyTo(dst[dstOff..]);
    }

    private static void ImportLine(ReadOnlySpan<byte> src, int srcOff, int srcStep, Span<byte> dst, int len, int totalLen)
    {
        int i;
        for (i = 0; i < len; i++, srcOff += srcStep)
            dst[i] = src[srcOff];
        for (; i < totalLen; i++)
            dst[i] = dst[len - 1];
    }

    /// <summary>
    /// Copies the macroblock's source samples into the work buffer, replicating the last row and
    /// column at the frame edge. With <paramref name="sourceBoundary"/> the neighbouring source
    /// samples become the boundary too, as if reconstruction were lossless (analysis only).
    /// </summary>
    private void Import(bool sourceBoundary)
    {
        int ySrc = (_y * _width + _x) * 16;
        int uvSrc = (_y * _uvStride + _x) * 8;
        int w = Math.Min(_width - _x * 16, 16);
        int h = Math.Min(_height - _y * 16, 16);
        int uvW = (w + 1) >> 1;
        int uvH = (h + 1) >> 1;
        var yuv = _yuv.AsSpan();

        ImportBlock(_yPlane, ySrc, _width, yuv, InOff + YOff, w, h, 16);
        ImportBlock(_uPlane, uvSrc, _uvStride, yuv, InOff + UOff, uvW, uvH, 8);
        ImportBlock(_vPlane, uvSrc, _uvStride, yuv, InOff + VOff, uvW, uvH, 8);

        if (!sourceBoundary)
            return;

        if (_x == 0)
        {
            InitLeft();
        }
        else
        {
            if (_y == 0)
            {
                _left[YLeft] = _left[ULeft] = _left[ULeft + 16] = 127;
            }
            else
            {
                _left[YLeft] = _yPlane[ySrc - 1 - _width];
                _left[ULeft] = _uPlane[uvSrc - 1 - _uvStride];
                _left[ULeft + 16] = _vPlane[uvSrc - 1 - _uvStride];
            }

            ImportLine(_yPlane, ySrc - 1, _width, _left.AsSpan(YLeft + 1), h, 16);
            ImportLine(_uPlane, uvSrc - 1, _uvStride, _left.AsSpan(ULeft + 1), uvH, 8);
            ImportLine(_vPlane, uvSrc - 1, _uvStride, _left.AsSpan(ULeft + 17), uvH, 8);
        }

        _topY = _analysisTop;
        _topYOff = 0;
        _topUv = _analysisTop;
        _topUvOff = 16;
        if (_y == 0)
        {
            _analysisTop.AsSpan().Fill(127);
        }
        else
        {
            ImportLine(_yPlane, ySrc - _width, 1, _analysisTop, w, 16);
            ImportLine(_uPlane, uvSrc - _uvStride, 1, _analysisTop.AsSpan(16), uvW, 8);
            ImportLine(_vPlane, uvSrc - _uvStride, 1, _analysisTop.AsSpan(24), uvW, 8);
        }
    }

    // Non-zero bits of the packed context: 0-15 luma blocks, 16-19 U, 20-23 V, 24 the Y2 block.
    private static int Bit(uint nz, int n) => (int)((nz >> n) & 1);

    private void NzToBytes()
    {
        uint tnz = _nz[_nzAt], lnz = _nz[_nzAt - 1];
        _topNz[0] = Bit(tnz, 12);
        _topNz[1] = Bit(tnz, 13);
        _topNz[2] = Bit(tnz, 14);
        _topNz[3] = Bit(tnz, 15);
        _topNz[4] = Bit(tnz, 18);
        _topNz[5] = Bit(tnz, 19);
        _topNz[6] = Bit(tnz, 22);
        _topNz[7] = Bit(tnz, 23);
        _topNz[8] = Bit(tnz, 24);
        _leftNz[0] = Bit(lnz, 3);
        _leftNz[1] = Bit(lnz, 7);
        _leftNz[2] = Bit(lnz, 11);
        _leftNz[3] = Bit(lnz, 15);
        _leftNz[4] = Bit(lnz, 17);
        _leftNz[5] = Bit(lnz, 19);
        _leftNz[6] = Bit(lnz, 21);
        _leftNz[7] = Bit(lnz, 23);
        // The left Y2 context is kept separately in _leftNz[8].
    }

    private void BytesToNz()
    {
        uint nz = 0;
        nz |= (uint)((_topNz[0] << 12) | (_topNz[1] << 13));
        nz |= (uint)((_topNz[2] << 14) | (_topNz[3] << 15));
        nz |= (uint)((_topNz[4] << 18) | (_topNz[5] << 19));
        nz |= (uint)((_topNz[6] << 22) | (_topNz[7] << 23));
        nz |= (uint)(_topNz[8] << 24);
        nz |= (uint)((_leftNz[0] << 3) | (_leftNz[1] << 7));
        nz |= (uint)(_leftNz[2] << 11);
        nz |= (uint)((_leftNz[4] << 17) | (_leftNz[6] << 21));
        _nz[_nzAt] = nz;
    }

    /// <summary>Keeps the reconstructed right column and bottom row for the next macroblocks.</summary>
    private void SaveBoundary()
    {
        int ySrc = _outOff + YOff;
        int uvSrc = _outOff + UOff;
        if (_x < _mbW - 1)
        {
            for (int i = 0; i < 16; i++)
                _left[YLeft + 1 + i] = _yuv[ySrc + 15 + i * Bps];
            for (int i = 0; i < 8; i++)
            {
                _left[ULeft + 1 + i] = _yuv[uvSrc + 7 + i * Bps];
                _left[ULeft + 17 + i] = _yuv[uvSrc + 15 + i * Bps];
            }

            // The corners, before the top row is replaced.
            _left[YLeft] = _topY[_topYOff + 15];
            _left[ULeft] = _topUv[_topUvOff + 7];
            _left[ULeft + 16] = _topUv[_topUvOff + 15];
        }

        if (_y < _mbH - 1)
        {
            _yuv.AsSpan(ySrc + 15 * Bps, 16).CopyTo(_topY.AsSpan(_topYOff));
            _yuv.AsSpan(uvSrc + 7 * Bps, 16).CopyTo(_topUv.AsSpan(_topUvOff));
        }
    }

    private void SetIntra16Mode(int mode)
    {
        for (int y = 0; y < 4; y++)
            _preds.AsSpan(_predsAt + y * _predsW, 4).Fill((byte)mode);
        _mbInfo[_mb].IsI16 = true;
    }

    private void SetIntra4Mode(ReadOnlySpan<byte> modes)
    {
        for (int y = 0; y < 4; y++)
            modes.Slice(4 * y, 4).CopyTo(_preds.AsSpan(_predsAt + y * _predsW));
        _mbInfo[_mb].IsI16 = false;
    }

    private void StartI4()
    {
        _i4 = 0;
        _i4Top = TopLeftI4[0];
        for (int i = 0; i < 17; i++)
            _i4Boundary[i] = _left[YLeft + 16 - i];   // y_left[15 - i], down to the corner
        for (int i = 0; i < 16; i++)
            _i4Boundary[17 + i] = _topY[_topYOff + i];

        // The top right samples; on the last macroblock of a row, the last top sample repeated.
        if (_x < _mbW - 1)
        {
            for (int i = 16; i < 20; i++)
                _i4Boundary[17 + i] = _topY[_topYOff + i];
        }
        else
        {
            for (int i = 16; i < 20; i++)
                _i4Boundary[17 + i] = _i4Boundary[17 + 15];
        }

        NzToBytes();
    }

    private bool RotateI4(int yuvOut)
    {
        int blk = yuvOut + Vp8EncoderDsp.Scan[_i4];
        int top = _i4Top;
        for (int i = 0; i <= 3; i++)
            _i4Boundary[top - 4 + i] = _yuv[blk + i + 3 * Bps];   // future top samples

        if ((_i4 & 3) != 3)
        {
            for (int i = 0; i <= 2; i++)
                _i4Boundary[top + i] = _yuv[blk + 3 + (2 - i) * Bps];   // future left samples
        }
        else
        {
            // Rightmost column: the next row of blocks uses the macroblock's top right samples.
            for (int i = 0; i <= 3; i++)
                _i4Boundary[top + i] = _i4Boundary[top + i + 4];
        }

        if (++_i4 == 16)
            return false;
        _i4Top = TopLeftI4[_i4];
        return true;
    }
}
