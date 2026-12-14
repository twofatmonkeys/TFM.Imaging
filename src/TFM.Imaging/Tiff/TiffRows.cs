using System.Buffers.Binary;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Row level sample work for the TIFF decoder: each call handles a whole row or a whole run of
/// bytes, so the format and depth decisions are made once per row, never per pixel.
/// </summary>
internal static class TiffRows
{
    private static readonly byte[] Reversed = BuildReversed();

    /// <summary>Reverses the bit order of every byte (FillOrder 2 to FillOrder 1).</summary>
    public static void ReverseBits(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var table = Reversed;
        for (int i = 0; i < source.Length; i++)
            destination[i] = table[source[i]];
    }

    /// <summary>
    /// Undoes TIFF predictor 2: each sample was stored as the difference from the same sample of
    /// the pixel to its left, so a running sum per sample restores it. Sixteen bit samples are
    /// summed modulo 65536 in the file's byte order.
    /// </summary>
    public static void UndoHorizontalPredictor(Span<byte> chunk, int rowBytes, int rows, int pixelsPerRow, int samplesPerPixel, int bytesPerSample, bool bigEndian)
    {
        int samples = pixelsPerRow * samplesPerPixel;
        for (int r = 0; r < rows; r++)
        {
            var row = chunk.Slice(r * rowBytes, rowBytes);
            if (bytesPerSample == 1)
            {
                for (int i = samplesPerPixel; i < samples; i++)
                    row[i] += row[i - samplesPerPixel];
                continue;
            }

            int back = samplesPerPixel * 2;
            for (int i = back; i < samples * 2; i += 2)
            {
                var here = row.Slice(i, 2);
                var left = row.Slice(i - back, 2);
                if (bigEndian)
                    BinaryPrimitives.WriteUInt16BigEndian(here, (ushort)(BinaryPrimitives.ReadUInt16BigEndian(here) + BinaryPrimitives.ReadUInt16BigEndian(left)));
                else
                    BinaryPrimitives.WriteUInt16LittleEndian(here, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(here) + BinaryPrimitives.ReadUInt16LittleEndian(left)));
            }
        }
    }

    /// <summary>
    /// Copies <paramref name="bitCount"/> bits from the start of <paramref name="source"/> to bit
    /// <paramref name="destinationBit"/> of <paramref name="destination"/>, leaving the bits
    /// around them as they were, since they belong to a neighbouring tile or the row padding.
    /// </summary>
    public static void CopyBits(ReadOnlySpan<byte> source, Span<byte> destination, int destinationBit, int bitCount)
    {
        if ((destinationBit & 7) == 0)
        {
            int start = destinationBit >> 3;
            int whole = bitCount >> 3;
            source[..whole].CopyTo(destination[start..]);
            int rest = bitCount & 7;
            if (rest != 0)
            {
                byte mask = (byte)(0xFF << (8 - rest));
                destination[start + whole] = (byte)((destination[start + whole] & ~mask) | (source[whole] & mask));
            }

            return;
        }

        // Only reached for tiles whose width is not a whole number of bytes, which the TIFF rule
        // that tile sizes are multiples of 16 forbids; correct, but not fast.
        for (int i = 0; i < bitCount; i++)
        {
            int bit = (source[i >> 3] >> (7 - (i & 7))) & 1;
            int at = destinationBit + i;
            int shift = 7 - (at & 7);
            destination[at >> 3] = (byte)((destination[at >> 3] & ~(1 << shift)) | (bit << shift));
        }
    }

    /// <summary>Copies one byte per pixel from a strided source to a strided destination.</summary>
    public static void CopyChannel(ReadOnlySpan<byte> source, int sourceStart, int sourceStep,
        Span<byte> destination, int destinationStart, int destinationStep, int count)
    {
        int s = sourceStart;
        int d = destinationStart;
        for (int x = 0; x < count; x++)
        {
            destination[d] = source[s];
            s += sourceStep;
            d += destinationStep;
        }
    }

    /// <summary>
    /// Converts a row of YCbCr pixels to RGB in place with the ITU-R BT.601 coefficients TIFF
    /// defaults to, in 16.16 fixed point as libjpeg does.
    /// </summary>
    public static void YCbCrToRgb(Span<byte> row)
    {
        for (int i = 0; i + 2 < row.Length; i += 3)
        {
            int y = row[i];
            int cb = row[i + 1] - 128;
            int cr = row[i + 2] - 128;
            row[i] = Clamp(y + ((91881 * cr + 32768) >> 16));
            row[i + 1] = Clamp(y + ((-22554 * cb - 46802 * cr + 32768) >> 16));
            row[i + 2] = Clamp(y + ((116130 * cb + 32768) >> 16));
        }
    }

    /// <summary>
    /// Divides premultiplied colour samples by their alpha. A fully transparent pixel keeps its
    /// stored samples, since it has no colour to recover.
    /// </summary>
    public static void Unpremultiply(Span<byte> row, ReadOnlySpan<byte> alpha, int colours)
    {
        for (int x = 0; x < alpha.Length; x++)
        {
            int a = alpha[x];
            if (a is 0 or 255)
                continue;

            int half = a >> 1;
            for (int c = x * colours, end = c + colours; c < end; c++)
                row[c] = (byte)Math.Min(255, (row[c] * 255 + half) / a);
        }
    }

    /// <summary>Inverts every bit: WhiteIsZero to the output's black is zero.</summary>
    public static void Invert(Span<byte> row)
    {
        for (int i = 0; i < row.Length; i++)
            row[i] = (byte)~row[i];
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    private static byte[] BuildReversed()
    {
        var table = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int reversed = 0;
            for (int bit = 0; bit < 8; bit++)
                reversed |= ((i >> bit) & 1) << (7 - bit);
            table[i] = (byte)reversed;
        }

        return table;
    }
}
