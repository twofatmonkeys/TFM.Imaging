using System.Buffers.Binary;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Png;

/// <summary>
/// Decodes PNG: every colour type and bit depth, Adam7 interlacing, PLTE, tRNS, pHYs and eXIf.
/// Other ancillary chunks (gAMA, iCCP, sRGB, text and so on) are skipped.
/// </summary>
/// <remarks>
/// Where a PDF can embed the IDAT zlib stream as it is (FlateDecode with PNG predictors: not
/// interlaced, at most 8 bits per sample, no alpha channel, transparency at most a colour key),
/// the stream is handed back undecoded, which avoids an inflate and deflate round trip. Everything
/// else is decoded to the image's native layout; see <see cref="DecodedImage"/>.
/// </remarks>
internal static class PngDecoder
{
    private const ImageFormat Format = ImageFormat.Png;

    private const uint Ihdr = 0x49484452;
    private const uint Plte = 0x504C5445;
    private const uint Idat = 0x49444154;
    private const uint Iend = 0x49454E44;
    private const uint Trns = 0x74524E53;
    private const uint Phys = 0x70485973;
    private const uint Exif = 0x65584966;

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var file = ReadChunks(data, options.ReadExif);
        var header = file.Header;
        var layout = PngLayout.Plan(file, data.Span);

        bool passThrough = options.AllowEncoded && !header.Interlaced && header.BitDepth <= 8
            && header.ColourType is PngHeader.Grey or PngHeader.Rgb or PngHeader.Palette
            && layout.Alpha == AlphaKind.None;

        int outputBits = DecodedImage.ComponentsOf(layout.Colour) * layout.BitsPerComponent;
        options.EnsureWithinLimits(Format, header.Width, header.Height, outputBits + (passThrough || layout.Alpha == AlphaKind.None ? 0 : 8));

        return passThrough
            ? PassThrough(data, file, layout)
            : PngPixels.Decode(data, file, layout, options);
    }

    private static DecodedImage PassThrough(ReadOnlyMemory<byte> data, PngFile file, PngLayout layout)
    {
        var span = data.Span;

        // The consumer inflates the stream, not this library, so only the zlib header can be
        // checked here: the rest is checked by whoever decodes it.
        CheckZlibStart(span, file.Idat);

        long total = 0;
        int nonEmpty = 0;
        Segment single = default;
        foreach (var segment in file.Idat)
        {
            total += segment.Length;
            if (segment.Length > 0)
            {
                nonEmpty++;
                single = segment;
            }
        }

        PooledBuffer? joined = null;
        ReadOnlyMemory<byte> encoded;
        if (nonEmpty == 1)
        {
            encoded = data.Slice(single.Offset, single.Length);
        }
        else
        {
            joined = PooledBuffer.Rent((int)total);
            CopyFromSegments(span, file.Idat, joined.Span);
            encoded = joined.Memory;
        }

        try
        {
            var header = file.Header;
            return new DecodedImage(Format, header.Width, header.Height, layout.Colour, layout.BitsPerComponent, pixels: null,
                palette: layout.Palette, colourKey: layout.ColourKey, encoded: new EncodedImage(EncodedImageKind.PngDeflate, encoded),
                encodedBuffer: joined, resolution: file.Resolution, exif: file.Exif);
        }
        catch
        {
            joined?.Dispose();
            throw;
        }
    }

    /// <summary>Fills <paramref name="into"/> from the start of the IDAT payloads, across chunk boundaries, and returns the bytes copied.</summary>
    private static int CopyFromSegments(ReadOnlySpan<byte> data, List<Segment> segments, Span<byte> into)
    {
        int written = 0;
        foreach (var segment in segments)
        {
            if (written == into.Length)
                break;
            int n = Math.Min(segment.Length, into.Length - written);
            data.Slice(segment.Offset, n).CopyTo(into[written..]);
            written += n;
        }
        return written;
    }

    /// <summary>
    /// Checks the two byte zlib header PNG requires, which may straddle IDAT chunks: deflate, a
    /// window of at most 32K and no preset dictionary.
    /// </summary>
    internal static void CheckZlibStart(ReadOnlySpan<byte> data, List<Segment> segments)
    {
        Span<byte> head = stackalloc byte[2];
        if (CopyFromSegments(data, segments, head) < 2)
            throw ImagingException.Corrupt(Format, "The PNG image data is too short to be a zlib stream.");

        byte cmf = head[0], flg = head[1];
        bool valid = (cmf & 0x0F) == 8 && cmf >> 4 <= 7 && (cmf << 8 | flg) % 31 == 0 && (flg & 0x20) == 0;
        if (!valid)
            throw ImagingException.Corrupt(Format, $"The PNG image data does not start with a valid zlib header (0x{cmf:X2} 0x{flg:X2}).");
    }

    /// <summary>The size and EXIF from a walk over the chunks; no image data is inflated.</summary>
    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlyMemory<byte> data)
    {
        var file = ReadChunks(data, readExif: true);
        return (file.Header.Width, file.Header.Height, file.Exif);
    }

    private static PngFile ReadChunks(ReadOnlyMemory<byte> data, bool readExif)
    {
        var span = data.Span;
        if (span.Length < 8 || !span[..8].SequenceEqual(ImageDecoder.PngSignature))
            throw ImagingException.Corrupt(Format, "The data does not start with the PNG signature.");

        PngHeader? header = null;
        int paletteOffset = -1, paletteLength = 0;
        int transparencyOffset = -1, transparencyLength = 0;
        var idat = new List<Segment>();
        bool idatEnded = false;
        var resolution = Resolution.Unknown;
        bool resolutionSeen = false;
        ExifData? exif = null;
        bool exifSeen = false;

        // CRCs are not verified: every read below is bounds checked, so a damaged chunk cannot do
        // harm, and checking them would cost a pass over the whole file for no gain in safety.
        int pos = 8;
        while (pos < span.Length)
        {
            if (span.Length - pos < 12)
                throw ImagingException.Corrupt(Format, "A PNG chunk is truncated.");

            uint length = BinaryPrimitives.ReadUInt32BigEndian(span[pos..]);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(span[(pos + 4)..]);
            if (length > (uint)(span.Length - pos - 12))
                throw ImagingException.Corrupt(Format, $"The PNG chunk {TypeName(type)} is truncated.");
            if (!IsChunkType(type))
                throw ImagingException.Corrupt(Format, "A PNG chunk has an invalid type code.");

            int payload = pos + 8;
            int size = (int)length;
            pos = payload + size + 4;

            if (header is null && type != Ihdr)
                throw ImagingException.Corrupt(Format, "The PNG does not start with an IHDR chunk.");

            if (type == Idat)
            {
                if (idatEnded)
                    throw ImagingException.Corrupt(Format, "The PNG's IDAT chunks are not consecutive.");
                idat.Add(new Segment(payload, size));
                continue;
            }

            if (idat.Count > 0)
                idatEnded = true;

            switch (type)
            {
                case Ihdr:
                    if (header is not null)
                        throw ImagingException.Corrupt(Format, "The PNG has more than one IHDR chunk.");
                    header = PngHeader.Read(span.Slice(payload, size));
                    break;

                case Plte:
                    if (paletteOffset >= 0)
                        throw ImagingException.Corrupt(Format, "The PNG has more than one PLTE chunk.");
                    paletteOffset = payload;
                    paletteLength = size;
                    break;

                case Trns:
                    if (transparencyOffset < 0)
                    {
                        transparencyOffset = payload;
                        transparencyLength = size;
                    }
                    break;

                case Phys:
                    if (!resolutionSeen && size == 9)
                    {
                        resolutionSeen = true;
                        resolution = ReadPhysicalSize(span.Slice(payload, size));
                    }
                    break;

                case Exif:
                    if (!exifSeen && readExif)
                    {
                        exifSeen = true;
                        exif = ExifReader.Read(data.Slice(payload, size));
                    }
                    break;

                case Iend:
                    pos = span.Length;
                    break;

                default:
                    // Bit 5 of the first byte clear marks a critical chunk, which a decoder that
                    // does not know it must not ignore.
                    if ((type & 0x2000_0000) == 0)
                        throw ImagingException.Unsupported(Format, $"The PNG has a critical chunk {TypeName(type)} this library does not know.");
                    break;
            }
        }

        if (header is null)
            throw ImagingException.Corrupt(Format, "The PNG has no IHDR chunk.");
        if (idat.Count == 0)
            throw ImagingException.Corrupt(Format, "The PNG has no IDAT chunk.");

        return new PngFile(header.Value, idat, paletteOffset, paletteLength, transparencyOffset, transparencyLength, resolution, exif);
    }

    private static Resolution ReadPhysicalSize(ReadOnlySpan<byte> payload)
    {
        uint x = BinaryPrimitives.ReadUInt32BigEndian(payload);
        uint y = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
        if (x == 0 || y == 0)
            return Resolution.Unknown;

        return payload[8] switch
        {
            0 => new Resolution(x, y, ResolutionUnit.AspectRatio),
            1 => new Resolution(x / 100.0, y / 100.0, ResolutionUnit.PixelsPerCentimetre),
            _ => Resolution.Unknown
        };
    }

    private static bool IsChunkType(uint type)
    {
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            uint c = (type >> shift) & 0xFF;
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
                return false;
        }

        return true;
    }

    private static string TypeName(uint type) => IsChunkType(type)
        ? string.Create(4, type, static (chars, t) =>
        {
            for (int i = 0; i < 4; i++)
                chars[i] = (char)((t >> (24 - 8 * i)) & 0xFF);
        })
        : $"0x{type:X8}";
}

/// <summary>Where one IDAT payload sits in the file.</summary>
internal readonly record struct Segment(int Offset, int Length);

/// <summary>The chunks of a PNG that decoding needs, as offsets into the file.</summary>
internal sealed record PngFile(
    PngHeader Header,
    List<Segment> Idat,
    int PaletteOffset,
    int PaletteLength,
    int TransparencyOffset,
    int TransparencyLength,
    Resolution Resolution,
    ExifData? Exif);

/// <summary>The IHDR chunk.</summary>
internal readonly record struct PngHeader(int Width, int Height, int BitDepth, int ColourType, bool Interlaced)
{
    public const int Grey = 0;
    public const int Rgb = 2;
    public const int Palette = 3;
    public const int GreyAlpha = 4;
    public const int Rgba = 6;

    /// <summary>Samples per pixel in the file.</summary>
    public int Channels => ColourType switch
    {
        Rgb => 3,
        GreyAlpha => 2,
        Rgba => 4,
        _ => 1
    };

    public int BitsPerPixel => Channels * BitDepth;

    /// <summary>The filter distance: bytes per complete pixel, at least 1.</summary>
    public int FilterBytes => Math.Max(1, BitsPerPixel / 8);

    /// <summary>Bytes in one row of <paramref name="width"/> pixels, without its filter type byte.</summary>
    public long RowBytes(long width) => (width * BitsPerPixel + 7) / 8;

    public static PngHeader Read(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 13)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG IHDR chunk is {payload.Length} bytes; it must be 13.");

        uint width = BinaryPrimitives.ReadUInt32BigEndian(payload);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
        int depth = payload[8];
        int colourType = payload[9];

        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG image size {width} x {height} is not valid.");

        bool validDepth = colourType switch
        {
            Grey => depth is 1 or 2 or 4 or 8 or 16,
            Palette => depth is 1 or 2 or 4 or 8,
            Rgb or GreyAlpha or Rgba => depth is 8 or 16,
            _ => throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG colour type {colourType} is not valid.")
        };
        if (!validDepth)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG bit depth {depth} is not valid for colour type {colourType}.");

        // Only compression method 0 (deflate) and filter method 0 have ever been defined.
        if (payload[10] != 0)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG compression method {payload[10]} is not valid.");
        if (payload[11] != 0)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG filter method {payload[11]} is not valid.");
        if (payload[12] > 1)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG interlace method {payload[12]} is not valid.");

        return new PngHeader((int)width, (int)height, depth, colourType, payload[12] == 1);
    }
}

/// <summary>How each unfiltered row becomes output samples.</summary>
internal enum RowKind
{
    /// <summary>The unfiltered row is already the output row: grey or palette at 1 to 8 bits, RGB at 8.</summary>
    Copy,
    Grey16,
    Rgb16,
    GreyAlpha8,
    GreyAlpha16,
    Rgba8,
    Rgba16
}

/// <summary>Where the alpha plane comes from, if there is one.</summary>
internal enum AlphaKind
{
    None,

    /// <summary>The file's alpha channel (colour types 4 and 6).</summary>
    Channel,

    /// <summary>A 16-bit tRNS colour, compared at full depth before the samples are reduced to 8 bits.</summary>
    Key16,

    /// <summary>Palette tRNS with partial alpha or more than one transparent index.</summary>
    Palette
}

/// <summary>The output form chosen for an image, and how to produce it.</summary>
internal sealed class PngLayout
{
    private PngLayout(ColourModel colour, int bitsPerComponent, RowKind rows)
    {
        Colour = colour;
        BitsPerComponent = bitsPerComponent;
        Rows = rows;
    }

    public ColourModel Colour { get; }

    public int BitsPerComponent { get; }

    public RowKind Rows { get; }

    public AlphaKind Alpha { get; private set; }

    public byte[]? Palette { get; private set; }

    public ColourKey? ColourKey { get; private set; }

    /// <summary>For <see cref="AlphaKind.Palette"/>: the alpha of each of the 256 possible indices.</summary>
    public byte[]? PaletteAlpha { get; private set; }

    /// <summary>For <see cref="AlphaKind.Key16"/>: the transparent grey, or red, green and blue, at 16 bits.</summary>
    public int[]? Key16 { get; private set; }

    public static PngLayout Plan(PngFile file, ReadOnlySpan<byte> data)
    {
        var header = file.Header;
        bool wide = header.BitDepth == 16;
        var transparency = file.TransparencyOffset >= 0
            ? data.Slice(file.TransparencyOffset, file.TransparencyLength)
            : [];

        switch (header.ColourType)
        {
            case PngHeader.Grey:
            {
                var layout = new PngLayout(ColourModel.Grey, wide ? 8 : header.BitDepth, wide ? RowKind.Grey16 : RowKind.Copy);
                if (transparency.Length == 2)
                {
                    int value = BinaryPrimitives.ReadUInt16BigEndian(transparency);
                    if (wide)
                        layout.SetKey16([value]);
                    else if (value < 1 << header.BitDepth)
                        layout.ColourKey = new ColourKey(value, value);
                }
                return layout;
            }

            case PngHeader.Rgb:
            {
                var layout = new PngLayout(ColourModel.Rgb, 8, wide ? RowKind.Rgb16 : RowKind.Copy);
                if (transparency.Length == 6)
                {
                    int r = BinaryPrimitives.ReadUInt16BigEndian(transparency);
                    int g = BinaryPrimitives.ReadUInt16BigEndian(transparency[2..]);
                    int b = BinaryPrimitives.ReadUInt16BigEndian(transparency[4..]);
                    if (wide)
                        layout.SetKey16([r, g, b]);
                    else if (r <= 255 && g <= 255 && b <= 255)
                        layout.ColourKey = new ColourKey(r, r, g, g, b, b);
                }
                return layout;
            }

            case PngHeader.Palette:
                return PlanPalette(file, data, transparency);

            case PngHeader.GreyAlpha:
                return new PngLayout(ColourModel.Grey, 8, wide ? RowKind.GreyAlpha16 : RowKind.GreyAlpha8) { Alpha = AlphaKind.Channel };

            default:
                return new PngLayout(ColourModel.Rgb, 8, wide ? RowKind.Rgba16 : RowKind.Rgba8) { Alpha = AlphaKind.Channel };
        }
    }

    private void SetKey16(int[] key)
    {
        // Reducing 16-bit samples to their high byte could merge other colours into the key, so
        // the key is applied at full depth and becomes an alpha plane.
        Alpha = AlphaKind.Key16;
        Key16 = key;
    }

    private static PngLayout PlanPalette(PngFile file, ReadOnlySpan<byte> data, ReadOnlySpan<byte> transparency)
    {
        var header = file.Header;
        if (file.PaletteOffset < 0)
            throw ImagingException.Corrupt(ImageFormat.Png, "The PNG is palette based but has no PLTE chunk.");
        if (file.PaletteLength == 0 || file.PaletteLength % 3 != 0 || file.PaletteLength > 768)
            throw ImagingException.Corrupt(ImageFormat.Png, $"The PNG PLTE chunk is {file.PaletteLength} bytes; it must hold 1 to 256 RGB entries.");

        // Entries beyond what the bit depth can index are unreachable, so they are dropped. A
        // shorter palette is padded with black to the full 2^depth: an index beyond the PLTE then
        // shows black, as browsers show it, where a PDF reader would clamp it to the last entry.
        // Padding always, rather than only when such an index occurs, keeps the encoded path,
        // which never sees the indices, the same as the decoded one, for at most 768 bytes.
        int capacity = 1 << header.BitDepth;
        int entries = Math.Min(file.PaletteLength / 3, capacity);
        var palette = new byte[capacity * 3];
        data.Slice(file.PaletteOffset, entries * 3).CopyTo(palette);

        var layout = new PngLayout(ColourModel.Indexed, header.BitDepth, RowKind.Copy) { Palette = palette };

        transparency = transparency[..Math.Min(transparency.Length, entries)];
        int transparent = 0, partial = 0, transparentIndex = -1;
        for (int i = 0; i < transparency.Length; i++)
        {
            if (transparency[i] == 0)
            {
                transparent++;
                transparentIndex = i;
            }
            else if (transparency[i] != 255)
            {
                partial++;
            }
        }

        if (partial == 0 && transparent == 1)
        {
            layout.ColourKey = new ColourKey(transparentIndex, transparentIndex);
        }
        else if (partial > 0 || transparent > 1)
        {
            var table = new byte[256];
            table.AsSpan().Fill(255);
            transparency.CopyTo(table);
            layout.Alpha = AlphaKind.Palette;
            layout.PaletteAlpha = table;
        }

        return layout;
    }
}
