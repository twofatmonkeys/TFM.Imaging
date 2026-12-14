using System.Security.Cryptography;

namespace TFM.Imaging.Tests;

/// <summary>
/// Turns a decoded image into one canonical layout so it can be compared with the expected pixels
/// whatever form the decoder chose: RGBA, 8 bits per sample, with grey replicated, palettes looked
/// up, and alpha taken from the alpha plane, the colour key, or 255.
/// </summary>
internal static class Canonical
{
    public static byte[] ToRgba(DecodedImage image)
    {
        if (image.Encoded is not null)
            throw new InvalidOperationException("Encoded images have no samples to compare: " + image);
        if (image.Colour == ColourModel.Cmyk)
            throw new InvalidOperationException("CMYK has no canonical RGBA form; compare its samples directly.");

        int width = image.Width, height = image.Height, bpc = image.BitsPerComponent, components = image.ComponentCount;
        var pixels = image.Pixels.Span;
        var palette = image.Palette.Span;
        var alpha = image.Alpha.Span;
        var key = image.ColourKey?.Ranges;
        var output = new byte[width * height * 4];
        int max = (1 << bpc) - 1;
        Span<int> samples = stackalloc int[4];

        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * image.Stride, image.Stride);
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < components; c++)
                    samples[c] = Sample(row, x * components + c, bpc);

                int o = (y * width + x) * 4;
                switch (image.Colour)
                {
                    case ColourModel.Grey:
                        byte g = (byte)(samples[0] * 255 / max);
                        output[o] = output[o + 1] = output[o + 2] = g;
                        break;
                    case ColourModel.Rgb:
                        output[o] = (byte)samples[0];
                        output[o + 1] = (byte)samples[1];
                        output[o + 2] = (byte)samples[2];
                        break;
                    case ColourModel.Indexed:
                        int index = samples[0];
                        if (index * 3 + 2 < palette.Length)
                        {
                            output[o] = palette[index * 3];
                            output[o + 1] = palette[index * 3 + 1];
                            output[o + 2] = palette[index * 3 + 2];
                        }
                        break;
                }

                byte a = 255;
                if (!alpha.IsEmpty)
                {
                    a = alpha[y * width + x];
                }
                else if (key is not null)
                {
                    bool inside = true;
                    for (int c = 0; c < components; c++)
                        inside &= samples[c] >= key[2 * c] && samples[c] <= key[2 * c + 1];
                    if (inside)
                        a = 0;
                }

                output[o + 3] = a;
            }
        }

        return output;
    }

    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static int Sample(ReadOnlySpan<byte> row, int index, int bpc)
    {
        if (bpc == 8)
            return row[index];

        int bit = index * bpc;
        int shift = 8 - bpc - (bit & 7);
        return (row[bit >> 3] >> shift) & ((1 << bpc) - 1);
    }
}
