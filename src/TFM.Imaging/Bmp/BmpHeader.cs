using System.Buffers.Binary;
using System.Numerics;

namespace TFM.Imaging.Bmp;

/// <summary>How a BMP's pixel data is stored.</summary>
internal enum BmpCompression
{
    /// <summary>Uncompressed rows, at the default channel layout for the bit depth.</summary>
    None,

    /// <summary>Uncompressed 16 or 32-bit rows whose channels are given by bit masks.</summary>
    BitFields,

    /// <summary>Run-length encoded 8-bit indices.</summary>
    Rle8,

    /// <summary>Run-length encoded 4-bit indices.</summary>
    Rle4,

    /// <summary>Run-length encoded 24-bit pixels (OS/2 2.x).</summary>
    Rle24
}

/// <summary>
/// The parts of a BMP's file header, info header, bit masks and palette a decoder needs, checked
/// against each other and against the data.
/// </summary>
internal readonly record struct BmpHeader(
    int Width,
    int Height,
    bool TopDown,
    int BitsPerPixel,
    BmpCompression Compression,
    uint RedMask,
    uint GreenMask,
    uint BlueMask,
    uint AlphaMask,
    int PaletteStart,
    int PaletteEntrySize,
    int PaletteCount,
    int PixelStart,
    Resolution Resolution)
{
    private const int FileHeaderSize = 14;
    private const int CoreHeaderSize = 12;
    private const int InfoHeaderSize = 40;

    /// <summary>The largest info header accepted: V5 is 124 bytes, and nothing longer exists.</summary>
    private const int MaxInfoHeaderSize = 1024;

    /// <summary>Whether the pixels are indices into the palette.</summary>
    public bool IsIndexed => BitsPerPixel <= 8;

    /// <summary>Whether the pixel data is run-length encoded.</summary>
    public bool IsRle => Compression is BmpCompression.Rle8 or BmpCompression.Rle4 or BmpCompression.Rle24;

    /// <summary>
    /// Whether a BMP's first bytes are a file header followed by an info header size this decoder
    /// knows. "BM" alone is too weak a signature to claim a file by.
    /// </summary>
    public static bool IsSignature(ReadOnlySpan<byte> data) =>
        data.Length >= FileHeaderSize + 4 && data[0] == (byte)'B' && data[1] == (byte)'M' &&
        IsKnownHeaderSize(BinaryPrimitives.ReadUInt32LittleEndian(data[FileHeaderSize..]));

    private static bool IsKnownHeaderSize(uint size) => size == CoreHeaderSize || size is >= 16 and <= MaxInfoHeaderSize;

    /// <summary>
    /// OS/2 2.x info headers are 16 to 64 bytes, a prefix of their 64-byte structure. 40, 52 and 56
    /// are the Windows sizes, which share the first 40 bytes but number the compressions differently.
    /// </summary>
    private static bool IsOs2HeaderSize(uint size) => size is >= 16 and <= 64 and not (40 or 52 or 56);

    public static BmpHeader Read(ReadOnlySpan<byte> span)
    {
        if (!IsSignature(span))
            throw Corrupt("The BMP file header is truncated or its info header size is not one BMP uses.");

        uint pixelOffset = BinaryPrimitives.ReadUInt32LittleEndian(span[10..]);
        int headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[FileHeaderSize..]);
        int headerEnd = FileHeaderSize + headerSize;
        if (headerEnd > span.Length)
            throw Corrupt("The BMP info header is truncated.");

        var info = span.Slice(FileHeaderSize, headerSize);
        return headerSize == CoreHeaderSize
            ? ReadCore(span, info, headerEnd, pixelOffset)
            : ReadInfo(span, info, headerEnd, pixelOffset, IsOs2HeaderSize((uint)headerSize));
    }

    /// <summary>
    /// The DIB of one icon image: a BITMAPINFOHEADER with no file header, whose height counts the
    /// colour rows and the AND mask rows below them, so the image is half as tall. Offsets in the
    /// result are relative to <paramref name="dib"/>.
    /// </summary>
    public static BmpHeader ReadIconDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < InfoHeaderSize)
            throw ImagingException.Corrupt(ImageFormat.Ico, "An icon image's bitmap header is truncated.");

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (size is < InfoHeaderSize or > MaxInfoHeaderSize || size > dib.Length)
            throw ImagingException.Corrupt(ImageFormat.Ico, $"An icon image's bitmap header is {size} bytes, which is not a BITMAPINFOHEADER.");

        // The pixels follow the palette directly, so an offset of 0 puts them there.
        var header = ReadInfo(dib, dib[..(int)size], (int)size, 0, os2: false);
        if (header.Height < 2)
            throw ImagingException.Corrupt(ImageFormat.Ico, $"An icon image's bitmap height of {header.Height} leaves no rows for the image.");
        return header with { Height = header.Height / 2 };
    }

    /// <summary>BITMAPCOREHEADER (Windows 2.x and OS/2 1.x): 16-bit size, bottom-up, a 3-byte palette.</summary>
    private static BmpHeader ReadCore(ReadOnlySpan<byte> span, ReadOnlySpan<byte> info, int headerEnd, uint pixelOffset)
    {
        int width = BinaryPrimitives.ReadUInt16LittleEndian(info[4..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(info[6..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(info[10..]);
        if (bits is not (1 or 2 or 4 or 8 or 24))
            throw Corrupt($"The BMP has {bits} bits per pixel, which a core header does not allow.");

        return Complete(span, width, height, false, bits, BmpCompression.None, default, headerEnd, 3, 0, pixelOffset, Resolution.Unknown);
    }

    /// <summary>BITMAPINFOHEADER and its later versions (V2 to V5), and OS/2 2.x BITMAPINFOHEADER2.</summary>
    private static BmpHeader ReadInfo(ReadOnlySpan<byte> span, ReadOnlySpan<byte> info, int headerEnd, uint pixelOffset, bool os2)
    {
        int size = info.Length;
        int width = BinaryPrimitives.ReadInt32LittleEndian(info[4..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(info[8..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(info[14..]);
        uint compression = size >= 20 ? BinaryPrimitives.ReadUInt32LittleEndian(info[16..]) : 0;
        int xPerMetre = size >= 28 ? BinaryPrimitives.ReadInt32LittleEndian(info[24..]) : 0;
        int yPerMetre = size >= 32 ? BinaryPrimitives.ReadInt32LittleEndian(info[28..]) : 0;
        uint coloursUsed = size >= 36 ? BinaryPrimitives.ReadUInt32LittleEndian(info[32..]) : 0;

        if (height == int.MinValue)
            throw Corrupt("The BMP height is not valid.");
        bool topDown = height < 0;
        height = Math.Abs(height);

        var kind = os2 ? Os2Compression(compression, bits) : WindowsCompression(compression, bits);
        CheckBitsPerPixel(kind, bits);

        // Bit masks: in the header from V2 (52 bytes) on, otherwise right after a 40-byte header.
        // The V3 alpha mask applies to BI_BITFIELDS only, as the other masks do.
        var masks = DefaultMasks(bits);
        int afterMasks = headerEnd;
        if (kind == BmpCompression.BitFields)
        {
            bool alphaToo = compression == 6;
            ReadOnlySpan<byte> source;
            if (size >= 52)
            {
                source = info[40..];
            }
            else
            {
                afterMasks = headerEnd + (alphaToo ? 16 : 12);
                if (afterMasks > span.Length)
                    throw Corrupt("The BMP bit masks are truncated.");
                source = span[headerEnd..afterMasks];
            }

            masks = new Masks(
                BinaryPrimitives.ReadUInt32LittleEndian(source),
                BinaryPrimitives.ReadUInt32LittleEndian(source[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
                (alphaToo || size >= 56) && source.Length >= 16 ? BinaryPrimitives.ReadUInt32LittleEndian(source[12..]) : 0);

            // Some writers set BI_BITFIELDS and leave the masks empty; they mean the default layout.
            if (masks.Red == 0 && masks.Green == 0 && masks.Blue == 0)
                masks = DefaultMasks(bits) with { Alpha = masks.Alpha };
            CheckMasks(masks, bits);
        }

        var resolution = xPerMetre > 0 && yPerMetre > 0
            ? new Resolution(xPerMetre / 100.0, yPerMetre / 100.0, ResolutionUnit.PixelsPerCentimetre)
            : Resolution.Unknown;

        return Complete(span, width, height, topDown, bits, kind, masks, afterMasks, 4, coloursUsed, pixelOffset, resolution);
    }

    private static BmpCompression WindowsCompression(uint compression, int bits) => compression switch
    {
        0 => BmpCompression.None,
        1 => BmpCompression.Rle8,
        2 => BmpCompression.Rle4,
        3 when bits == 1 => throw Unsupported("The BMP uses OS/2 Huffman 1D compression."),
        3 or 6 => BmpCompression.BitFields,
        4 => throw Unsupported("The BMP holds a JPEG (BI_JPEG), which only printers take."),
        5 => throw Unsupported("The BMP holds a PNG (BI_PNG), which only printers take."),
        11 or 12 or 13 => throw Unsupported("The BMP is CMYK (BI_CMYK), which only metafiles use."),
        _ => throw Corrupt($"The BMP has compression {compression}, which is not a BMP compression.")
    };

    private static BmpCompression Os2Compression(uint compression, int bits) => compression switch
    {
        0 => BmpCompression.None,
        1 => BmpCompression.Rle8,
        2 => BmpCompression.Rle4,
        3 => throw Unsupported("The BMP uses OS/2 Huffman 1D compression."),
        4 => BmpCompression.Rle24,
        _ => throw Corrupt($"The BMP has compression {compression}, which OS/2 does not define.")
    };

    private static void CheckBitsPerPixel(BmpCompression kind, int bits)
    {
        bool valid = kind switch
        {
            BmpCompression.None => bits is 1 or 2 or 4 or 8 or 16 or 24 or 32,
            BmpCompression.BitFields => bits is 16 or 32,
            BmpCompression.Rle8 => bits == 8,
            BmpCompression.Rle4 => bits == 4,
            BmpCompression.Rle24 => bits == 24,
            _ => false
        };

        if (!valid)
        {
            if (kind == BmpCompression.None && bits == 64)
                throw Unsupported("The BMP has 64 bits per pixel.");
            throw Corrupt($"The BMP has {bits} bits per pixel, which {kind} compression does not allow.");
        }
    }

    /// <summary>The channel layout uncompressed 16 and 32-bit pixels have without masks: 5-5-5 and 8-8-8-8.</summary>
    private static Masks DefaultMasks(int bits) => bits switch
    {
        16 => new Masks(0x7C00, 0x03E0, 0x001F, 0),
        32 => new Masks(0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000),
        _ => default
    };

    /// <summary>Each mask must be one run of bits inside the pixel, and no two may overlap.</summary>
    private static void CheckMasks(in Masks masks, int bits)
    {
        uint all = 0;
        foreach (uint mask in (ReadOnlySpan<uint>)[masks.Red, masks.Green, masks.Blue, masks.Alpha])
        {
            if (mask == 0)
                continue;
            uint run = mask >> BitOperations.TrailingZeroCount(mask);
            if ((run & (run + 1)) != 0)
                throw Corrupt($"The BMP bit mask 0x{mask:X8} is not one run of bits.");
            if (bits < 32 && mask >> bits != 0)
                throw Corrupt($"The BMP bit mask 0x{mask:X8} does not fit a {bits}-bit pixel.");
            if ((all & mask) != 0)
                throw Corrupt("The BMP bit masks overlap.");
            all |= mask;
        }
    }

    private static BmpHeader Complete(ReadOnlySpan<byte> span, int width, int height, bool topDown, int bits, BmpCompression kind,
        Masks masks, int paletteStart, int entrySize, uint coloursUsed, uint pixelOffset, Resolution resolution)
    {
        if (width <= 0 || height <= 0)
            throw Corrupt($"The BMP size {width} x {height} is not valid.");

        int count = 0;
        int dataStart = paletteStart;
        if (bits <= 8)
        {
            // The palette ends where the pixels start, whatever the header claims, and holds no
            // more entries than the depth can index.
            long declared = coloursUsed == 0 || coloursUsed > 1u << bits ? 1 << bits : coloursUsed;
            if (pixelOffset >= paletteStart)
                declared = Math.Min(declared, (pixelOffset - paletteStart) / entrySize);
            count = (int)declared;
            if (count == 0)
                throw Corrupt("The BMP has no palette.");

            dataStart = paletteStart + count * entrySize;
            if (dataStart > span.Length)
                throw Corrupt("The BMP palette is truncated.");
        }

        // An offset into the headers or palette is wrong; the pixels can only follow them.
        long pixelStart = pixelOffset >= dataStart ? pixelOffset : dataStart;
        if (pixelStart > span.Length)
            throw Corrupt("The BMP ends before its pixel data.");

        return new BmpHeader(width, height, topDown, bits, kind, masks.Red, masks.Green, masks.Blue, masks.Alpha,
            paletteStart, entrySize, count, (int)pixelStart, resolution);
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Bmp, message);

    private static ImagingException Unsupported(string message) => ImagingException.Unsupported(ImageFormat.Bmp, message);

    private readonly record struct Masks(uint Red, uint Green, uint Blue, uint Alpha);
}
