namespace TFM.Imaging.Tests;

/// <summary>
/// The GIF LZW decoder against an encoder written here from the GIF89a description, inside
/// minimal GIF files built around its output. The contents reach every path of the decode loop:
/// literals, strings within one 8-byte word, strings of many words, the code defined by its own
/// use, a full table left uncleared, and strings that run across the end of a row.
/// </summary>
public class GifLzwTests
{
    public static TheoryData<string, int, bool> Cases()
    {
        var data = new TheoryData<string, int, bool>();
        foreach (string content in (string[])["noise", "photo", "few", "runs", "same", "pattern"])
        {
            foreach (int width in (int[])[1, 7, 8, 9, 64, 301])
            {
                data.Add(content, width, true);
                data.Add(content, width, false);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decode_ReturnsTheIndicesThatWereEncoded(string content, int width, bool clearWhenFull)
    {
        var random = new Random(content.Length * 31 + width);
        foreach (int height in (int[])[1, 3, 40, 170])
        {
            var indices = Content(content, width * height, random);
            var gif = BuildGif(indices, width, height, clearWhenFull);

            using var image = ImageDecoder.Decode(gif);

            Assert.Equal(ColourModel.Indexed, image.Colour);
            Assert.Equal(8, image.BitsPerComponent);
            Assert.True(indices.AsSpan().SequenceEqual(image.Pixels.Span), $"{content}, {width}x{height}");
        }
    }

    private static byte[] Content(string kind, int length, Random random)
    {
        var bytes = new byte[length];
        switch (kind)
        {
            case "noise":
                random.NextBytes(bytes);
                break;
            case "photo":
                // A slow drift with a little noise: mostly literals and strings of two or three.
                for (int i = 0, level = 128; i < length; i++)
                {
                    level = Math.Clamp(level + random.Next(-3, 4), 0, 255);
                    bytes[i] = (byte)level;
                }
                break;
            case "few":
                for (int i = 0; i < length; i++)
                    bytes[i] = (byte)random.Next(3);
                break;
            case "runs":
                for (int i = 0; i < length;)
                {
                    byte value = (byte)random.Next(256);
                    for (int run = 1 + random.Next(60); run > 0 && i < length; run--)
                        bytes[i++] = value;
                }
                break;
            case "same":
                bytes.AsSpan().Fill(0x5A);
                break;
            default:
                for (int i = 0; i < length; i++)
                    bytes[i] = (byte)("abcabcabd"[i % 9] + i / 4000);
                break;
        }

        return bytes;
    }

    /// <summary>A GIF89a file with one frame the size of its canvas and a 256 entry grey global colour table.</summary>
    private static byte[] BuildGif(byte[] indices, int width, int height, bool clearWhenFull)
    {
        var gif = new List<byte>();
        gif.AddRange("GIF89a"u8.ToArray());
        gif.AddRange([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0xF7, 0, 0]);
        for (int i = 0; i < 256; i++)
            gif.AddRange([(byte)i, (byte)i, (byte)i]);
        gif.AddRange([0x2C, 0, 0, 0, 0, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0]);

        const int MinCodeSize = 8;
        gif.Add(MinCodeSize);
        var lzw = Encode(indices, MinCodeSize, clearWhenFull);
        for (int at = 0; at < lzw.Length; at += 255)
        {
            int size = Math.Min(255, lzw.Length - at);
            gif.Add((byte)size);
            gif.AddRange(lzw.AsSpan(at, size).ToArray());
        }

        gif.Add(0);
        gif.Add(0x3B);
        return [.. gif];
    }

    /// <summary>
    /// GIF LZW: codes least significant bit first, starting one bit wider than the indices and
    /// growing to 12 bits. With <paramref name="clearWhenFull"/> off the table is left full, a
    /// "deferred clear", which some encoders do.
    /// </summary>
    private static byte[] Encode(byte[] data, int minCodeSize, bool clearWhenFull)
    {
        int clear = 1 << minCodeSize, end = clear + 1;
        var output = new List<byte>();
        ulong bits = 0;
        int bitCount = 0;
        int width = minCodeSize + 1;

        void Write(int code)
        {
            bits |= (ulong)(uint)code << bitCount;
            bitCount += width;
            while (bitCount >= 8)
            {
                output.Add((byte)bits);
                bits >>= 8;
                bitCount -= 8;
            }
        }

        var table = new Dictionary<(int Prefix, byte Next), int>();
        int next = clear + 2;
        Write(clear);
        int current = -1;
        foreach (byte b in data)
        {
            if (current < 0)
            {
                current = b;
                continue;
            }

            if (table.TryGetValue((current, b), out int longer))
            {
                current = longer;
                continue;
            }

            Write(current);
            if (next < 4096)
            {
                // The decoder defines this code one step later, so the width grows once the
                // code just added no longer fits.
                table[(current, b)] = next++;
                if (next > 1 << width && width < 12)
                    width++;
            }
            else if (clearWhenFull)
            {
                Write(clear);
                table.Clear();
                next = clear + 2;
                width = minCodeSize + 1;
            }

            current = b;
        }

        if (current >= 0)
            Write(current);
        Write(end);
        if (bitCount > 0)
            output.Add((byte)bits);
        return [.. output];
    }
}
