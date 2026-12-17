using System.Security.Cryptography;
using System.Text;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Tests;

/// <summary>
/// Metadata written by the encoders and carried by the renderer: what goes in must come back out
/// of the file, the pixels must not be touched, and with no metadata given the bytes must be what
/// they always were. With TFM_IMAGING_METADATA_DUMP set, every file written here is left for
/// tests/fixtures/verify_metadata.py to check with other software.
/// </summary>
public class MetadataEncodeTests
{
    private const string Folder = "metadata";

    public enum Target
    {
        Jpeg,
        Png,
        WebPLossy,
        WebPLossless,
        WebPLossyAlpha,
        WebPLosslessAlpha,
        GreyJpeg,
        GreyPng
    }

    [Theory]
    [InlineData(Target.Jpeg)]
    [InlineData(Target.Png)]
    [InlineData(Target.WebPLossy)]
    [InlineData(Target.WebPLossless)]
    [InlineData(Target.WebPLossyAlpha)]
    [InlineData(Target.WebPLosslessAlpha)]
    [InlineData(Target.GreyJpeg)]
    [InlineData(Target.GreyPng)]
    public void EncodedMetadata_ComesBackOut_AndThePixelsAreUntouched(Target target)
    {
        var metadata = FullMetadata();
        using var image = Picture(target);

        byte[] with = Encode(image, target, metadata);
        byte[] without = Encode(image, target, null);

        var read = ImageDecoder.ReadMetadata(with);
        AssertSameExif(metadata.Exif!, read.Exif);
        Assert.Equal(metadata.Xmp!.Packet.ToArray(), read.Xmp?.Packet.ToArray());
        Assert.Equal(metadata.IccProfile!.Data.ToArray(), read.IccProfile?.Data.ToArray());
        if (IsWebP(target))
            Assert.Null(read.Iptc);
        else
            Assert.Equal(metadata.Iptc!.Data.ToArray(), read.Iptc?.Data.ToArray());

        using var pixelsWith = ImageDecoder.DecodePixels(with);
        using var pixelsWithout = ImageDecoder.DecodePixels(without);
        Assert.Equal(pixelsWithout.Layout, pixelsWith.Layout);
        Assert.True(pixelsWithout.Pixels.Span.SequenceEqual(pixelsWith.Pixels.Span));
        Assert.True(ImageDecoder.ReadMetadata(without).IsEmpty);

        var info = ImageDecoder.Identify(with);
        Assert.Equal((image.Width, image.Height, ImageOrientation.RightTop), (info.Width, info.Height, info.Orientation));

        Dump(target + Extension(target), with, new
        {
            make = "Acme",
            orientation = 6,
            latitudeRef = "S",
            iccSha256 = Canonical.Sha256(metadata.IccProfile.Data.Span),
            title = "Harbour at dusk",
            objectName = IsWebP(target) ? null : "Harbour",
            width = image.Width,
            height = image.Height
        });
    }

    [Theory]
    [InlineData(Target.Jpeg)]
    [InlineData(Target.Png)]
    [InlineData(Target.WebPLossy)]
    [InlineData(Target.WebPLossless)]
    [InlineData(Target.WebPLossyAlpha)]
    public void NoMetadata_OrEmptyMetadata_WritesTheBytesItAlwaysDid(Target target)
    {
        using var image = Picture(target);

        byte[] plain = target switch
        {
            Target.Jpeg => ImageEncoder.EncodeJpeg(image),
            Target.Png => ImageEncoder.EncodePng(image),
            Target.WebPLossless => ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Lossless = true }),
            _ => ImageEncoder.EncodeWebP(image)
        };

        Assert.Equal(plain, Encode(image, target, null));
        Assert.Equal(plain, Encode(image, target, ImageMetadata.Empty));
        Assert.Equal(plain, Encode(image, target, new ImageMetadata { Exif = new ExifBuilder().Build() }));
    }

    [Fact]
    public void WebP_IptcAlone_IsNothingToWrite()
    {
        using var image = Picture(Target.WebPLossy);
        var iptcOnly = new ImageMetadata { Iptc = FullMetadata().Iptc };

        Assert.Equal(ImageEncoder.EncodeWebP(image), ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Metadata = iptcOnly }));
    }

    [Fact]
    public void WebP_FlagsSayWhatIsThere()
    {
        using var opaque = Picture(Target.WebPLossless);
        using var translucent = Picture(Target.WebPLosslessAlpha);
        var full = FullMetadata();

        // VP8X flags: profile 0x20, alpha 0x10, EXIF 0x08, XMP 0x04.
        Assert.Equal(0x2C, Vp8XFlags(ImageEncoder.EncodeWebP(opaque, new WebPEncodeOptions { Lossless = true, Metadata = full })));
        Assert.Equal(0x3C, Vp8XFlags(ImageEncoder.EncodeWebP(translucent, new WebPEncodeOptions { Lossless = true, Metadata = full })));
        Assert.Equal(0x08, Vp8XFlags(ImageEncoder.EncodeWebP(opaque, new WebPEncodeOptions { Metadata = new ImageMetadata { Exif = full.Exif } })));
        Assert.Equal(0x24, Vp8XFlags(ImageEncoder.EncodeWebP(opaque, new WebPEncodeOptions { Metadata = full with { Exif = null } })));

        static int Vp8XFlags(byte[] webp)
        {
            Assert.Equal("VP8X"u8.ToArray(), webp[12..16]);
            Assert.Equal(webp.Length - 8, BitConverter.ToInt32(webp, 4));
            return webp[20];
        }
    }

    [Fact]
    public void Jpeg_LargeProfile_IsSplitIntoParts_AndPngHoldsItWhole()
    {
        using var image = Picture(Target.Jpeg);
        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "big_srgb.icc"), out var profile));
        var metadata = new ImageMetadata { IccProfile = profile };

        byte[] jpeg = ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = metadata });
        byte[] png = ImageEncoder.EncodePng(image, new PngEncodeOptions { Metadata = metadata });
        byte[] webp = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Metadata = metadata });

        Assert.Equal(3, Count(jpeg, "ICC_PROFILE\0"u8));
        foreach (var file in new[] { jpeg, png, webp })
            Assert.Equal(profile.Data.ToArray(), ImageDecoder.ReadMetadata(file).IccProfile!.Data.ToArray());
        Dump("big_profile.jpg", jpeg, new { iccSha256 = Canonical.Sha256(profile.Data.Span), noExif = true, noXmp = true });
        Dump("big_profile.png", png, new { iccSha256 = Canonical.Sha256(profile.Data.Span), noExif = true, noXmp = true });
    }

    [Fact]
    public void Jpeg_LargeXmp_GoesIntoExtendedXmp_AndComesBackWhole()
    {
        using var image = Picture(Target.Jpeg);
        var builder = new XmpBuilder().SetLocalised(XmpNamespaces.Dc, "title", "Harbour at dusk");
        builder.SetItems(XmpNamespaces.Dc, "subject", Enumerable.Range(0, 4000).Select(i => $"keyword number {i} with some length to it"));
        builder.Set(XmpNamespaces.Xmp, "CreatorTool", "FixtureGen");
        var xmp = builder.Build();
        Assert.True(xmp.Packet.Length > 150_000);

        byte[] jpeg = ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = new ImageMetadata { Xmp = xmp } });

        // The main packet fits a segment, names the rest by the MD5 of its bytes, and the rest is in parts.
        var read = ImageDecoder.ReadMetadata(jpeg).Xmp!;
        Assert.True(read.Packet.Length <= 65502);
        Assert.True(Count(jpeg, "http://ns.adobe.com/xmp/extension/\0"u8) >= 3);
        Assert.True(read.IsReadable);
        Assert.Equal(xmp.Properties.Select(p => p.Path).Order(), read.Properties.Select(p => p.Path).Order());
        Assert.Equal(xmp.Keywords, read.Keywords);
        Assert.Equal("Harbour at dusk", read.Title);

        int guidAt = Encoding.ASCII.GetString(read.Packet.Span).IndexOf("HasExtendedXMP>", StringComparison.Ordinal) + "HasExtendedXMP>".Length;
        string guid = Encoding.ASCII.GetString(read.Packet.Span.Slice(guidAt, 32));
        Assert.Equal(guid, Convert.ToHexString(MD5.HashData(ExtendedPacketOf(jpeg, guid))));

        // The same metadata read from that JPEG goes whole into a PNG, and is split again in a JPEG.
        byte[] png = ImageEncoder.EncodePng(image, new PngEncodeOptions { Metadata = new ImageMetadata { Xmp = read } });
        var fromPng = ImageDecoder.ReadMetadata(png).Xmp!;
        Assert.Equal(xmp.Keywords, fromPng.Keywords);
        Assert.Null(fromPng.Find("http://ns.adobe.com/xmp/note/", "HasExtendedXMP"));

        byte[] again = ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = new ImageMetadata { Xmp = read } });
        Assert.Equal(xmp.Keywords, ImageDecoder.ReadMetadata(again).Xmp!.Keywords);
        Dump("extended_xmp.jpg", jpeg, new { title = "Harbour at dusk", noExif = true, noIcc = true });
    }

    [Fact]
    public void Jpeg_WhatCannotBeMadeToFit_IsRefusedAsALimit()
    {
        using var image = Picture(Target.Jpeg);

        // Unreadable XMP too large for a segment cannot be split.
        var unreadable = XmpData.FromPacket(Encoding.ASCII.GetBytes("<broken " + new string('x', 70_000)));
        AssertLimit(() => ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = new ImageMetadata { Xmp = unreadable } }));

        // PNG and WebP hold it whole, unreadable as it is.
        byte[] png = ImageEncoder.EncodePng(image, new PngEncodeOptions { Metadata = new ImageMetadata { Xmp = unreadable } });
        Assert.Equal(unreadable.Packet.ToArray(), ImageDecoder.ReadMetadata(png).Xmp!.Packet.ToArray());

        // EXIF larger than a segment even without a thumbnail.
        var huge = new ExifBuilder().SetBytes(0x927C, ExifDirectory.Exif, new byte[70_000]).Build();
        AssertLimit(() => ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = new ImageMetadata { Exif = huge } }));

        static void AssertLimit(Action encode) =>
            Assert.Equal(ImagingErrorKind.LimitExceeded, Assert.Throws<ImagingException>(encode).Kind);
    }

    [Fact]
    public void Jpeg_ExifTooLargeOnlyForItsThumbnail_IsWrittenWithoutIt()
    {
        using var image = Picture(Target.Jpeg);
        byte[] thumbnail = new byte[66_000];
        thumbnail[0] = 0xFF;
        thumbnail[1] = 0xD8;
        var exif = new ExifBuilder().SetText(0x010F, ExifDirectory.Primary, "Acme").SetThumbnail(thumbnail).Build();

        byte[] jpeg = ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = new ImageMetadata { Exif = exif } });
        byte[] png = ImageEncoder.EncodePng(image, new PngEncodeOptions { Metadata = new ImageMetadata { Exif = exif } });

        var fromJpeg = ImageDecoder.ReadMetadata(jpeg).Exif!;
        Assert.Equal("Acme", fromJpeg.Find("Make")!.Text);
        Assert.True(fromJpeg.Thumbnail.IsEmpty);
        Assert.Equal(66_000, ImageDecoder.ReadMetadata(png).Exif!.Thumbnail.Length);
    }

    [Theory]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Png)]
    [InlineData(ImageFormat.WebP)]
    public void Render_CarriesMetadataThatFitsTheResult(ImageFormat format)
    {
        byte[] source = SourceWithEverything(out int sourceWidth, out int sourceHeight);
        var options = new RenderOptions
        {
            Format = format,
            Resize = new ResizeOptions { Width = 6, Height = 6 },
            Metadata = MetadataKinds.All
        };

        var rendered = ImageRenderer.Render(source, options);
        var read = ImageDecoder.ReadMetadata(rendered.Bytes);

        // The source is stored on its side (orientation 6): the result is upright, and says so.
        Assert.Equal((sourceHeight * 6 / sourceWidth, 6), (rendered.Width, rendered.Height));
        Assert.Equal(ImageOrientation.TopLeft, read.Exif!.Orientation);
        Assert.Equal(ImageOrientation.TopLeft, ImageDecoder.Identify(rendered.Bytes).Orientation);
        Assert.Equal(rendered.Width, read.Exif.Find("PixelXDimension")!.Numbers[0]);
        Assert.Equal(rendered.Height, read.Exif.Find("PixelYDimension")!.Numbers[0]);
        Assert.True(read.Exif.Thumbnail.IsEmpty);
        Assert.DoesNotContain(read.Exif, e => e.Directory == ExifDirectory.Thumbnail);

        // What does not describe the pixels is carried as it was.
        Assert.Equal("Acme", read.Exif.Find("Make")!.Text);
        Assert.NotNull(read.Exif.Gps);
        Assert.Equal(new DateTimeOffset(2024, 3, 9, 17, 45, 30, 250, TimeSpan.FromHours(10)), read.Exif.DateTimeOriginal);
        Assert.Equal(IccWellKnownProfile.Srgb, read.IccProfile!.WellKnown);

        Assert.Equal("1", read.Xmp!.GetText(XmpNamespaces.Tiff, "Orientation"));
        Assert.Equal(rendered.Width.ToString(), read.Xmp.GetText(XmpNamespaces.Exif, "PixelXDimension"));
        Assert.Equal(rendered.Height.ToString(), read.Xmp.GetText(XmpNamespaces.Exif, "PixelYDimension"));
        Assert.Null(read.Xmp.Find(XmpNamespaces.Xmp, "Thumbnails"));
        Assert.Equal("Harbour at dusk", read.Xmp.Title);
        Assert.Equal(format == ImageFormat.WebP ? null : "Harbour", read.Iptc?.ObjectName);

        Dump($"rendered{Extension(format)}", rendered.Bytes, new
        {
            make = "Acme",
            orientation = 1,
            latitudeRef = "S",
            iccSha256 = Canonical.Sha256(read.IccProfile.Data.Span),
            title = "Harbour at dusk",
            objectName = format == ImageFormat.WebP ? null : "Harbour",
            width = rendered.Width,
            height = rendered.Height
        });
    }

    [Fact]
    public void Render_CarriesOnlyTheKindsAskedFor_AndNoneByDefault()
    {
        byte[] source = SourceWithEverything(out _, out _);
        var resize = new ResizeOptions { Width = 6, Height = 6 };

        var none = ImageRenderer.Render(source, new RenderOptions { Resize = resize });
        Assert.True(ImageDecoder.ReadMetadata(none.Bytes).IsEmpty);

        var profileOnly = ImageDecoder.ReadMetadata(ImageRenderer.Render(source, new RenderOptions { Resize = resize, Metadata = MetadataKinds.IccProfile }).Bytes);
        Assert.NotNull(profileOnly.IccProfile);
        Assert.Null(profileOnly.Exif);
        Assert.Null(profileOnly.Xmp);
        Assert.Null(profileOnly.Iptc);

        var noPlace = ImageDecoder.ReadMetadata(ImageRenderer.Render(source, new RenderOptions { Resize = resize, Metadata = MetadataKinds.Exif }).Bytes);
        Assert.Equal("Acme", noPlace.Exif!.Find("Make")!.Text);
        Assert.Null(noPlace.Exif.Gps);

        // The place alone: a block with the GPS directory and nothing added to it.
        var placeOnly = ImageDecoder.ReadMetadata(ImageRenderer.Render(source, new RenderOptions { Resize = resize, Metadata = MetadataKinds.Gps }).Bytes);
        Assert.NotNull(placeOnly.Exif!.Gps);
        Assert.All(placeOnly.Exif, e => Assert.Equal(ExifDirectory.Gps, e.Directory));
    }

    [Fact]
    public void Render_DropsAProfileThatIsNotOfTheResultsColourModel()
    {
        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "srgb_v4.icc"), out var rgb));
        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "grey_v2.icc"), out var grey));
        using var picture = Picture(Target.GreyPng);
        var options = new RenderOptions { Format = ImageFormat.Png, Metadata = MetadataKinds.All };

        byte[] mislabelled = ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = new ImageMetadata { IccProfile = rgb } });
        byte[] labelled = ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = new ImageMetadata { IccProfile = grey } });

        Assert.Null(ImageDecoder.ReadMetadata(ImageRenderer.Render(mislabelled, options).Bytes).IccProfile);
        Assert.Equal(IccColourSpace.Grey, ImageDecoder.ReadMetadata(ImageRenderer.Render(labelled, options).Bytes).IccProfile!.ColourSpace);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("abc")]
    [InlineData("message digest")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345678901234567890")]
    public void Md5_IsTheRfcsDigest(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);

        Assert.Equal(Convert.ToHexString(MD5.HashData(bytes)), Md5.HashToHex(bytes));
    }

    [Fact]
    public void Md5_AgreesWithThePlatforms_AtEveryLengthAroundABlock()
    {
        var random = new Random(5);
        for (int length = 0; length <= 200; length++)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            Assert.Equal(Convert.ToHexString(MD5.HashData(bytes)), Md5.HashToHex(bytes));
        }
    }

    // ---- helpers ----

    private static ImageMetadata FullMetadata()
    {
        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "srgb_v4.icc"), out var profile));
        return new ImageMetadata
        {
            Exif = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_le.jpg")).Exif,
            Xmp = XmpData.FromPacket(Fixtures.Load(Folder, "xmp_canonical.xmp")),
            IccProfile = profile,
            Iptc = IptcData.Read(Fixtures.Load(Folder, "iptc_utf8.iim"))
        };
    }

    /// <summary>
    /// A JPEG stored on its side with every kind of metadata, including the XMP properties that
    /// describe the stored pixels and so must change when the picture is rendered.
    /// </summary>
    private static byte[] SourceWithEverything(out int width, out int height)
    {
        using var picture = Picture(Target.Jpeg, 24, 12);
        (width, height) = (picture.Width, picture.Height);
        var full = FullMetadata();
        var xmp = XmpBuilder.From(full.Xmp!)
            .Set(XmpNamespaces.Tiff, "Orientation", "6")
            .Set(XmpNamespaces.Exif, "PixelXDimension", "24")
            .Set(XmpNamespaces.Exif, "PixelYDimension", "12")
            .SetItems(XmpNamespaces.Xmp, "Thumbnails", ["a picture of the source"], XmpValueKind.Alt)
            .Build();
        return ImageEncoder.EncodeJpeg(picture, new JpegEncodeOptions { Quality = 95, Metadata = full with { Xmp = xmp } });
    }

    private static PixelImage Picture(Target target, int width = 12, int height = 10)
    {
        var layout = target switch
        {
            Target.GreyJpeg or Target.GreyPng => PixelLayout.Grey8,
            Target.WebPLossyAlpha or Target.WebPLosslessAlpha => PixelLayout.Rgba8,
            _ => PixelLayout.Rgb8
        };
        var image = new PixelImage(width, height, layout);
        var pixels = image.Pixels.Span;
        int channels = image.BytesPerPixel;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < channels; c++)
                    pixels[(y * width + x) * channels + c] = (byte)(c == 3 ? (x < width / 2 ? 255 : 96) : 16 + x * 11 + y * 7 + c * 40);
            }
        }

        return image;
    }

    private static byte[] Encode(PixelImage image, Target target, ImageMetadata? metadata) => target switch
    {
        Target.Jpeg or Target.GreyJpeg => ImageEncoder.EncodeJpeg(image, new JpegEncodeOptions { Metadata = metadata }),
        Target.Png or Target.GreyPng => ImageEncoder.EncodePng(image, new PngEncodeOptions { Metadata = metadata }),
        Target.WebPLossless or Target.WebPLosslessAlpha => ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Lossless = true, Metadata = metadata }),
        _ => ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Metadata = metadata })
    };

    private static bool IsWebP(Target target) => target is Target.WebPLossy or Target.WebPLossless or Target.WebPLossyAlpha or Target.WebPLosslessAlpha;

    private static string Extension(Target target) => target switch
    {
        Target.Jpeg or Target.GreyJpeg => ".jpg",
        Target.Png or Target.GreyPng => ".png",
        _ => ".webp"
    };

    private static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => ".jpg",
        ImageFormat.Png => ".png",
        _ => ".webp"
    };

    private static void AssertSameExif(ExifData expected, ExifData? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(
            expected.Select(e => (e.Directory, e.Tag, e.Type, e.Count, Canonical.Sha256(e.Bytes.Span))),
            actual.Select(e => (e.Directory, e.Tag, e.Type, e.Count, Canonical.Sha256(e.Bytes.Span))));
        Assert.Equal(expected.Thumbnail.ToArray(), actual.Thumbnail.ToArray());
    }

    private static int Count(byte[] data, ReadOnlySpan<byte> pattern)
    {
        int count = 0, at = 0;
        while (true)
        {
            int found = data.AsSpan(at).IndexOf(pattern);
            if (found < 0)
                return count;
            count++;
            at += found + pattern.Length;
        }
    }

    /// <summary>The Extended XMP packet of a JPEG, joined from its segments in the order they are stored.</summary>
    private static byte[] ExtendedPacketOf(byte[] jpeg, string guid)
    {
        var prefix = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0" + guid);
        using var packet = new MemoryStream();
        int at = 0;
        while (true)
        {
            int found = jpeg.AsSpan(at).IndexOf(prefix);
            if (found < 0)
                return packet.ToArray();
            at += found;
            int segmentLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at - 2));
            int dataStart = at + prefix.Length + 8;
            packet.Write(jpeg, dataStart, at - 2 + segmentLength - dataStart);
            at = dataStart;
        }
    }

    private static void Dump(string name, byte[] data, object? described = null)
    {
        if (Environment.GetEnvironmentVariable("TFM_IMAGING_METADATA_DUMP") is not { Length: > 0 } folder)
            return;

        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name), data);
        if (described is not null)
        {
            var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            File.WriteAllText(Path.Combine(folder, Path.ChangeExtension(name, ".json")), JsonSerializer.Serialize(described, options));
        }
    }
}
