using TFM.Imaging.WebP;

namespace TFM.Imaging.Tests;

public class WebPTests
{
    private const string Folder = "webp";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    public static TheoryData<string> AlphFiles()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key))
        {
            if (entry.TryGetProperty("alph", out _))
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        string outcome = expect.GetProperty("outcome").GetString()!;

        if (outcome == "lossy")
        {
            // The VP8 decoder ports libwebp, so lossy output must match libwebp's exactly.
            var lossy = expect.GetProperty("lossy");
            using var decoded = ImageDecoder.Decode(data);
            Assert.Equal(lossy.GetProperty("width").GetInt32(), decoded.Width);
            Assert.Equal(lossy.GetProperty("height").GetInt32(), decoded.Height);
            Assert.Equal(ColourModel.Rgb, decoded.Colour);
            Assert.Equal(8, decoded.BitsPerComponent);
            Assert.Equal(lossy.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(decoded)));
            return;
        }

        if (outcome != "decoded")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
            Assert.Equal(outcome == "unsupported" ? ImagingErrorKind.Unsupported : ImagingErrorKind.Corrupt, error.Kind);
            Assert.Equal(ImageFormat.WebP, error.Format);
            return;
        }

        using var image = ImageDecoder.Decode(data);

        Assert.Equal(ImageFormat.WebP, image.Source);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(Enum.Parse<ColourModel>(expect.GetProperty("colour").GetString()!), image.Colour);
        Assert.Equal(expect.GetProperty("bitsPerComponent").GetInt32(), image.BitsPerComponent);
        Assert.Null(image.Encoded);

        // Never an alpha plane (or key) on an opaque image, always one on a transparent image.
        bool opaque = expect.GetProperty("opaque").GetBoolean();
        Assert.Equal(!opaque, image.HasAlpha || image.ColourKey is not null);
        if (image.HasAlpha)
            Assert.Contains(image.Alpha.ToArray(), a => a != 255);

        Assert.Equal(expect.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(image)));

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
        else
        {
            Assert.Null(image.Exif);
        }
    }

    [Theory]
    [MemberData(nameof(AlphFiles))]
    public void AlphaChunk_DecodesToTheSourceAlpha(string file)
    {
        var alph = Fixtures.Manifest(Folder)[file].GetProperty("alph");
        var data = Fixtures.Load(Folder, file);
        int width = alph.GetProperty("width").GetInt32();
        int height = alph.GetProperty("height").GetInt32();
        var chunk = data.AsSpan(alph.GetProperty("offset").GetInt32(), alph.GetProperty("length").GetInt32());

        Assert.Equal(alph.GetProperty("compression").GetInt32(), WebPAlpha.CompressionOf(chunk));
        Assert.Equal(alph.GetProperty("filter").GetInt32(), WebPAlpha.FilterOf(chunk));

        var alpha = new byte[width * height];
        WebPAlpha.Decode(chunk, width, height, alpha, long.MaxValue);
        Assert.Equal(alph.GetProperty("alphaSha256").GetString(), Canonical.Sha256(alpha));
    }

    [Fact]
    public void AlphaFixtures_CoverEveryFilterWithBothCompressions()
    {
        var combinations = Fixtures.Manifest(Folder).Values
            .Where(e => e.TryGetProperty("alph", out _))
            .Select(e => e.GetProperty("alph"))
            .Select(a => (a.GetProperty("filter").GetInt32(), a.GetProperty("compression").GetInt32()))
            .ToHashSet();

        for (int filter = 0; filter < 4; filter++)
        {
            Assert.Contains((filter, 0), combinations);
            Assert.Contains((filter, 1), combinations);
        }
    }

    [Fact]
    public void AlphaChunk_RawAndShorterThanThePlane_IsCorrupt()
    {
        var error = Assert.Throws<ImagingException>(() => WebPAlpha.Decode([0x00, 1, 2, 3], 2, 2, new byte[4], long.MaxValue));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }

    [Fact]
    public void AlphaChunk_UndefinedCompression_IsCorrupt()
    {
        var error = Assert.Throws<ImagingException>(() => WebPAlpha.Decode([0x02, 1, 2, 3, 4], 2, 2, new byte[4], long.MaxValue));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }

    [Theory]
    [InlineData("vp8x_exif.webp")]
    [InlineData("vp8x_exif_prefixed.webp")]
    [InlineData("anim_crafted_offset_exif.webp")]
    public void Resolution_ComesFromTheExifChunk(string file)
    {
        // WebP has no resolution field of its own, so EXIF's XResolution and YResolution are it.
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, file));
        Assert.Equal(new Resolution(72, 72, ResolutionUnit.PixelsPerInch), image.Resolution);
    }

    [Fact]
    public void Resolution_IsUnknownWithoutExif()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "lossy_simple.webp"));
        Assert.False(image.Resolution.IsKnown);
    }

    [Fact]
    public void Lossy_WithoutAlpha_IsRgbWithNoAlphaPlane()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "lossy_simple.webp"));
        Assert.Equal(ColourModel.Rgb, image.Colour);
        Assert.False(image.HasAlpha);
        Assert.Null(image.ColourKey);
    }

    [Fact]
    public void PaletteImage_IsIndexedAtItsBundledDepth()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "palette_2.webp"));
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.Equal(1, image.BitsPerComponent);
        Assert.Equal(2 * 3, image.Palette.Length);
        Assert.False(image.HasAlpha);
        Assert.Equal(image.Stride * image.Height, image.Pixels.Length);
    }

    [Fact]
    public void PaletteWithOutOfRangeIndices_AddsTransparentBlackEntries()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "crafted_palette_out_of_range.webp"));
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.Equal(2, image.BitsPerComponent);
        Assert.Equal(4 * 3, image.Palette.Length);
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void PaletteWithOneTransparentEntry_UsesAColourKey()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "palette_16_one_transparent.webp"));
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.False(image.HasAlpha);
        Assert.NotNull(image.ColourKey);
        Assert.Equal(image.ColourKey.Ranges[0], image.ColourKey.Ranges[1]);
    }

    [Fact]
    public void PaletteWithPartialAlpha_UsesAnAlphaPlane()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "palette_8_alpha_levels.webp"));
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.True(image.HasAlpha);
        Assert.Null(image.ColourKey);
    }

    [Fact]
    public void PaletteNotAppliedLast_IsRgb()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "crafted_subtract_green_then_palette.webp"));
        Assert.Equal(ColourModel.Rgb, image.Colour);
    }

    [Fact]
    public void AnimatedFirstFrame_IsPlacedOnATransparentCanvas()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "anim_crafted_offset_exif.webp"));
        Assert.Equal((48, 40), (image.Width, image.Height));
        Assert.True(image.HasAlpha);

        var alpha = image.Alpha.Span;
        var rgb = image.Pixels.Span;
        Assert.Equal(0, alpha[0]);
        Assert.Equal(0, alpha[3 * 48 + 6]);
        Assert.Equal(0, alpha[4 * 48 + 26]);
        Assert.True(rgb[..(4 * 48 * 3)].IndexOfAnyExcept((byte)0) < 0, "Canvas above the frame is transparent black");

        // The frame's alpha ramps from 0 in its first column to 255 in its last.
        Assert.Equal(0, alpha[5 * 48 + 6]);
        Assert.Equal(255, alpha[5 * 48 + 25]);
        Assert.Equal("Acme", image.Exif?.Find("Make")?.Text);
    }

    [Fact]
    public void AnimatedFirstFrame_CoveringTheCanvas_IsDecodedLikeAStill()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "anim_lossless_full_frame.webp"));
        Assert.False(image.HasAlpha);
        Assert.Null(image.ColourKey);
    }

    [Fact]
    public void ReadExifFalse_LeavesExifOut()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "vp8x_exif.webp"), new ImageDecodeOptions { ReadExif = false });
        Assert.Null(image.Exif);
    }

    [Fact]
    public void AnImageBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "lossless_m4_q75.webp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 64 * 48 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void AnAnimationCanvasBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "anim_crafted_offset_exif.webp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 48 * 40 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void WorkingBuffersBeyondMaxDecodedBytes_AreLimitExceeded()
    {
        // Enough for the output planes and the ARGB buffer, not for the Huffman tables as well.
        var data = Fixtures.Load(Folder, "lossless_m4_q75.webp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 64 * 48 * 8 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 64 * 48 * 8 + (1 << 20) });
        Assert.Equal(64, image.Width);
    }

    [Fact]
    public void Dispose_ReturnsTheBuffersAndCanBeRepeated()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "lossless_alpha_m5.webp"));
        Assert.False(image.Pixels.IsEmpty);
        Assert.True(image.HasAlpha);

        image.Dispose();
        image.Dispose();

        Assert.True(image.Pixels.IsEmpty);
        Assert.True(image.Alpha.IsEmpty);
    }

    [Theory]
    [InlineData("crafted_backrefs_cache.webp")]
    [InlineData("crafted_predictor_all_modes.webp")]
    [InlineData("palette_16.webp")]
    [InlineData("anim_crafted_offset_exif.webp")]
    public void EveryTruncation_FailsWithImagingException(string file)
    {
        var data = Fixtures.Load(Folder, file);
        for (int length = 0; length < data.Length; length++)
        {
            try
            {
                using var image = ImageDecoder.Decode(data.AsMemory(0, length));
            }
            catch (ImagingException)
            {
            }
        }
    }

    [Fact]
    public void ARiffSizeLongerThanTheFile_IsCorrupt()
    {
        var data = Fixtures.Load(Folder, "lossless_m0_q0.webp");
        int riffSize = BitConverter.ToInt32(data, 4);

        var longer = (byte[])data.Clone();
        BitConverter.GetBytes(riffSize + 2).CopyTo(longer, 4);
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(longer));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }
}
