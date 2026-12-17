using System.Buffers.Binary;
using TFM.Imaging.Internal;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.WebP;

/// <summary>
/// Reads the WebP RIFF container (RFC 9649 section 2): the simple lossy ('VP8 ') and lossless
/// ('VP8L') layouts and the extended layout ('VP8X') with alpha, EXIF and animation, of which the
/// first frame is decoded onto its canvas.
/// </summary>
/// <remarks>
/// Size checks follow libwebp: a RIFF size beyond the data is a truncated file and fails, data
/// after the RIFF size is ignored, and a missing pad byte after the last chunk is tolerated.
/// Chunks after the image (or after the first frame) are only looked at for EXIF, and damage
/// there loses the metadata rather than the image.
/// </remarks>
internal static class WebPDecoder
{
    private const int ChunkHeaderSize = 8;
    private const int RiffHeaderSize = 12;
    private const int Vp8XSize = 10;
    private const int AnimSize = 6;
    private const int AnmfHeaderSize = 16;
    private const byte AnimationFlag = 0x02;

    internal const uint Vp8Tag = 'V' | 'P' << 8 | '8' << 16 | (uint)' ' << 24;
    internal const uint Vp8LTag = 'V' | 'P' << 8 | '8' << 16 | (uint)'L' << 24;
    internal const uint Vp8XTag = 'V' | 'P' << 8 | '8' << 16 | (uint)'X' << 24;
    private const uint AlphTag = 'A' | 'L' << 8 | 'P' << 16 | (uint)'H' << 24;
    private const uint AnimTag = 'A' | 'N' << 8 | 'I' << 16 | (uint)'M' << 24;
    private const uint AnmfTag = 'A' | 'N' << 8 | 'M' << 16 | (uint)'F' << 24;
    internal const uint ExifTag = 'E' | 'X' << 8 | 'I' << 16 | (uint)'F' << 24;

    /// <summary>A chunk's tag and the position and length of its payload.</summary>
    internal readonly record struct Chunk(uint Tag, int Start, int Length);

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var span = data.Span;
        var first = ReadFirstChunk(span, out int pos, out int end);
        switch (first.Tag)
        {
            case Vp8Tag:
            case Vp8LTag:
            {
                var (width, height) = BitstreamSize(span, first);
                options.EnsureWithinLimits(ImageFormat.WebP, width, height, 64);
                return DecodeBitstream(data, first, alph: null, width, height, allowIndexed: true, exif: null, Budget(options, width, height, 0));
            }

            case Vp8XTag:
                return DecodeExtended(data, first, pos, end, options);

            default:
                throw Corrupt($"The first chunk is '{TagText(first.Tag)}', not 'VP8 ', 'VP8L' or 'VP8X'.");
        }
    }

    /// <summary>
    /// The image size from the bitstream header of a simple file or the canvas of an extended one,
    /// and the EXIF chunk wherever it sits. No bitstream is decoded.
    /// </summary>
    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        var first = ReadFirstChunk(span, out int pos, out int end);
        switch (first.Tag)
        {
            case Vp8Tag:
            case Vp8LTag:
            {
                var (width, height) = BitstreamSize(span, first);
                return (width, height, null);
            }

            case Vp8XTag:
            {
                if (first.Length < Vp8XSize)
                    throw Corrupt($"The VP8X chunk is {first.Length} bytes; it needs {Vp8XSize}.");
                var header = span.Slice(first.Start, Vp8XSize);
                int width = ReadUInt24(header[4..]) + 1;
                int height = ReadUInt24(header[7..]) + 1;
                while (TryReadChunk(span, ref pos, end, out var chunk))
                {
                    if (chunk.Tag == ExifTag)
                        return (width, height, ExifReader.Read(data.Slice(chunk.Start, chunk.Length)));
                }

                return (width, height, null);
            }

            default:
                throw Corrupt($"The first chunk is '{TagText(first.Tag)}', not 'VP8 ', 'VP8L' or 'VP8X'.");
        }
    }

    /// <summary>Checks the RIFF header and reads the first chunk; <paramref name="end"/> is where the RIFF data stops.</summary>
    internal static Chunk ReadFirstChunk(ReadOnlySpan<byte> span, out int pos, out int end)
    {
        if (span.Length < RiffHeaderSize || !span.StartsWith("RIFF"u8) || !span.Slice(8, 4).SequenceEqual("WEBP"u8))
            throw Corrupt("The data does not start with a RIFF WEBP header.");

        long riffSize = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
        if (riffSize < 4 + ChunkHeaderSize)
            throw Corrupt($"The RIFF size of {riffSize} bytes is too small to hold an image chunk.");
        if (riffSize > span.Length - 8)
            throw Corrupt($"The file is truncated: its RIFF header gives {riffSize + 8:N0} bytes but there are {span.Length:N0}.");

        end = (int)(riffSize + 8);
        pos = RiffHeaderSize;
        if (!TryReadChunk(span, ref pos, end, out var first))
            throw Corrupt("The first chunk is truncated.");
        return first;
    }

    private static DecodedImage DecodeExtended(ReadOnlyMemory<byte> data, Chunk vp8x, int pos, int end, ImageDecodeOptions options)
    {
        var span = data.Span;
        if (vp8x.Length < Vp8XSize)
            throw Corrupt($"The VP8X chunk is {vp8x.Length} bytes; it needs {Vp8XSize}.");

        var header = span.Slice(vp8x.Start, Vp8XSize);
        bool animated = (header[0] & AnimationFlag) != 0;
        int canvasWidth = ReadUInt24(header[4..]) + 1;
        int canvasHeight = ReadUInt24(header[7..]) + 1;
        if ((long)canvasWidth * canvasHeight > uint.MaxValue)
            throw Corrupt($"The canvas of {canvasWidth} x {canvasHeight} is larger than the format allows.");
        options.EnsureWithinLimits(ImageFormat.WebP, canvasWidth, canvasHeight, 64);

        Chunk? image = null;
        Chunk? alph = null;
        bool animSeen = false;
        bool exifSeen = false;
        ExifData? exif = null;
        int frameX = 0, frameY = 0, frameWidth = canvasWidth, frameHeight = canvasHeight;

        while (TryReadChunk(span, ref pos, end, out var chunk))
        {
            if (chunk.Tag == ExifTag)
            {
                if (!exifSeen && options.ReadExif)
                    exif = ExifReader.Read(data.Slice(chunk.Start, chunk.Length));
                exifSeen = true;
                continue;
            }

            if (image is not null)
                continue;

            switch (chunk.Tag)
            {
                case AnimTag when animated:
                    if (chunk.Length < AnimSize)
                        throw Corrupt("The ANIM chunk is truncated.");
                    animSeen = true;
                    break;

                case AnmfTag when animated:
                {
                    if (!animSeen)
                        throw Corrupt("An animation frame comes before the ANIM chunk.");
                    if (chunk.Length < AnmfHeaderSize)
                        throw Corrupt("The ANMF chunk is truncated.");

                    var frame = span.Slice(chunk.Start, AnmfHeaderSize);
                    frameX = 2 * ReadUInt24(frame);
                    frameY = 2 * ReadUInt24(frame[3..]);
                    frameWidth = ReadUInt24(frame[6..]) + 1;
                    frameHeight = ReadUInt24(frame[9..]) + 1;
                    if (frameX + frameWidth > canvasWidth || frameY + frameHeight > canvasHeight)
                        throw Corrupt($"The first frame ({frameWidth} x {frameHeight} at {frameX}, {frameY}) does not fit the {canvasWidth} x {canvasHeight} canvas.");

                    (image, alph) = ReadFrameData(span, chunk.Start + AnmfHeaderSize, chunk.Start + chunk.Length);
                    break;
                }

                case Vp8Tag:
                case Vp8LTag:
                    if (animated)
                        throw Corrupt("An animated image has a bitstream outside its frames.");
                    image = chunk;
                    break;

                case AlphTag:
                    if (animated)
                        throw Corrupt("An animated image has an alpha chunk outside its frames.");
                    alph ??= chunk;
                    break;
            }
        }

        // Before the image, a chunk that does not fit is a broken file; after it, only metadata is lost.
        if (image is null)
            throw Corrupt(pos < end ? "A chunk is truncated." : animated ? "The animation has no frames." : "The file has no image bitstream.");

        var (width, height) = BitstreamSize(span, image.Value);
        if (width != frameWidth || height != frameHeight)
        {
            throw Corrupt(animated
                ? $"The first frame's bitstream is {width} x {height} but its frame header says {frameWidth} x {frameHeight}."
                : $"The bitstream is {width} x {height} but the canvas is {canvasWidth} x {canvasHeight}.");
        }

        if (frameWidth == canvasWidth && frameHeight == canvasHeight)
            return DecodeBitstream(data, image.Value, alph, width, height, allowIndexed: true, exif, Budget(options, width, height, 0));

        return Composite(data, image.Value, alph, canvasWidth, canvasHeight, frameX, frameY, frameWidth, frameHeight, exif, options);
    }

    /// <summary>Finds the optional ALPH and the bitstream chunk among an ANMF frame's sub-chunks.</summary>
    private static (Chunk Image, Chunk? Alph) ReadFrameData(ReadOnlySpan<byte> span, int pos, int end)
    {
        Chunk? alph = null;
        while (true)
        {
            int before = pos;
            if (!TryReadChunk(span, ref pos, end, out var chunk))
                throw Corrupt(before < end ? "A chunk inside the first frame is truncated." : "The first frame has no bitstream.");

            switch (chunk.Tag)
            {
                case AlphTag:
                    alph ??= chunk;
                    break;
                case Vp8Tag:
                case Vp8LTag:
                    return (chunk, alph);
            }
        }
    }

    /// <summary>
    /// Places a frame that does not cover the canvas: the rest of the canvas is transparent black,
    /// as libwebp's animation decoder clears it, and the frame's pixels are copied in unblended,
    /// which is what that decoder does for the first frame.
    /// </summary>
    private static DecodedImage Composite(ReadOnlyMemory<byte> data, Chunk image, Chunk? alph, int canvasWidth, int canvasHeight,
        int frameX, int frameY, int frameWidth, int frameHeight, ExifData? exif, ImageDecodeOptions options)
    {
        var rgb = PooledBuffer.RentCleared(canvasWidth * canvasHeight * 3);
        var alpha = PooledBuffer.RentCleared(canvasWidth * canvasHeight);
        try
        {
            long budget = Budget(options, canvasWidth, canvasHeight, (long)frameWidth * frameHeight * 4);
            using (var frame = DecodeBitstream(data, image, alph, frameWidth, frameHeight, allowIndexed: false, exif: null, budget))
            {
                var source = frame.Pixels.Span;
                var sourceAlpha = frame.Alpha.Span;
                var target = rgb.Span;
                var targetAlpha = alpha.Span;
                for (int y = 0; y < frameHeight; y++)
                {
                    int at = (frameY + y) * canvasWidth + frameX;
                    source.Slice(y * frameWidth * 3, frameWidth * 3).CopyTo(target[(at * 3)..]);
                    var alphaRow = targetAlpha.Slice(at, frameWidth);
                    if (sourceAlpha.IsEmpty)
                        alphaRow.Fill(0xFF);
                    else
                        sourceAlpha.Slice(y * frameWidth, frameWidth).CopyTo(alphaRow);
                }
            }

            return new DecodedImage(ImageFormat.WebP, canvasWidth, canvasHeight, ColourModel.Rgb, 8, rgb, alpha, resolution: ResolutionOf(exif), exif: exif);
        }
        catch
        {
            rgb.Dispose();
            alpha.Dispose();
            throw;
        }
    }

    private static DecodedImage DecodeBitstream(ReadOnlyMemory<byte> data, Chunk image, Chunk? alph, int width, int height,
        bool allowIndexed, ExifData? exif, long budget)
    {
        var payload = data.Span.Slice(image.Start, image.Length);
        if (image.Tag == Vp8LTag)
            return Vp8LDecoder.DecodeImage(payload, allowIndexed, exif, budget);

        var alphaChunk = alph is { } a ? data.Span.Slice(a.Start, a.Length) : default;
        return DecodeLossy(payload, alph is not null, alphaChunk, width, height, exif, budget);
    }

    private static DecodedImage DecodeLossy(ReadOnlySpan<byte> vp8, bool hasAlpha, ReadOnlySpan<byte> alphChunk, int width, int height,
        ExifData? exif, long budget)
    {
        var rgb = PooledBuffer.Rent(width * height * 3);
        PooledBuffer? alpha = null;
        try
        {
            DecodeLossyRgb(vp8, rgb.Span);

            if (hasAlpha)
            {
                alpha = PooledBuffer.Rent(width * height);
                WebPAlpha.Decode(alphChunk, width, height, alpha.Span, budget);
                if (!alpha.Span.ContainsAnyExcept((byte)0xFF))
                {
                    alpha.Dispose();
                    alpha = null;
                }
            }

            return new DecodedImage(ImageFormat.WebP, width, height, ColourModel.Rgb, 8, rgb, alpha, resolution: ResolutionOf(exif), exif: exif);
        }
        catch
        {
            rgb.Dispose();
            alpha?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes a 'VP8 ' bitstream into packed RGB rows, top row first. This is the single point
    /// where the lossy decoder plugs in: <c>Vp8Decoder.DecodeRgb(vp8, rgb)</c>.
    /// </summary>
    /// <summary>
    /// WebP has no resolution field of its own; the only source is an EXIF chunk.
    /// </summary>
    internal static Resolution ResolutionOf(ExifData? exif) =>
        exif is not null && exif.TryGetResolution(out var resolution) ? resolution : Resolution.Unknown;

    private static void DecodeLossyRgb(ReadOnlySpan<byte> vp8, Span<byte> rgb) =>
        Lossy.Vp8Decoder.DecodeRgb(vp8, rgb);

    /// <summary>The image size from a bitstream chunk's header, checked as far as the container needs.</summary>
    internal static (int Width, int Height) BitstreamSize(ReadOnlySpan<byte> span, Chunk image)
    {
        var payload = span.Slice(image.Start, image.Length);
        if (image.Tag == Vp8LTag)
        {
            var (width, height, _) = Vp8LDecoder.ReadHeader(payload);
            return (width, height);
        }

        return ReadLossySize(payload);
    }

    /// <summary>
    /// Reads a VP8 key frame header (RFC 6386 section 9.1) with the checks libwebp makes before
    /// trusting its size: a key frame, a known profile, shown, a first partition inside the data.
    /// </summary>
    private static (int Width, int Height) ReadLossySize(ReadOnlySpan<byte> vp8)
    {
        if (vp8.Length < 10)
            throw Corrupt("The lossy bitstream is shorter than its frame header.");

        int tag = vp8[0] | vp8[1] << 8 | vp8[2] << 16;
        if ((tag & 1) != 0)
            throw Corrupt("The lossy bitstream does not start with a key frame.");
        if (((tag >> 1) & 7) > 3)
            throw Corrupt($"The lossy bitstream uses profile {(tag >> 1) & 7}; 0 to 3 are defined.");
        if (((tag >> 4) & 1) == 0)
            throw Corrupt("The lossy key frame is marked as not shown.");
        if (tag >> 5 >= vp8.Length)
            throw Corrupt("The lossy bitstream's first partition is longer than the data.");
        if (vp8[3] != 0x9D || vp8[4] != 0x01 || vp8[5] != 0x2A)
            throw Corrupt("The lossy key frame has no start code.");

        int width = BinaryPrimitives.ReadUInt16LittleEndian(vp8[6..]) & 0x3FFF;
        int height = BinaryPrimitives.ReadUInt16LittleEndian(vp8[8..]) & 0x3FFF;
        if (width == 0 || height == 0)
            throw Corrupt("The lossy key frame has a zero size.");
        return (width, height);
    }

    /// <summary>
    /// Reads the chunk at <paramref name="pos"/> and moves past it and its pad byte. Returns false
    /// when no whole chunk fits before <paramref name="end"/>. A pad byte missing at the very end is
    /// tolerated, as libwebp does.
    /// </summary>
    internal static bool TryReadChunk(ReadOnlySpan<byte> span, ref int pos, int end, out Chunk chunk)
    {
        chunk = default;
        if (pos > end - ChunkHeaderSize)
            return false;

        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(span[(pos + 4)..]);
        int start = pos + ChunkHeaderSize;
        if (size > end - start)
            return false;

        chunk = new Chunk(tag, start, (int)size);
        pos = (int)Math.Min(start + size + (size & 1), end);
        return true;
    }

    /// <summary>The bytes left for working buffers once the RGB and alpha output planes are counted.</summary>
    private static long Budget(ImageDecodeOptions options, int width, int height, long alsoHeld) =>
        options.MaxDecodedBytes - (long)width * height * 4 - alsoHeld;

    private static int ReadUInt24(ReadOnlySpan<byte> s) => s[0] | s[1] << 8 | s[2] << 16;

    internal static string TagText(uint tag)
    {
        Span<char> text = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            char c = (char)((tag >> (8 * i)) & 0xFF);
            text[i] = c is >= ' ' and <= '~' ? c : '?';
        }

        return new string(text);
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.WebP, message);
}
