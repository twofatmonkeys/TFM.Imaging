namespace TFM.Imaging.Tiff;

/// <summary>Decodes PackBits (Apple Macintosh run length) data, TIFF compression 32773.</summary>
internal static class PackBits
{
    /// <summary>
    /// Fills <paramref name="output"/>. A run reaching past the output is cut short, as libtiff
    /// does; data that ends before the output is full is <see cref="ImagingErrorKind.Corrupt"/>.
    /// </summary>
    public static void Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int i = 0;
        int o = 0;
        while (o < output.Length)
        {
            if (i >= input.Length)
                throw ImagingException.Corrupt(ImageFormat.Tiff, $"The PackBits data ends after {o:N0} of the {output.Length:N0} bytes expected.");

            int header = (sbyte)input[i++];
            if (header >= 0)
            {
                int count = Math.Min(Math.Min(header + 1, input.Length - i), output.Length - o);
                input.Slice(i, count).CopyTo(output[o..]);
                i += header + 1;
                o += count;
            }
            else if (header != -128)
            {
                if (i >= input.Length)
                    continue;
                int count = Math.Min(1 - header, output.Length - o);
                output.Slice(o, count).Fill(input[i++]);
                o += count;
            }
        }
    }
}
