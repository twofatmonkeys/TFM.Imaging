namespace TFM.Imaging.Tests;

/// <summary>
/// Encoding: JPEG byte for byte against libjpeg-turbo (Pillow) from generate_encode_refs.py; PNG
/// by lossless round trip; metadata never written; flattening; option checks.
/// </summary>
public class EncodeTests
{
    private const string Folder = "jpeg-encode";

    public static TheoryData<string> JpegReferences()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder))
        {
            if (entry.TryGetProperty("quality", out _))
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(JpegReferences))]
    public void Jpeg_IsByteForByteWhatLibjpegTurboWrites(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, expect.GetProperty("source").GetString()!));
        var options = new JpegEncodeOptions
        {
            Quality = expect.GetProperty("quality").GetInt32(),
            Subsampling = expect.GetProperty("subsampling").GetString() == "444" ? JpegSubsampling.Chroma444 : JpegSubsampling.Chroma420
        };

        var encoded = ImageEncoder.EncodeJpeg(source, options);

        var reference = Fixtures.Load(Folder, file);
        if (encoded.AsSpan().SequenceEqual(reference))
            return;

        int at = encoded.AsSpan().CommonPrefixLength(reference);
        int scanStart = reference.AsSpan().IndexOf([(byte)0xFF, (byte)0xDA]);
        Assert.Fail($"{encoded.Length:N0} bytes against {reference.Length:N0}; first difference at byte {at} " +
            $"({(at < scanStart ? "in the headers" : $"{at - scanStart} bytes into the scan")}): " +
            $"expected 0x{(at < reference.Length ? reference[at] : 0):X2}, got 0x{(at < encoded.Length ? encoded[at] : 0):X2}.");
    }

    [Fact]
    public void Jpeg_DecodesBackCloseToTheSource()
    {
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, "source_rgb_64x48.png"));

        var encoded = ImageEncoder.EncodeJpeg(source, new JpegEncodeOptions { Quality = 95, Subsampling = JpegSubsampling.Chroma444 });
        using var decoded = ImageDecoder.DecodePixels(encoded);

        Assert.Equal(PixelLayout.Rgb8, decoded.Layout);
        Assert.True(Psnr(source.Pixels.Span, decoded.Pixels.Span) > 35);
    }

    [Fact]
    public void Jpeg_FlattensAlphaOntoTheBackground()
    {
        // Left half opaque red, right half fully transparent.
        using var image = new PixelImage(16, 16, PixelLayout.Rgba8);
        var p = image.Pixels.Span;
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                p[(y * 16 + x) * 4] = 255;
                p[(y * 16 + x) * 4 + 3] = 255;
            }
        }

        using var onBlue = ImageDecoder.DecodePixels(ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Quality = 95, Subsampling = JpegSubsampling.Chroma444, Background = new RgbColour(0, 0, 255) }));
        using var onWhite = ImageDecoder.DecodePixels(ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Quality = 95, Subsampling = JpegSubsampling.Chroma444 }));

        AssertNear(onBlue.Pixels.Span.Slice((4 * 16 + 2) * 3, 3), [255, 0, 0]);
        AssertNear(onBlue.Pixels.Span.Slice((4 * 16 + 13) * 3, 3), [0, 0, 255]);
        AssertNear(onWhite.Pixels.Span.Slice((4 * 16 + 13) * 3, 3), [255, 255, 255]);
    }

    [Fact]
    public void Jpeg_Grey_HasOneComponent()
    {
        using var image = new PixelImage(9, 9, PixelLayout.Grey8);
        image.Pixels.Span.Fill(90);

        var encoded = ImageEncoder.EncodeJpeg(image);
        using var decoded = ImageDecoder.Decode(encoded, new ImageDecodeOptions { AllowEncoded = false });

        Assert.Equal(ColourModel.Grey, decoded.Colour);
        Assert.All(decoded.Pixels.ToArray(), b => Assert.InRange(b, 88, 92));
    }

    [Fact]
    public void Jpeg_SideOver65535_IsLimitExceeded()
    {
        using var image = new PixelImage(65536, 1, PixelLayout.Grey8);

        var error = Assert.Throws<ImagingException>(() => ImageEncoder.EncodeJpeg(image));

        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    public static TheoryData<string, string> LosslessFixtures()
    {
        var data = new TheoryData<string, string>();
        foreach (var folder in new[] { "png", "gif", "bmp", "tiff", "ico", "resize" })
        {
            foreach (var (file, entry) in Fixtures.Manifest(folder))
            {
                if (entry.GetProperty("outcome").GetString() == "decoded")
                    data.Add(folder, file);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LosslessFixtures))]
    public void Png_RoundTripsEveryLosslessFixture(string folder, string file)
    {
        PixelImage source;
        try
        {
            source = ImageDecoder.DecodePixels(Fixtures.Load(folder, file));
        }
        catch (ImagingException)
        {
            // Decoded only with options the manifest gives; not this test's concern.
            return;
        }

        using (source)
        {
            foreach (var compression in Enum.GetValues<PngCompression>())
            {
                var encoded = ImageEncoder.EncodePng(source, new PngEncodeOptions { Compression = compression });
                using var decoded = ImageDecoder.DecodePixels(encoded);

                Assert.Equal(source.Layout, decoded.Layout);
                Assert.Equal((source.Width, source.Height), (decoded.Width, decoded.Height));
                Assert.True(source.Pixels.Span.SequenceEqual(decoded.Pixels.Span), $"{compression} round trip differs.");
                Dump($"{folder}_{file}_{compression}.png", encoded, source);
            }
        }
    }

    /// <summary>
    /// With TFM_IMAGING_ENCODE_DUMP set to a folder, writes an encoded file and the pixels it must
    /// decode to, for tests/fixtures/verify_encoded.py to check with an independent decoder.
    /// </summary>
    internal static void Dump(string name, byte[] encoded, PixelImage expected)
    {
        string? folder = Environment.GetEnvironmentVariable("TFM_IMAGING_ENCODE_DUMP");
        if (string.IsNullOrEmpty(folder))
            return;

        Directory.CreateDirectory(folder);
        name = name.Replace('/', '_').Replace('\\', '_');
        File.WriteAllBytes(Path.Combine(folder, name), encoded);
        File.WriteAllBytes(Path.Combine(folder, $"{name}.{expected.Layout}.{expected.Width}x{expected.Height}.raw"), expected.Pixels.ToArray());
    }

    [Fact]
    public void Png_ChunksAreWellFormed()
    {
        using var image = new PixelImage(300, 300, PixelLayout.Rgba8);
        new Random(5).NextBytes(image.Pixels.Span);

        var encoded = ImageEncoder.EncodePng(image);

        var chunks = Chunks(encoded);
        Assert.Equal("IHDR", chunks[0].Type);
        Assert.Equal("IEND", chunks[^1].Type);
        Assert.True(chunks.Count(c => c.Type == "IDAT") > 1, "Random data over 64 KiB should span several IDAT chunks.");
        Assert.All(chunks, c => Assert.True(c.CrcValid, $"{c.Type} CRC"));
        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks.Select(c => c.Type).Distinct());
    }

    [Fact]
    public void NoEncoder_WritesMetadata()
    {
        // A source with EXIF (orientation, camera) must not carry it into the output.
        using var source = ImageDecoder.DecodePixels(Fixtures.Load("orientation", "orientation6.png"));

        var jpeg = ImageEncoder.EncodeJpeg(source);
        var png = ImageEncoder.EncodePng(source);

        Assert.Equal(-1, jpeg.AsSpan().IndexOf([(byte)0xFF, (byte)0xE1]));
        Assert.Equal(-1, jpeg.AsSpan().IndexOf("Exif"u8));
        Assert.Equal(-1, png.AsSpan().IndexOf("eXIf"u8));
        Assert.Equal(-1, png.AsSpan().IndexOf("iTXt"u8));
        Assert.Equal(-1, png.AsSpan().IndexOf("XML:"u8));
    }

    [Fact]
    public void Encode_ByFormat()
    {
        using var image = new PixelImage(4, 4, PixelLayout.Rgb8);

        Assert.Equal(ImageFormat.Jpeg, ImageDecoder.DetectFormat(ImageEncoder.Encode(image, ImageFormat.Jpeg, 80)));
        Assert.Equal(ImageFormat.Png, ImageDecoder.DetectFormat(ImageEncoder.Encode(image, ImageFormat.Png, 80)));
        var error = Assert.Throws<ImagingException>(() => ImageEncoder.Encode(image, ImageFormat.Gif, 80));
        Assert.Equal(ImagingErrorKind.Unsupported, error.Kind);
    }

    [Fact]
    public void Options_AreValidated()
    {
        using var image = new PixelImage(4, 4, PixelLayout.Rgb8);

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Quality = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Quality = 101 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageEncoder.EncodePng(image, new PngEncodeOptions { Compression = (PngCompression)9 }));
        Assert.Throws<ArgumentNullException>(() => ImageEncoder.EncodePng(image, (Stream)null!));
        image.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ImageEncoder.EncodeJpeg(image));
    }

    private static List<(string Type, bool CrcValid)> Chunks(byte[] png)
    {
        var list = new List<(string, bool)>();
        int pos = 8;
        while (pos < png.Length)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var typeAndData = png.AsSpan(pos + 4, 4 + length);
            uint stored = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length));
            list.Add((System.Text.Encoding.ASCII.GetString(typeAndData[..4]), Crc(typeAndData) == stored));
            pos += 12 + length;
        }

        return list;
    }

    /// <summary>An independent bitwise CRC-32, to check the encoder's table-driven one.</summary>
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        return ~crc;
    }

    private static double Psnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++)
            sum += (a[i] - b[i]) * (a[i] - b[i]);
        double mse = sum / a.Length;
        return mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static void AssertNear(ReadOnlySpan<byte> actual, byte[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(actual[i], Math.Max(0, expected[i] - 6), Math.Min(255, expected[i] + 6));
    }
}
