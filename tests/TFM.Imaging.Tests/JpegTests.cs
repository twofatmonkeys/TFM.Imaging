namespace TFM.Imaging.Tests;

public class JpegTests
{
    private const string Folder = "jpeg";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        string outcome = expect.GetProperty("outcome").GetString()!;

        if (outcome != "encoded")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
            Assert.Equal(outcome == "unsupported" ? ImagingErrorKind.Unsupported : ImagingErrorKind.Corrupt, error.Kind);
            Assert.Equal(ImageFormat.Jpeg, error.Format);
            return;
        }

        using var image = ImageDecoder.Decode(data);

        Assert.Equal(ImageFormat.Jpeg, image.Source);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(Enum.Parse<ColourModel>(expect.GetProperty("colour").GetString()!), image.Colour);
        Assert.Equal(8, image.BitsPerComponent);
        Assert.True(image.Pixels.IsEmpty, "A JPEG is never decoded to samples");

        Assert.NotNull(image.Encoded);
        Assert.Equal(EncodedImageKind.Jpeg, image.Encoded.Kind);
        Assert.Equal(expect.GetProperty("invertedCmyk").GetBoolean(), image.Encoded.InvertedCmyk);
        Assert.True(image.Encoded.Data.Span.SequenceEqual(data), "The whole file is passed on unchanged");

        if (expect.TryGetProperty("resolution", out var resolution))
        {
            Assert.Equal(resolution[0].GetDouble(), image.Resolution.Horizontal);
            Assert.Equal(resolution[1].GetDouble(), image.Resolution.Vertical);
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

        if (expect.TryGetProperty("gps", out var gps))
        {
            Assert.True(image.Exif!.TryGetGpsPosition(out double latitude, out double longitude));
            Assert.Equal(gps[0].GetDouble(), latitude, 4);
            Assert.Equal(gps[1].GetDouble(), longitude, 4);
        }
    }

    [Fact]
    public void EncodedData_IsASliceOfTheCallersMemory_NotACopy()
    {
        var data = Fixtures.Load(Folder, "baseline_300dpi.jpg");
        using var image = ImageDecoder.Decode(data);

        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(image.Encoded!.Data, out var segment));
        Assert.Same(data, segment.Array);
    }

    [Fact]
    public void AllowEncodedFalse_DecodesTheSamples_KeepingTheHeaderFacts()
    {
        var data = Fixtures.Load(Folder, "baseline_300dpi.jpg");
        using var encoded = ImageDecoder.Decode(data);

        using var decoded = ImageDecoder.Decode(data, new ImageDecodeOptions { AllowEncoded = false });

        Assert.Null(decoded.Encoded);
        Assert.Equal(encoded.Width * encoded.Height * 3, decoded.Pixels.Length);
        Assert.Equal(encoded.Colour, decoded.Colour);
        Assert.Equal(encoded.Resolution, decoded.Resolution);
    }

    [Fact]
    public void ReadExifFalse_LeavesExifOut()
    {
        var data = Fixtures.Load(Folder, "exif_first_camera.jpg");
        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { ReadExif = false });
        Assert.Null(image.Exif);
    }

    [Fact]
    public void AnImageBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "baseline_300dpi.jpg");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 64 * 48 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }
}
