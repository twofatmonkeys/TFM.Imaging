// Ported from libwebp src/dec/vp8_dec.c (VP8GetInfo, VP8GetHeaders).
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// Decodes the VP8 bitstream of a lossy WebP: the payload of a 'VP8 ' chunk, which is a single
/// VP8 key frame (RFC 6386). The output matches libwebp's default RGB decoding bit for bit,
/// including its fancy chroma upsampling.
/// </summary>
/// <remarks>
/// Damaged data fails with <see cref="ImagingException"/> (<see cref="ImagingErrorKind.Corrupt"/>
/// or <see cref="ImagingErrorKind.Unsupported"/>) where libwebp reports an error, including a token
/// partition that ends early, which libwebp treats as truncation rather than padding with zeros.
/// </remarks>
internal static class Vp8Decoder
{
    // 3-byte frame tag, 3-byte start code, two 2-byte dimensions (RFC 6386 section 9.1).
    private const int FrameHeaderSize = 10;

    /// <summary>
    /// Reads the frame header of a 'VP8 ' chunk payload and returns the frame size. Applies the
    /// same checks as libwebp's VP8GetInfo, so a payload accepted here has a usable header.
    /// </summary>
    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> vp8)
    {
        if (vp8.Length < FrameHeaderSize)
            throw Corrupt("The VP8 frame header is truncated.");

        int bits = vp8[0] | (vp8[1] << 8) | (vp8[2] << 16);
        if ((bits & 1) != 0)
            throw ImagingException.Unsupported(ImageFormat.WebP, "The VP8 frame is an inter frame; WebP uses key frames only.");
        if (((bits >> 1) & 7) > 3)
            throw Corrupt("The VP8 frame has an unknown profile.");
        if (((bits >> 4) & 1) == 0)
            throw Corrupt("The VP8 frame is marked as not shown.");
        if ((bits >> 5) >= vp8.Length)
            throw Corrupt("The VP8 first partition is longer than the frame.");
        if (vp8[3] != 0x9D || vp8[4] != 0x01 || vp8[5] != 0x2A)
            throw Corrupt("The VP8 key frame start code is missing.");

        // The top two bits of each dimension are an upscaling hint, which libwebp ignores.
        int width = (vp8[6] | (vp8[7] << 8)) & 0x3FFF;
        int height = (vp8[8] | (vp8[9] << 8)) & 0x3FFF;
        if (width == 0 || height == 0)
            throw Corrupt("The VP8 frame has a zero dimension.");
        return (width, height);
    }

    /// <summary>
    /// Decodes a key frame to RGB, 3 bytes per pixel, rows top first, no padding.
    /// </summary>
    /// <param name="vp8">The 'VP8 ' chunk payload.</param>
    /// <param name="rgb">Exactly width * height * 3 bytes, for the size <see cref="ReadSize"/> reports.</param>
    public static void DecodeRgb(ReadOnlySpan<byte> vp8, Span<byte> rgb) => DecodeRgb(vp8, rgb, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector kernels switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static void DecodeRgb(ReadOnlySpan<byte> vp8, Span<byte> rgb, bool vectorised)
    {
        var (width, height) = ReadSize(vp8);
        if (rgb.Length != (long)width * height * 3)
            throw new ArgumentException($"The RGB buffer must be {(long)width * height * 3} bytes for a {width}x{height} frame, not {rgb.Length}.", nameof(rgb));

        int partitionLength = (vp8[0] | (vp8[1] << 8) | (vp8[2] << 16)) >> 5;
        var afterHeader = vp8[FrameHeaderSize..];
        if (partitionLength > afterHeader.Length)
            throw Corrupt("The VP8 first partition is longer than the frame.");

        var br = new Vp8BoolDecoder(afterHeader[..partitionLength]);
        var tokenData = afterHeader[partitionLength..];

        using var frame = new Vp8FrameDecoder(width, height, vectorised);
        frame.ParseHeaders(ref br, tokenData);
        frame.Decode(ref br, tokenData, rgb);
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.WebP, message);
}
