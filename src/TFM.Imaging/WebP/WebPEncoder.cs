using System.Buffers;
using System.Buffers.Binary;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.WebP;

/// <summary>
/// Writes WebP files in the simple format: the RIFF header and one VP8L chunk. No VP8X, EXIF,
/// XMP or ICCP chunk is ever written, so no metadata reaches the output.
/// </summary>
internal static class WebPEncoder
{
    /// <summary>The largest width or height libwebp writes (WEBP_MAX_DIMENSION).</summary>
    public const int MaxDimension = 16383;

    public static void Encode(PixelImage image, WebPEncodeOptions options, Stream destination)
    {
        if (!options.Lossless)
            throw ImagingException.Unsupported(ImageFormat.WebP, "Lossy WebP encoding is not available yet; set Lossless to encode WebP.");
        if (image.Width > MaxDimension || image.Height > MaxDimension)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, $"WebP holds at most {MaxDimension:N0} pixels a side; the image is {image.Width} x {image.Height}.");

        int count = image.Width * image.Height;
        uint[] argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            ToArgb(image, argb.AsSpan(0, count));
            using var bw = new Vp8LBitWriter(Math.Min(count * 2, 1 << 20));
            Vp8LEncoder.EncodeImage(argb.AsSpan(0, count), image.Width, image.Height, options.Quality, bw);
            WriteLossless(destination, bw.Finish());
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    /// <summary>Packs working pixels as ARGB words, alpha in the top byte; grey and RGB are opaque.</summary>
    internal static void ToArgb(PixelImage image, Span<uint> argb)
    {
        var p = image.Span;
        switch (image.Layout)
        {
            case PixelLayout.Grey8:
                for (int i = 0; i < argb.Length; i++)
                {
                    uint g = p[i];
                    argb[i] = 0xFF000000 | g << 16 | g << 8 | g;
                }

                break;
            case PixelLayout.Rgb8:
                for (int i = 0, o = 0; i < argb.Length; i++, o += 3)
                    argb[i] = 0xFF000000 | (uint)p[o] << 16 | (uint)p[o + 1] << 8 | p[o + 2];
                break;
            default:
                for (int i = 0, o = 0; i < argb.Length; i++, o += 4)
                    argb[i] = (uint)p[o + 3] << 24 | (uint)p[o] << 16 | (uint)p[o + 1] << 8 | p[o + 2];
                break;
        }
    }

    /// <summary>RIFF size, WEBP, then the VP8L chunk: its size, the signature byte and the bitstream, padded to even length.</summary>
    private static void WriteLossless(Stream destination, ReadOnlySpan<byte> bitstream)
    {
        int chunkSize = 1 + bitstream.Length;
        int pad = chunkSize & 1;
        Span<byte> header = stackalloc byte[21];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)(4 + 8 + chunkSize + pad));
        "WEBPVP8L"u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)chunkSize);
        header[20] = 0x2F;
        destination.Write(header);
        destination.Write(bitstream);
        if (pad != 0)
            destination.WriteByte(0);
    }
}
