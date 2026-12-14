using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Tests;

public class PngTests
{
    private const string Folder = "png";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        string outcome = expect.GetProperty("outcome").GetString()!;
        var options = ImageDecodeOptions.Default;
        if (expect.TryGetProperty("options", out var optionValues) && optionValues.TryGetProperty("allowEncoded", out var allow))
            options = options with { AllowEncoded = allow.GetBoolean() };

        if (outcome != "decoded")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, options));
            var kind = outcome switch
            {
                "unsupported" => ImagingErrorKind.Unsupported,
                "limit" => ImagingErrorKind.LimitExceeded,
                _ => ImagingErrorKind.Corrupt
            };
            Assert.Equal(kind, error.Kind);
            var format = expect.TryGetProperty("errorFormat", out var f) ? Enum.Parse<ImageFormat>(f.GetString()!) : ImageFormat.Png;
            Assert.Equal(format, error.Format);
            return;
        }

        string expectedHash = expect.GetProperty("rgbaSha256").GetString()!;
        bool encoded = expect.GetProperty("encoded").GetBoolean();

        using (var image = ImageDecoder.Decode(data, options))
        {
            AssertProperties(expect, image);
            if (encoded)
            {
                Assert.NotNull(image.Encoded);
                Assert.Equal(EncodedImageKind.PngDeflate, image.Encoded.Kind);
                Assert.True(image.Pixels.IsEmpty);
                using var inflated = InflateEncoded(image);
                Assert.Equal(expectedHash, Canonical.Sha256(Canonical.ToRgba(inflated)));
            }
            else
            {
                Assert.Null(image.Encoded);
                Assert.Equal(expectedHash, Canonical.Sha256(Canonical.ToRgba(image)));
            }

            if (expect.TryGetProperty("resolution", out var resolution))
            {
                Assert.Equal(resolution[0].GetDouble(), image.Resolution.Horizontal, 6);
                Assert.Equal(resolution[1].GetDouble(), image.Resolution.Vertical, 6);
                Assert.Equal(Enum.Parse<ResolutionUnit>(resolution[2].GetString()!), image.Resolution.Unit);
            }

            if (expect.TryGetProperty("exif", out var exif))
            {
                Assert.NotNull(image.Exif);
                foreach (var property in exif.EnumerateObject())
                {
                    var entry = image.Exif.Find(property.Name);
                    Assert.True(entry is not null, $"EXIF {property.Name} is missing");
                    if (property.Value.ValueKind == JsonValueKind.String)
                        Assert.Equal(property.Value.GetString(), entry.Text);
                    else
                        Assert.Equal(property.Value.GetDouble(), entry.Numbers[0], 6);
                }
            }
        }

        // An image handed back encoded must decode to the same result when decoding is forced.
        if (encoded)
        {
            using var decoded = ImageDecoder.Decode(data, options with { AllowEncoded = false });
            Assert.Null(decoded.Encoded);
            AssertProperties(expect, decoded);
            Assert.Equal(expectedHash, Canonical.Sha256(Canonical.ToRgba(decoded)));
        }
    }

    [Fact]
    public void OneIdat_PassesThroughAsASliceOfTheCallersArray()
    {
        var data = Fixtures.Load(Folder, "rgb8_seq.png");
        using var image = ImageDecoder.Decode(data);

        Assert.True(MemoryMarshal.TryGetArray(image.Encoded!.Data, out var segment));
        Assert.Same(data, segment.Array);
        Assert.True(image.Encoded.Data.Span.SequenceEqual(IdatPayload(data)));
    }

    [Fact]
    public void EmptyIdatsBesideOneFullOne_StillPassThroughWithoutACopy()
    {
        var data = Fixtures.Load(Folder, "idat_with_empty.png");
        using var image = ImageDecoder.Decode(data);

        Assert.True(MemoryMarshal.TryGetArray(image.Encoded!.Data, out var segment));
        Assert.Same(data, segment.Array);
    }

    [Fact]
    public void SeveralIdats_PassThroughJoinedIntoOneStream()
    {
        var data = Fixtures.Load(Folder, "idat_many_rgb8.png");
        using var image = ImageDecoder.Decode(data);

        Assert.NotNull(image.Encoded);
        Assert.True(MemoryMarshal.TryGetArray(image.Encoded.Data, out var segment));
        Assert.NotSame(data, segment.Array);
        Assert.True(image.Encoded.Data.Span.SequenceEqual(IdatPayload(data)));
    }

    [Fact]
    public void AllowEncodedFalse_DecodesToSamples()
    {
        var data = Fixtures.Load(Folder, "pal8_seq.png");
        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { AllowEncoded = false });

        Assert.Null(image.Encoded);
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.Equal(image.Stride * image.Height, image.Pixels.Length);
        Assert.Equal(256 * 3, image.Palette.Length);
    }

    [Fact]
    public void InterlacedImages_AreNeverPassedThrough()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "rgb8_adam7.png"));
        Assert.Null(image.Encoded);
        Assert.False(image.Pixels.IsEmpty);
    }

    [Fact]
    public void ReadExif_ControlsWhetherTheExifChunkIsRead()
    {
        var data = Fixtures.Load(Folder, "exif.png");

        using (var image = ImageDecoder.Decode(data))
            Assert.Equal("Acme", image.Exif?.Find("Make")?.Text);

        using (var image = ImageDecoder.Decode(data, new ImageDecodeOptions { ReadExif = false }))
            Assert.Null(image.Exif);
    }

    [Theory]
    [InlineData("rgb8_seq.png")]
    [InlineData("rgba8_seq.png")]
    public void AnImageBeyondMaxPixels_IsLimitExceeded(string file)
    {
        var data = Fixtures.Load(Folder, file);
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 19 * 13 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
        Assert.Equal(ImageFormat.Png, error.Format);

        using var exact = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 19 * 13 });
        Assert.Equal(19, exact.Width);
    }

    [Theory]
    [InlineData("rgb8_seq.png", true)]
    [InlineData("rgba16_seq.png", false)]
    [InlineData("grey16_adam7.png", false)]
    public void AnImageBeyondMaxDecodedBytes_IsLimitExceeded(string file, bool allowEncoded)
    {
        var data = Fixtures.Load(Folder, file);
        var error = Assert.Throws<ImagingException>(() =>
            ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 64, AllowEncoded = allowEncoded }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void TheDecodingPath_CountsItsWorkingBuffersAgainstMaxDecodedBytes()
    {
        // RGBA 16 at 19 x 13: 741 bytes of samples and 247 of alpha pass the header check, but
        // the inflate buffer and the two rows at 16 bits do not fit as well.
        var data = Fixtures.Load(Folder, "rgba16_seq.png");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 1000 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void Dispose_ReturnsThePixelBufferToThePool()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "grey16_seq.png"));
        Assert.True(MemoryMarshal.TryGetArray(image.Pixels, out var segment));
        var array = segment.Array!;

        image.Dispose();

        Assert.True(image.Pixels.IsEmpty);
        var rented = ArrayPool<byte>.Shared.Rent(array.Length);
        Assert.Same(array, rented);
        ArrayPool<byte>.Shared.Return(rented);
    }

    [Fact]
    public void Dispose_ReturnsTheJoinedIdatBufferToThePool()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "idat_many_rgb8.png"));
        Assert.True(MemoryMarshal.TryGetArray(image.Encoded!.Data, out var segment));
        var array = segment.Array!;

        image.Dispose();

        var rented = ArrayPool<byte>.Shared.Rent(array.Length);
        Assert.Same(array, rented);
        ArrayPool<byte>.Shared.Return(rented);
    }

    [Fact]
    public void Dispose_EmptiesTheAlphaPlane()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "rgba8_seq.png"));
        Assert.True(image.HasAlpha);
        image.Dispose();
        Assert.True(image.Alpha.IsEmpty);
        Assert.True(image.Pixels.IsEmpty);
        image.Dispose();
    }

    private static void AssertProperties(JsonElement expect, DecodedImage image)
    {
        Assert.Equal(ImageFormat.Png, image.Source);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(Enum.Parse<ColourModel>(expect.GetProperty("colour").GetString()!), image.Colour);
        Assert.Equal(expect.GetProperty("bitsPerComponent").GetInt32(), image.BitsPerComponent);
        Assert.Equal(expect.GetProperty("hasAlpha").GetBoolean(), image.HasAlpha);

        var key = expect.GetProperty("colourKey");
        if (key.ValueKind == JsonValueKind.Null)
            Assert.Null(image.ColourKey);
        else
            Assert.Equal(key.EnumerateArray().Select(e => e.GetInt32()).ToArray(), image.ColourKey?.Ranges.ToArray());
    }

    /// <summary>
    /// Decodes a pass-through image the way its consumer would: inflate, then undo the PNG
    /// predictors row by row. Written independently of the decoder so it checks the bytes handed
    /// back rather than agreeing with the decoder's own unfiltering.
    /// </summary>
    private static DecodedImage InflateEncoded(DecodedImage image)
    {
        using var input = new ZLibStream(new MemoryStream(image.Encoded!.Data.ToArray()), CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        input.CopyTo(inflated);
        var raw = inflated.ToArray();

        int stride = image.Stride;
        int bpp = Math.Max(1, image.ComponentCount * image.BitsPerComponent / 8);
        var pixels = PooledBuffer.Rent(stride * image.Height);
        var output = pixels.Span;
        for (int y = 0; y < image.Height; y++)
        {
            int filter = raw[y * (stride + 1)];
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? output[y * stride + i - bpp] : 0;
                int b = y > 0 ? output[(y - 1) * stride + i] : 0;
                int c = y > 0 && i >= bpp ? output[(y - 1) * stride + i - bpp] : 0;
                int predicted = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"Filter type {filter}")
                };
                output[y * stride + i] = (byte)(raw[y * (stride + 1) + 1 + i] + predicted);
            }
        }

        return new DecodedImage(ImageFormat.Png, image.Width, image.Height, image.Colour, image.BitsPerComponent, pixels,
            palette: image.Palette.ToArray(), colourKey: image.ColourKey);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>The IDAT payloads of a PNG file, joined.</summary>
    private static byte[] IdatPayload(byte[] png)
    {
        var joined = new List<byte>();
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            if (png.AsSpan(pos + 4, 4).SequenceEqual("IDAT"u8))
                joined.AddRange(png.AsSpan(pos + 8, length).ToArray());
            pos += 12 + length;
        }
        return [.. joined];
    }
}
