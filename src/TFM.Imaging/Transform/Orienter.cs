using System.Runtime.InteropServices;

namespace TFM.Imaging.Transform;

/// <summary>
/// Applies an EXIF orientation to working pixels. Every orientation is one remap: stored pixel
/// (x, y) lands at destination pixel <c>start + x * stepX + y * stepY</c>, so a single loop per
/// pixel size serves all eight, with the orientation's choice made once per image.
/// </summary>
internal static class Orienter
{
    public static PixelImage Apply(PixelImage image, ImageOrientation orientation)
    {
        int w = image.Width, h = image.Height;
        bool swap = orientation >= ImageOrientation.LeftTop;
        var result = PixelImage.CreateUninitialised(swap ? h : w, swap ? w : h, image.Layout);
        var source = image.Span;
        var target = result.Span;

        if (orientation == ImageOrientation.TopLeft)
        {
            source.CopyTo(target);
            return result;
        }

        // Destination widths: w when the axes stay, h when they swap.
        var (start, stepX, stepY) = orientation switch
        {
            ImageOrientation.TopRight => (w - 1, -1, w),
            ImageOrientation.BottomRight => ((h - 1) * w + w - 1, -1, -w),
            ImageOrientation.BottomLeft => ((h - 1) * w, 1, -w),
            ImageOrientation.LeftTop => (0, h, 1),
            ImageOrientation.RightTop => (h - 1, h, -1),
            ImageOrientation.RightBottom => ((w - 1) * h + h - 1, -h, -1),
            _ => ((w - 1) * h, -h, 1) // LeftBottom
        };

        switch (image.BytesPerPixel)
        {
            case 1:
                Remap(source, target, w, h, start, stepX, stepY);
                break;
            case 4:
                Remap(MemoryMarshal.Cast<byte, uint>(source), MemoryMarshal.Cast<byte, uint>(target), w, h, start, stepX, stepY);
                break;
            default:
                Remap3(source, target, w, h, start, stepX, stepY);
                break;
        }

        return result;
    }

    private static void Remap<T>(ReadOnlySpan<T> source, Span<T> target, int w, int h, int start, int stepX, int stepY)
        where T : unmanaged
    {
        for (int y = 0; y < h; y++)
        {
            var row = source.Slice(y * w, w);
            int at = start + y * stepY;
            for (int x = 0; x < w; x++, at += stepX)
                target[at] = row[x];
        }
    }

    private static void Remap3(ReadOnlySpan<byte> source, Span<byte> target, int w, int h, int start, int stepX, int stepY)
    {
        for (int y = 0; y < h; y++)
        {
            var row = source.Slice(y * w * 3, w * 3);
            int at = (start + y * stepY) * 3;
            int step = stepX * 3;
            for (int x = 0; x < w * 3; x += 3, at += step)
            {
                target[at] = row[x];
                target[at + 1] = row[x + 1];
                target[at + 2] = row[x + 2];
            }
        }
    }
}
