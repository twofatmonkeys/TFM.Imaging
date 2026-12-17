using System.Buffers;
using System.Buffers.Binary;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.WebP;

/// <summary>
/// Writes WebP files: lossless as the simple format (RIFF and one VP8L chunk); lossy as the
/// simple format (one VP8 chunk) when the image is opaque, and otherwise as the extended format
/// with VP8X, an ALPH chunk and the VP8 chunk, the alpha plane filtered and compressed as libwebp
/// does by default (<see cref="WebPAlpha.Encode"/>), and the frame made from colours weighted by
/// alpha with transparent areas flattened, as libwebp makes it unless told <c>exact</c>. Metadata is written only when
/// the options carry some: the file is then in the extended format with ICCP, EXIF and XMP chunks; without, no
/// metadata reaches the output and the bytes are what they always were. The effort is libwebp's method: 3 for lossy
/// and 0 for lossless, as Skia sets it, or 4 for both with
/// <see cref="WebPEncodeOptions.HigherEffort"/>.
/// </summary>
internal static class WebPEncoder
{
    /// <summary>The largest width or height libwebp writes (WEBP_MAX_DIMENSION).</summary>
    public const int MaxDimension = 16383;

    private const int HigherEffortMethod = 4;
    private const int LossyMethod = 3;
    private const int LosslessMethod = 0;

    public static void Encode(PixelImage image, WebPEncodeOptions options, Stream destination)
    {
        if (image.Width > MaxDimension || image.Height > MaxDimension)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, $"WebP holds at most {MaxDimension:N0} pixels a side; the image is {image.Width} x {image.Height}.");
        if (!options.Lossless)
        {
            EncodeLossy(image, options.Quality, options.HigherEffort ? HigherEffortMethod : LossyMethod, destination, options.Metadata);
            return;
        }

        EncodeLossless(image, options.Quality, options.HigherEffort ? HigherEffortMethod : LosslessMethod, destination, options.Metadata);
    }

    /// <summary>A VP8L file at libwebp's <paramref name="method"/>, 0 to <see cref="Vp8LEncoder.MaxMethod"/>.</summary>
    internal static void EncodeLossless(PixelImage image, int quality, int method, Stream destination, ImageMetadata? metadata = null)
    {
        int count = image.Width * image.Height;
        uint[] argb = ArrayPool<uint>.Shared.Rent(count);
        try
        {
            ToArgb(image, argb.AsSpan(0, count));
            using var bw = new Vp8LBitWriter(Math.Min(count * 2, 1 << 20));
            Vp8LEncoder.EncodeImage(argb.AsSpan(0, count), image.Width, image.Height, quality, method, bw);
            if (HasContent(metadata))
            {
                // The alpha flag says whether a viewer has to blend: only when some pixel is not opaque.
                bool translucent = image.Layout == PixelLayout.Rgba8 && HasAlpha(argb.AsSpan(0, count));
                WriteExtended(destination, image.Width, image.Height, translucent, default, "VP8L"u8, [0x2F], bw.Finish(), metadata!);
                return;
            }

            WriteLossless(destination, bw.Finish());
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(argb);
        }
    }

    /// <summary>
    /// A VP8 file at libwebp's <paramref name="method"/>, 3 or 4, with the alpha plane, when there
    /// is one, coded at the same method, as libwebp's alpha effort is its method. An RGBA image
    /// whose alpha is 255 throughout is written as an opaque one.
    /// </summary>
    private static void EncodeLossy(PixelImage image, int quality, int method, Stream destination, ImageMetadata? metadata)
    {
        int width = image.Width, height = image.Height, count = width * height;
        var pixels = image.Span;
        using var rgb = Internal.PooledBuffer.Rent(count * 3);
        using var plane = Internal.PooledBuffer.Rent(image.Layout == PixelLayout.Rgba8 ? count : 0);
        var target = rgb.Span;
        bool alpha = false;
        switch (image.Layout)
        {
            case PixelLayout.Grey8:
                for (int i = 0; i < count; i++)
                    target[3 * i] = target[3 * i + 1] = target[3 * i + 2] = pixels[i];
                break;
            case PixelLayout.Rgb8:
                pixels.CopyTo(target);
                break;
            default:
                var a = plane.Span;
                for (int i = 0; i < count; i++)
                {
                    target[3 * i] = pixels[4 * i];
                    target[3 * i + 1] = pixels[4 * i + 1];
                    target[3 * i + 2] = pixels[4 * i + 2];
                    a[i] = pixels[4 * i + 3];
                }

                alpha = a.ContainsAnyExcept((byte)255);
                break;
        }

        if (!alpha)
        {
            using var opaque = Lossy.Vp8Encoder.Encode(target, width, height, quality, method);
            if (HasContent(metadata))
            {
                WriteExtended(destination, width, height, hasAlpha: false, default, "VP8 "u8, default, opaque.Span, metadata!);
                return;
            }

            WriteRiff(destination, 4 + ChunkLength(opaque.Length));
            WriteChunk(destination, "VP8 "u8, opaque.Span);
            return;
        }

        // The plane shapes the frame too: chroma weighted by alpha, transparent areas flattened.
        using var frame = Lossy.Vp8Encoder.Encode(target, plane.Span, width, height, quality, method);
        using var alphaChunk = WebPAlpha.Encode(plane.Span, width, height, method);
        if (HasContent(metadata))
        {
            WriteExtended(destination, width, height, hasAlpha: true, alphaChunk.Written, "VP8 "u8, default, frame.Span, metadata!);
            return;
        }

        Span<byte> vp8x = stackalloc byte[10];
        vp8x.Clear();
        vp8x[0] = 0x10;
        WriteUInt24(vp8x[4..], width - 1);
        WriteUInt24(vp8x[7..], height - 1);

        WriteRiff(destination, 4 + ChunkLength(10) + ChunkLength(alphaChunk.Written.Length) + ChunkLength(frame.Length));
        WriteChunk(destination, "VP8X"u8, vp8x);
        WriteChunk(destination, "ALPH"u8, alphaChunk.Written);
        WriteChunk(destination, "VP8 "u8, frame.Span);
    }

    /// <summary>Whether there is metadata a WebP can carry: EXIF, XMP or a colour profile. It has no place for IPTC.</summary>
    internal static bool HasContent(ImageMetadata? metadata) =>
        metadata is not null &&
        (metadata.IccProfile is not null || metadata.Xmp is not null || metadata.Exif is { } exif && (exif.Count > 0 || exif.Unnamed.Length > 0));

    private static bool HasAlpha(ReadOnlySpan<uint> argb)
    {
        foreach (uint pixel in argb)
        {
            if (pixel >> 24 != 0xFF)
                return true;
        }

        return false;
    }

    /// <summary>
    /// A file in the extended layout, which is what carries metadata (WebP container
    /// specification, "Extended File Format"): VP8X with a flag for each thing present, then
    /// in the order the format fixes: the profile, the alpha chunk, the image, EXIF, XMP.
    /// </summary>
    internal static void WriteExtended(Stream destination, int width, int height, bool hasAlpha, ReadOnlySpan<byte> alph,
        ReadOnlySpan<byte> imageTag, ReadOnlySpan<byte> imageLead, ReadOnlySpan<byte> image, ImageMetadata metadata)
    {
        var profile = metadata.IccProfile is { } icc ? icc.Data.Span : default;
        byte[]? exif = metadata.Exif is { } e && (e.Count > 0 || e.Unnamed.Length > 0) ? e.ToBlock() : null;
        var xmp = metadata.Xmp is { } x ? x.WholePacket.Span : default;

        Span<byte> vp8x = stackalloc byte[10];
        vp8x.Clear();
        vp8x[0] = (byte)((profile.IsEmpty ? 0 : 0x20) | (hasAlpha ? 0x10 : 0) | (exif is null ? 0 : 0x08) | (xmp.IsEmpty ? 0 : 0x04));
        WriteUInt24(vp8x[4..], width - 1);
        WriteUInt24(vp8x[7..], height - 1);

        int imageLength = imageLead.Length + image.Length;
        long size = 4 + ChunkLength(10) + ChunkLength(imageLength)
            + (profile.IsEmpty ? 0 : ChunkLength(profile.Length))
            + (alph.IsEmpty ? 0 : ChunkLength(alph.Length))
            + (exif is null ? 0 : ChunkLength(exif.Length))
            + (xmp.IsEmpty ? 0 : ChunkLength(xmp.Length));
        if (size > uint.MaxValue - 8)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, "The image and its metadata are more than a WebP file can hold.");

        WriteRiff(destination, (int)size);
        WriteChunk(destination, "VP8X"u8, vp8x);
        if (!profile.IsEmpty)
            WriteChunk(destination, "ICCP"u8, profile);
        if (!alph.IsEmpty)
            WriteChunk(destination, "ALPH"u8, alph);

        Span<byte> header = stackalloc byte[8];
        imageTag.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)imageLength);
        destination.Write(header);
        destination.Write(imageLead);
        destination.Write(image);
        if ((imageLength & 1) != 0)
            destination.WriteByte(0);

        if (exif is not null)
            WriteChunk(destination, "EXIF"u8, exif);
        if (!xmp.IsEmpty)
            WriteChunk(destination, "XMP "u8, xmp);
    }

    internal static int ChunkLength(int payload) => 8 + payload + (payload & 1);

    internal static void WriteRiff(Stream destination, int size)
    {
        Span<byte> header = stackalloc byte[12];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)size);
        "WEBP"u8.CopyTo(header[8..]);
        destination.Write(header);
    }

    /// <summary>A chunk whose payload is <paramref name="data"/>, padded to even length.</summary>
    internal static void WriteChunk(Stream destination, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> data)
    {
        int size = data.Length;
        Span<byte> header = stackalloc byte[8];
        tag.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)size);
        destination.Write(header);
        destination.Write(data);
        if ((size & 1) != 0)
            destination.WriteByte(0);
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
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
