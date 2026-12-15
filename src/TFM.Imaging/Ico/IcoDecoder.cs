using System.Buffers.Binary;
using TFM.Imaging.Bmp;
using TFM.Imaging.Png;

namespace TFM.Imaging.Ico;

/// <summary>
/// Decodes a Windows icon (.ico) by choosing one of the images it holds: the largest, and of
/// those the deepest, which is the one a browser shows for a favicon at its largest size.
/// </summary>
/// <remarks>
/// An image is either a PNG, decoded by <see cref="PngDecoder"/>, or a DIB: a BMP without its file
/// header, decoded by <see cref="BmpDecoder"/>, with the AND mask below it as transparency. The
/// directory's own sizes choose the image; the image's header gives the size reported. Cursors
/// (.cur), which share the layout, are not claimed.
/// </remarks>
internal static class IcoDecoder
{
    private const int DirectorySize = 6;
    private const int EntrySize = 16;

    /// <summary>
    /// Reserved 0, type 1 (icon), at least one image, and room for its directory entry. Four fixed
    /// bytes are a weak signature, so it is checked after every stronger one.
    /// </summary>
    public static bool IsSignature(ReadOnlySpan<byte> data) =>
        data.Length >= DirectorySize + EntrySize && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0 &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) > 0;

    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var image = ChooseImage(data);
        if (IsPng(image.Span))
            return PngDecoder.Decode(image, options).WithSource(ImageFormat.Ico);

        var dib = image.Span;
        return BmpDecoder.Decode(dib, BmpHeader.ReadIconDib(dib), options, icon: true).WithSource(ImageFormat.Ico);
    }

    /// <summary>The chosen image's size from its own header. Icons carry no EXIF.</summary>
    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlyMemory<byte> data)
    {
        var image = ChooseImage(data);
        if (IsPng(image.Span))
        {
            var (width, height, _) = PngDecoder.Identify(image);
            return (width, height, null);
        }

        var header = BmpHeader.ReadIconDib(image.Span);
        return (header.Width, header.Height, null);
    }

    private static bool IsPng(ReadOnlySpan<byte> image) => image.StartsWith(ImageDecoder.PngSignature);

    /// <summary>
    /// The data of the largest image by the directory's sizes (0 means 256), the deepest on a tie.
    /// Entries whose data lies outside the file are passed over; an image cut short by the end of
    /// the file is kept, and its decoder decides what to make of it.
    /// </summary>
    private static ReadOnlyMemory<byte> ChooseImage(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (!IsSignature(span))
            throw Corrupt("The icon directory is truncated.");

        int count = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
        int bestOffset = -1, bestLength = 0, bestBits = -1;
        long bestArea = -1;
        for (int i = 0; i < count; i++)
        {
            int at = DirectorySize + i * EntrySize;
            if (at + EntrySize > span.Length)
                break;

            var entry = span.Slice(at, EntrySize);
            int width = entry[0] == 0 ? 256 : entry[0];
            int height = entry[1] == 0 ? 256 : entry[1];
            int bits = BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (offset < DirectorySize || offset >= span.Length || length == 0)
                continue;

            long area = (long)width * height;
            if (area > bestArea || (area == bestArea && bits > bestBits))
            {
                bestArea = area;
                bestBits = bits;
                bestOffset = (int)offset;
                bestLength = (int)Math.Min(length, (uint)(span.Length - offset));
            }
        }

        if (bestOffset < 0)
            throw Corrupt("The icon has no image whose data lies inside the file.");
        return data.Slice(bestOffset, bestLength);
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Ico, message);
}
