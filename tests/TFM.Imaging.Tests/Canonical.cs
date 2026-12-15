using System.Security.Cryptography;

namespace TFM.Imaging.Tests;

/// <summary>
/// Turns a decoded image into one canonical layout so it can be compared with the expected pixels
/// whatever form the decoder chose: RGBA, 8 bits per sample, with grey replicated, palettes looked
/// up, and alpha taken from the alpha plane, the colour key, or 255.
/// </summary>
/// <remarks>
/// This is the library's own <see cref="DecodedImage.ToPixels"/> and <see cref="PixelImage.ConvertTo"/>.
/// The expected hashes in the manifests are computed by the fixture generators from the source
/// pixels, never from this code, so every fixture comparison tests the conversion as well as the
/// decoder.
/// </remarks>
internal static class Canonical
{
    public static byte[] ToRgba(DecodedImage image)
    {
        if (image.Encoded is not null)
            throw new InvalidOperationException("Encoded images have no samples to compare: " + image);
        if (image.Colour == ColourModel.Cmyk)
            throw new InvalidOperationException("CMYK has no canonical RGBA form; compare its samples directly.");

        using var pixels = image.ToPixels();
        return ToRgba(pixels);
    }

    public static byte[] ToRgba(PixelImage image)
    {
        using var rgba = image.ConvertTo(PixelLayout.Rgba8);
        return rgba.Pixels.ToArray();
    }

    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
