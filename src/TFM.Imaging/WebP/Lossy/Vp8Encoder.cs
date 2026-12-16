// Ported from libwebp 1.6.0 src/enc/webp_enc.c (WebPEncode, InitVP8Encoder, MapConfigToTools),
// src/enc/config_enc.c (the default configuration) and src/enc/iterator_enc.c (VP8EncIterator).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;
using TFM.Imaging.Internal;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// Encodes RGB, weighed by an alpha plane when there is one, to a VP8 key frame, the payload of a
/// lossy WebP's 'VP8 ' chunk, as libwebp 1.6.0 does with its default configuration at method 3 (what Skia asks for) or method 4
/// (what cwebp and Pillow use unless told otherwise): four segments from a susceptibility
/// analysis, rate-distortion chosen intra 16x16, intra 4x4 and chroma modes without trellis
/// quantisation, chroma DC error diffusion below quality 99, probabilities refreshed from token
/// statistics during a single pass, and the loop filter level derived from the quantisers. The
/// two methods run the same token loop (VP8EncTokenLoop, basic rate-distortion); they differ only
/// in the weight texture distortion gets in the mode decisions (SetupMatrices). Methods 0 to 2
/// (no rate-distortion, VP8EncLoop) and 5 and 6 (trellis) are not ported.
/// </summary>
/// <remarks>
/// The decisions are integer arithmetic, as in libwebp, except the quantiser of each segment,
/// which libwebp derives from the quality with pow() in double precision
/// (<see cref="SetSegmentParams"/>). A runtime whose pow differed in the last bit at a truncation
/// boundary could pick a neighbouring quantiser, so the output is meant to match libwebp's
/// closely, not to be hashed.
/// </remarks>
internal sealed partial class Vp8Encoder : IDisposable
{
    /// <summary>The largest width or height VP8 can code (14 bits).</summary>
    public const int MaxDimension = 16383;

    // libwebp's default WebPConfig (config_enc.c WebPConfigInitInternal), apart from the method.
    private const int SnsStrength = 50;
    private const int FilterStrength = 60;
    private const int FilterSharpness = 0;
    private const int FilterType = 1;          // 1: normal ("strong") filter, which filters chroma too
    private const int ConfigSegments = 4;
    private const int PartitionLimit = 0;
    private const int ErrorDiffusionQuality = 98;

    private const int NumMbSegments = 4;
    private const int Bps = Vp8Dsp.Bps;
    private const int YuvSize = Bps * 16;
    private const int YOff = 0;
    private const int UOff = 16;
    private const int VOff = 16 + 8;
    private const int InOff = 0;
    private const int POff = 3 * YuvSize;

    // B_DC_PRED, the prediction mode context outside the frame.
    private const byte BDcPred = 0;

    private readonly int _width;
    private readonly int _height;
    private readonly float _quality;
    private readonly int _method;
    private readonly int _mbW;
    private readonly int _mbH;
    private readonly int _predsW;

    // Source planes (WebPPicture's y, u, v).
    private readonly int _uvStride;
    private byte[] _yPlane;
    private byte[] _uPlane;
    private byte[] _vPlane;

    // Per macroblock information (VP8MBInfo) and the 4x4 prediction mode plane with a border row
    // above and column to the left (libwebp's preds, stride preds_w).
    private MbInfo[] _mbInfo;
    private byte[] _preds;
    private readonly int _predsOrigin;

    // Non-zero bits of each macroblock of the row above, plus nz[-1] at index 0, always 0.
    private uint[] _nz;

    // Bottom samples of the row above: 16 luma per macroblock, and 8 U then 8 V.
    private byte[] _yTop;
    private byte[] _uvTop;

    // Chroma DC diffusion errors of the row above: [x][U, V][2], or empty when disabled.
    private sbyte[] _topDerr;
    private readonly bool _useErrorDiffusion;

    private readonly SegmentInfo[] _dqm = new SegmentInfo[NumMbSegments];
    private readonly Vp8EncoderProba _proba = new();

    // Segment header (VP8EncSegmentHeader) and segment tree probabilities.
    private int _numSegments = ConfigSegments;
    private bool _updateMap = ConfigSegments > 1;
    private int _segmentHeaderSize;
    private readonly byte[] _segmentProbas = [255, 255, 255];

    // Filter header (VP8EncFilterHeader). i4x4_lf_delta is always 0 in libwebp.
    private bool _filterSimple = true;
    private int _filterLevel;
    private int _filterHeaderSharpness;

    private int _baseQuant;
    private int _uvAlpha;
    private int _dqUvDc;
    private int _dqUvAc;

    private int _maxI4HeaderBits;

    /// <summary>
    /// Encodes to a VP8 frame in a pooled buffer, which the caller disposes.
    /// <paramref name="method"/> is libwebp's: 3 or 4.
    /// </summary>
    public static PooledBuffer Encode(ReadOnlySpan<byte> rgb, int width, int height, int quality, int method)
        => Encode(rgb, [], width, height, quality, method);

    /// <summary>
    /// As the other overload, for an image with transparency: <paramref name="alpha"/> is its
    /// alpha plane, one byte a pixel, or empty for an opaque image. The plane is not coded here
    /// (it goes in an ALPH chunk); it shapes the frame as libwebp lets it with <c>exact</c> off:
    /// chroma is averaged weighted by alpha and transparent areas are flattened
    /// (<see cref="Vp8EncoderYuv.Convert(ReadOnlySpan{byte}, ReadOnlySpan{byte}, int, int, Span{byte}, Span{byte}, Span{byte})"/>).
    /// </summary>
    public static PooledBuffer Encode(ReadOnlySpan<byte> rgb, ReadOnlySpan<byte> alpha, int width, int height, int quality, int method)
    {
        if (method is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(method), method, "The lossy encoder ports libwebp's methods 3 and 4.");
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "The width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "The height must be positive.");
        if (width > MaxDimension || height > MaxDimension)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, $"Lossy WebP is limited to {MaxDimension} pixels a side; the image is {width}x{height}.");
        if (quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), quality, "The quality must be from 1 to 100.");
        if (rgb.Length != (long)width * height * 3)
            throw new ArgumentException($"The RGB buffer must be {(long)width * height * 3} bytes for {width}x{height}, not {rgb.Length}.", nameof(rgb));
        if (!alpha.IsEmpty && alpha.Length != width * height)
            throw new ArgumentException($"The alpha plane must be {width * height} bytes for {width}x{height}, not {alpha.Length}.", nameof(alpha));

        using var encoder = new Vp8Encoder(width, height, quality, method);
        Vp8EncoderYuv.Convert(rgb, alpha, width, height,
            encoder._yPlane.AsSpan(0, width * height),
            encoder._uPlane.AsSpan(0, encoder._uvStride * ((height + 1) >> 1)),
            encoder._vPlane.AsSpan(0, encoder._uvStride * ((height + 1) >> 1)));
        encoder.Analyze();
        using var tokens = encoder.TokenLoop();
        return encoder.Write(tokens);
    }

    private Vp8Encoder(int width, int height, int quality, int method)
    {
        _method = method;
        _width = width;
        _height = height;
        _quality = quality;
        _mbW = (width + 15) >> 4;
        _mbH = (height + 15) >> 4;
        _predsW = 4 * _mbW + 1;
        _uvStride = (width + 1) >> 1;

        int uvSize = _uvStride * ((height + 1) >> 1);
        _yPlane = ArrayPool<byte>.Shared.Rent(width * height);
        _uPlane = ArrayPool<byte>.Shared.Rent(uvSize);
        _vPlane = ArrayPool<byte>.Shared.Rent(uvSize);

        int mbCount = _mbW * _mbH;
        _mbInfo = ArrayPool<MbInfo>.Shared.Rent(mbCount);
        _mbInfo.AsSpan(0, mbCount).Clear();
        int predsSize = _predsW * (4 * _mbH + 1);
        _preds = ArrayPool<byte>.Shared.Rent(predsSize);
        _preds.AsSpan(0, predsSize).Clear();
        _predsOrigin = 1 + _predsW;
        _nz = ArrayPool<uint>.Shared.Rent(_mbW + 1);
        _nz.AsSpan(0, _mbW + 1).Clear();
        _yTop = ArrayPool<byte>.Shared.Rent(16 * _mbW);
        _uvTop = ArrayPool<byte>.Shared.Rent(16 * _mbW);
        _useErrorDiffusion = quality <= ErrorDiffusionQuality;
        _topDerr = _useErrorDiffusion ? ArrayPool<sbyte>.Shared.Rent(4 * _mbW) : [];

        for (int s = 0; s < NumMbSegments; s++)
            _dqm[s] = new SegmentInfo();

        // MapConfigToTools: the partition 0 safety limit on intra 4x4 header bits.
        const int limit = 100 - PartitionLimit;
        _maxI4HeaderBits = 256 * 16 * 16 * (limit * limit) / (100 * 100);

        ResetBoundaryPredictions();
    }

    // The prediction modes around the frame are B_DC_PRED (ResetBoundaryPredictions).
    private void ResetBoundaryPredictions()
    {
        for (int i = -1; i < 4 * _mbW; i++)
            _preds[_predsOrigin - _predsW + i] = BDcPred;
        for (int i = 0; i < 4 * _mbH; i++)
            _preds[_predsOrigin - 1 + i * _predsW] = BDcPred;
    }

    public void Dispose()
    {
        Return(ref _yPlane);
        Return(ref _uPlane);
        Return(ref _vPlane);
        Return(ref _mbInfo);
        Return(ref _preds);
        Return(ref _nz);
        Return(ref _yTop);
        Return(ref _uvTop);
        Return(ref _topDerr);
        Return(ref _yuv);
        _proba.Dispose();
    }

    private static byte[] RentCleared(int length)
    {
        byte[] array = ArrayPool<byte>.Shared.Rent(length);
        array.AsSpan(0, length).Clear();
        return array;
    }

    private static void Return<T>(ref T[] array)
    {
        var rented = array;
        array = [];
        if (rented.Length > 0)
            ArrayPool<T>.Shared.Return(rented);
    }

    /// <summary>Per macroblock state (VP8MBInfo).</summary>
    private struct MbInfo
    {
        public bool IsI16;       // type: 1 intra 16x16, 0 intra 4x4
        public byte UvMode;
        public bool Skip;
        public byte Segment;
        public byte Alpha;       // susceptibility, then its segment's centre
    }

    /// <summary>Quantisation and filtering of one segment (VP8SegmentInfo).</summary>
    private sealed class SegmentInfo
    {
        public readonly Vp8Matrix Y1 = new();
        public readonly Vp8Matrix Y2 = new();
        public readonly Vp8Matrix Uv = new();
        public int Alpha;        // quantisation susceptibility, [-127, 127]
        public int Beta;         // filtering susceptibility, [0, 255]
        public int Quant;
        public int FStrength;
        public int MaxEdge;
        public int MinDisto;
        public int LambdaI16, LambdaI4, LambdaUv, LambdaMode, TLambda;

        public void CopyFrom(SegmentInfo other)
        {
            Y1.CopyFrom(other.Y1);
            Y2.CopyFrom(other.Y2);
            Uv.CopyFrom(other.Uv);
            Alpha = other.Alpha;
            Beta = other.Beta;
            Quant = other.Quant;
            FStrength = other.FStrength;
            MaxEdge = other.MaxEdge;
            MinDisto = other.MinDisto;
            LambdaI16 = other.LambdaI16;
            LambdaI4 = other.LambdaI4;
            LambdaUv = other.LambdaUv;
            LambdaMode = other.LambdaMode;
            TLambda = other.TLambda;
        }
    }
}
