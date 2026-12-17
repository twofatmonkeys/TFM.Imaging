using System.Buffers.Binary;

namespace TFM.Imaging.Jpeg;

/// <summary>
/// Reads a JPEG's segment headers without decoding its samples. The file is returned whole as
/// <see cref="EncodedImageKind.Jpeg"/>, because a consumer such as a PDF writer can embed it as it
/// is (DCTDecode), which is both faster and smaller than decoding and recompressing.
/// </summary>
/// <remarks>
/// Accepted: baseline, extended sequential and progressive Huffman coded frames (SOF0, SOF1,
/// SOF2) at 8 bits per sample with 1, 3 or 4 components. Everything else (lossless, hierarchical,
/// arithmetic coded, 12-bit) is reported as unsupported rather than passed on, because PDF's
/// DCTDecode filter cannot carry it.
/// </remarks>
internal static class JpegReader
{
    private const byte App0 = 0xE0;
    private const byte App1 = JpegMetadata.App1;
    private const byte App14 = 0xEE;

    /// <summary>
    /// Returns the file undecoded when the options allow, which costs only this header walk, and
    /// otherwise decodes its samples with <see cref="JpegDecoder"/>.
    /// </summary>
    public static DecodedImage Read(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var header = ReadHeader(data, options.ReadExif);
        options.EnsureWithinLimits(ImageFormat.Jpeg, header.Width, header.Height, header.Components * 8);
        return options.AllowEncoded
            ? Build(data, header)
            : JpegDecoder.Decode(data, options, ResolutionOf(header), header.Exif);
    }

    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlyMemory<byte> data)
    {
        var header = ReadHeader(data, readExif: true);
        return (header.Width, header.Height, header.Exif);
    }

    /// <summary>Walks the segments up to the first scan and returns what they say.</summary>
    private static JpegHeader ReadHeader(ReadOnlyMemory<byte> data, bool readExif)
    {
        int width = 0, height = 0, components = 0;
        bool frameFound = false;
        bool adobe = false;
        var jfifResolution = Resolution.Unknown;
        ExifData? exif = null;

        var segments = new JpegSegments(data.Span);
        while (segments.MoveNext())
        {
            byte marker = segments.Marker;
            var payload = segments.Payload;

            switch (marker)
            {
                case JpegSegments.StartOfScan:
                    if (!frameFound)
                        throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG has a scan before its frame header.");
                    return new JpegHeader(width, height, components, adobe, jfifResolution, exif);

                case 0xC0:
                case 0xC1:
                case 0xC2:
                    if (frameFound)
                        throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG has more than one frame header.");
                    (width, height, components) = ReadFrame(payload);
                    frameFound = true;
                    break;

                case 0xC3:
                case >= 0xC5 and <= 0xC7:
                case >= 0xC9 and <= 0xCB:
                case >= 0xCD and <= 0xCF:
                    throw ImagingException.Unsupported(ImageFormat.Jpeg, $"The JPEG is {DescribeFrame(marker)}, which this library does not pass on.");

                case App0:
                    if (payload.Length >= 12 && payload.StartsWith("JFIF\0"u8))
                        jfifResolution = ReadJfifDensity(payload);
                    break;

                case App1:
                    if (exif is null && readExif && payload.StartsWith(JpegMetadata.ExifPrefix))
                        exif = ExifReader.Read(data.Slice(segments.PayloadStart + 6, segments.PayloadLength - 6));
                    break;

                case App14:
                    if (payload.Length >= 12 && payload.StartsWith("Adobe"u8))
                        adobe = true;
                    break;
            }
        }

        // The walk returns the scan segment before it ends, and the scan case returns above.
        throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG ends before its first scan.");
    }

    private static (int Width, int Height, int Components) ReadFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 6)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG frame header is truncated.");

        int precision = payload[0];
        int height = BinaryPrimitives.ReadUInt16BigEndian(payload[1..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(payload[3..]);
        int components = payload[5];

        if (precision != 8)
            throw ImagingException.Unsupported(ImageFormat.Jpeg, $"The JPEG has {precision} bits per sample; only 8 is supported.");
        if (height == 0)
            throw ImagingException.Unsupported(ImageFormat.Jpeg, "The JPEG gives its height in a DNL segment, which is not supported.");
        if (width == 0)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG frame header gives a width of 0.");
        if (components is not (1 or 3 or 4))
            throw ImagingException.Unsupported(ImageFormat.Jpeg, $"The JPEG has {components} colour components; 1, 3 or 4 are supported.");
        if (payload.Length < 6 + components * 3)
            throw ImagingException.Corrupt(ImageFormat.Jpeg, "The JPEG frame header is truncated.");

        return (width, height, components);
    }

    private static Resolution ReadJfifDensity(ReadOnlySpan<byte> payload)
    {
        // JFIF APP0: "JFIF\0", version (2), units (1), X density (2), Y density (2).
        byte units = payload[7];
        int x = BinaryPrimitives.ReadUInt16BigEndian(payload[8..]);
        int y = BinaryPrimitives.ReadUInt16BigEndian(payload[10..]);
        var unit = units switch
        {
            1 => ResolutionUnit.PixelsPerInch,
            2 => ResolutionUnit.PixelsPerCentimetre,
            _ => ResolutionUnit.AspectRatio
        };
        return new Resolution(x, y, unit);
    }

    private static DecodedImage Build(ReadOnlyMemory<byte> data, in JpegHeader header)
    {
        var (width, height, components, adobe, _, exif) = header;
        var colour = components switch
        {
            1 => ColourModel.Grey,
            3 => ColourModel.Rgb,
            _ => ColourModel.Cmyk
        };

        // Adobe applications write four component JPEGs with every sample inverted, and mark
        // them with an APP14 Adobe segment. Without that segment the samples are not inverted.
        bool inverted = components == 4 && adobe;

        var encoded = new EncodedImage(EncodedImageKind.Jpeg, data, inverted);
        return new DecodedImage(ImageFormat.Jpeg, width, height, colour, 8, pixels: null,
            encoded: encoded, resolution: ResolutionOf(header), exif: exif);
    }

    /// <summary>The JFIF density when it gives a real unit, else the EXIF resolution, else the JFIF aspect ratio.</summary>
    private static Resolution ResolutionOf(in JpegHeader header) =>
        header.JfifResolution.IsKnown ? header.JfifResolution
        : header.Exif is not null && header.Exif.TryGetResolution(out var fromExif) ? fromExif
        : header.JfifResolution;

    private static string DescribeFrame(byte marker) => marker switch
    {
        0xC3 => "lossless (SOF3)",
        0xC5 or 0xC6 or 0xC7 => $"hierarchical (SOF{marker - 0xC0})",
        _ => $"arithmetic coded (SOF{marker - 0xC0})"
    };

    /// <summary>What the segments before the first scan say.</summary>
    private readonly record struct JpegHeader(int Width, int Height, int Components, bool Adobe, Resolution JfifResolution, ExifData? Exif);
}
