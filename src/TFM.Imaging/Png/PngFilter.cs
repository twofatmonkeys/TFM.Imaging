namespace TFM.Imaging.Png;

/// <summary>
/// Reverses PNG filtering (filter method 0) for one row. Filtering works on bytes, with "the
/// pixel to the left" meaning <c>bpp</c> bytes back, where bpp is the bytes per complete pixel
/// rounded up to 1, so sub-byte depths filter byte by byte.
/// </summary>
internal static class PngFilter
{
    public const byte None = 0;
    public const byte Sub = 1;
    public const byte Up = 2;
    public const byte Average = 3;
    public const byte Paeth = 4;

    /// <summary>
    /// Writes the unfiltered row to <paramref name="current"/>. <paramref name="previous"/> is the
    /// unfiltered row above, or empty for the first row of an image or of an Adam7 pass, where the
    /// row above counts as all zero.
    /// </summary>
    public static void Unfilter(byte filter, ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp)
    {
        // Slicing everything to one length up front lets the JIT drop most bounds checks below.
        int length = filtered.Length;
        current = current[..length];
        bool first = previous.IsEmpty;
        if (!first)
            previous = previous[..length];

        switch (filter)
        {
            case None:
                filtered.CopyTo(current);
                break;
            case Sub:
                UnfilterSub(filtered, current, bpp);
                break;
            case Up:
                if (first)
                    filtered.CopyTo(current);
                else
                    UnfilterUp(filtered, previous, current);
                break;
            case Average:
                if (first)
                    UnfilterAverageFirst(filtered, current, bpp);
                else
                    UnfilterAverage(filtered, previous, current, bpp);
                break;
            case Paeth:
                // With a zero row above, the Paeth predictor always picks the left byte: Sub.
                if (first)
                    UnfilterSub(filtered, current, bpp);
                else
                    UnfilterPaeth(filtered, previous, current, bpp);
                break;
            default:
                throw ImagingException.Corrupt(ImageFormat.Png, $"A PNG row uses filter type {filter}; only 0 to 4 exist.");
        }
    }

    private static void UnfilterSub(ReadOnlySpan<byte> filtered, Span<byte> current, int bpp)
    {
        int head = Math.Min(bpp, filtered.Length);
        filtered[..head].CopyTo(current);
        for (int i = head; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + current[i - bpp]);
    }

    private static void UnfilterUp(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current)
    {
        for (int i = 0; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + previous[i]);
    }

    private static void UnfilterAverageFirst(ReadOnlySpan<byte> filtered, Span<byte> current, int bpp)
    {
        int head = Math.Min(bpp, filtered.Length);
        filtered[..head].CopyTo(current);
        for (int i = head; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + (current[i - bpp] >> 1));
    }

    private static void UnfilterAverage(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp)
    {
        int head = Math.Min(bpp, filtered.Length);
        for (int i = 0; i < head; i++)
            current[i] = (byte)(filtered[i] + (previous[i] >> 1));
        for (int i = head; i < filtered.Length; i++)
            current[i] = (byte)(filtered[i] + ((current[i - bpp] + previous[i]) >> 1));
    }

    private static void UnfilterPaeth(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> previous, Span<byte> current, int bpp)
    {
        int head = Math.Min(bpp, filtered.Length);

        // For the first pixel the left and upper left bytes are zero, so the predictor is the byte above.
        for (int i = 0; i < head; i++)
            current[i] = (byte)(filtered[i] + previous[i]);

        for (int i = head; i < filtered.Length; i++)
        {
            int a = current[i - bpp];
            int b = previous[i];
            int c = previous[i - bpp];
            int pa = Math.Abs(b - c);
            int pb = Math.Abs(a - c);
            int pc = Math.Abs(a + b - c - c);
            int predicted = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
            current[i] = (byte)(filtered[i] + predicted);
        }
    }
}
