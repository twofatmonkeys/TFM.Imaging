using TFM.Imaging.Tiff;

namespace TFM.Imaging.Tests;

/// <summary>
/// The TIFF LZW decoder against an encoder written here from the TIFF 6.0 description, over data
/// that reaches every path of the decode loop: literals, short strings (copied as one word), long
/// strings, the code that is defined by its own use, a full table, and the last bytes of the
/// output, where a whole word no longer fits.
/// </summary>
public class TiffLzwTests
{
    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (string content in (string[])["noise", "photo", "few", "runs", "same", "pattern"])
        {
            data.Add(content, true);
            data.Add(content, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decode_ReturnsWhatWasEncoded(string content, bool clearWhenFull)
    {
        var random = new Random(content.Length + content[0]);
        using var decoder = new LzwDecoder();
        foreach (int length in (int[])[1, 2, 7, 8, 9, 15, 16, 17, 100, 257, 1000, 4097, 20000, 70001])
        {
            var original = Content(content, length, random);
            var encoded = Encode(original, clearWhenFull);

            // The buffer starts with other bytes in it, as a pooled buffer does.
            var decoded = new byte[length + 16];
            decoded.AsSpan().Fill(0xA5);
            decoder.Decode(encoded, decoded.AsSpan(0, length));

            Assert.True(original.AsSpan().SequenceEqual(decoded.AsSpan(0, length)), $"{content}, {length} bytes");
            Assert.All(decoded[length..], b => Assert.Equal(0xA5, b));
        }
    }

    [Theory]
    [InlineData("photo")]
    [InlineData("runs")]
    public void Decode_OfDataThatEndsEarly_IsCorrupt(string content)
    {
        var random = new Random(3);
        var original = Content(content, 5000, random);
        var encoded = Encode(original, clearWhenFull: true);
        using var decoder = new LzwDecoder();
        foreach (int keep in (int[])[0, 1, 2, 3, 5, encoded.Length / 2, encoded.Length - 3])
        {
            var error = Assert.Throws<ImagingException>(() => decoder.Decode(encoded.AsSpan(0, keep), new byte[original.Length]));
            Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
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

    /// <summary>
    /// TIFF 6.0 LZW: codes most significant bit first, 9 bits growing to 12, each width change one
    /// code early. With <paramref name="clearWhenFull"/> off the table is left full rather than
    /// cleared at 4094 entries, which TIFF writers do not do but the decoder allows for.
    /// </summary>
    private static byte[] Encode(byte[] data, bool clearWhenFull)
    {
        const int Clear = 256, End = 257;
        var output = new List<byte>();
        ulong bits = 0;
        int bitCount = 0;
        int width = 9;

        void Write(int code)
        {
            bits = (bits << width) | (uint)code;
            bitCount += width;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                output.Add((byte)(bits >> bitCount));
            }
        }

        var table = new Dictionary<(int Prefix, byte Next), int>();
        int next = 258;
        Write(Clear);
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
                table[(current, b)] = next++;
                if (next == 1 << width && width < 12)
                    width++;
            }

            if (clearWhenFull && next == 4094)
            {
                Write(Clear);
                table.Clear();
                next = 258;
                width = 9;
            }

            current = b;
        }

        if (current >= 0)
            Write(current);
        Write(End);
        if (bitCount > 0)
            output.Add((byte)(bits << (8 - bitCount)));
        return [.. output];
    }
}
