namespace TFM.Imaging.Bmp;

/// <summary>
/// BMP run-length decoding: RLE8 and RLE4 into indexed rows at 8 and 4 bits, and OS/2 RLE24 into
/// RGB rows. The output must arrive zeroed; pixels the data skips are left so and reported to the
/// coverage.
/// </summary>
/// <remarks>
/// Each step reads a count byte and a second byte. A non-zero count is a run of one value (RLE4
/// alternates the two nibbles). A zero count is an escape: 0 ends the row, 1 ends the image, 2 is
/// a delta (move right and down), and 3 or more is that many literal pixels, padded to an even
/// number of bytes. A run past the end of its row is cut there, as no row wraps into the next.
/// Data that stops early, or ends without an end of image, leaves the rest skipped.
/// </remarks>
internal static class BmpRle
{
    private const int EndOfLine = 0;
    private const int EndOfBitmap = 1;
    private const int Delta = 2;

    public static void Decode(ReadOnlySpan<byte> source, in BmpHeader header, Span<byte> pixels, int stride, BmpCoverage coverage)
    {
        int width = header.Width, height = header.Height, bits = header.BitsPerPixel;
        long total = (long)width * height;
        int x = 0, y = 0, pos = 0;

        // Every pass consumes at least two bytes, so this ends on any input.
        while (y < height)
        {
            if (pos + 2 > source.Length)
            {
                coverage.Skip(At(x, y, width), total);
                return;
            }

            int count = source[pos], second = source[pos + 1];
            pos += 2;
            var row = pixels.Slice(OutputRow(header, y) * stride, stride);

            if (count > 0)
            {
                int n = Math.Min(count, width - x);
                switch (bits)
                {
                    case 8:
                        row.Slice(x, n).Fill((byte)second);
                        break;
                    case 4:
                        for (int i = 0; i < n; i++)
                            SetNibble(row, x + i, (i & 1) == 0 ? second >> 4 : second & 0x0F);
                        break;
                    default:
                        if (pos + 2 > source.Length)
                        {
                            coverage.Skip(At(x, y, width), total);
                            return;
                        }

                        // Blue is the byte already read; green and red follow.
                        byte blue = (byte)second, green = source[pos], red = source[pos + 1];
                        pos += 2;
                        for (int i = 0, o = 3 * x; i < n; i++, o += 3)
                        {
                            row[o] = red;
                            row[o + 1] = green;
                            row[o + 2] = blue;
                        }
                        break;
                }

                x += n;
                continue;
            }

            switch (second)
            {
                case EndOfLine:
                    coverage.Skip(At(x, y, width), At(0, y + 1, width));
                    x = 0;
                    y++;
                    break;

                case EndOfBitmap:
                    coverage.Skip(At(x, y, width), total);
                    return;

                case Delta:
                {
                    if (pos + 2 > source.Length)
                    {
                        coverage.Skip(At(x, y, width), total);
                        return;
                    }

                    int toX = Math.Min(x + source[pos], width), toY = y + source[pos + 1];
                    pos += 2;
                    if (toY >= height)
                    {
                        coverage.Skip(At(x, y, width), total);
                        return;
                    }

                    coverage.Skip(At(x, y, width), At(toX, toY, width));
                    x = toX;
                    y = toY;
                    break;
                }

                default:
                {
                    // Literal pixels: the bytes they take, padded to an even count.
                    int literal = second;
                    int bytes = bits switch { 8 => literal, 4 => (literal + 1) / 2, _ => 3 * literal };
                    int available = Math.Min(bytes, source.Length - pos);
                    int whole = bits switch { 8 => available, 4 => Math.Min(literal, 2 * available), _ => available / 3 };
                    int n = Math.Min(whole, width - x);
                    var data = source.Slice(pos, available);

                    switch (bits)
                    {
                        case 8:
                            data[..n].CopyTo(row[x..]);
                            break;
                        case 4:
                            for (int i = 0; i < n; i++)
                                SetNibble(row, x + i, (i & 1) == 0 ? data[i >> 1] >> 4 : data[i >> 1] & 0x0F);
                            break;
                        default:
                            for (int i = 0, s = 0, o = 3 * x; i < n; i++, s += 3, o += 3)
                            {
                                row[o] = data[s + 2];
                                row[o + 1] = data[s + 1];
                                row[o + 2] = data[s];
                            }
                            break;
                    }

                    if (available < bytes)
                    {
                        coverage.Skip(At(x + n, y, width), total);
                        return;
                    }

                    x += n;
                    pos += (bytes + 1) & ~1;
                    break;
                }
            }
        }
    }

    /// <summary>A pixel's number in file order. <paramref name="x"/> may equal the width: the start of the next row.</summary>
    private static long At(int x, int y, int width) => (long)y * width + x;

    private static int OutputRow(in BmpHeader header, int fileRow) => header.TopDown ? fileRow : header.Height - 1 - fileRow;

    private static void SetNibble(Span<byte> row, int x, int value)
    {
        ref byte b = ref row[x >> 1];
        b = (x & 1) == 0 ? (byte)((b & 0x0F) | (value << 4)) : (byte)((b & 0xF0) | value);
    }
}
