namespace TFM.Imaging;

/// <summary>A size in pixels.</summary>
public readonly record struct ImageSize(int Width, int Height)
{
    public override string ToString() => $"{Width} x {Height}";
}

/// <summary>
/// Limits and choices for decoding. The defaults suit untrusted input: an image from a remote URL
/// or a data URL can claim any size in its header, so the limits are checked against the header
/// before any buffer is allocated.
/// </summary>
public sealed record ImageDecodeOptions
{
    /// <summary>The options used when none are given.</summary>
    public static ImageDecodeOptions Default { get; } = new();

    /// <summary>
    /// The most pixels (width times height) an image may have. Defaults to 100 million, which is
    /// beyond any photograph a document is likely to carry and well short of exhausting memory.
    /// </summary>
    public long MaxPixels { get; init; } = 100_000_000;

    /// <summary>
    /// The most bytes a decoder may allocate for one image's samples, alpha and intermediate
    /// buffers together. <see cref="ImageDecoder.DecodePixels"/> also checks the working pixels
    /// against it. Defaults to 1 GiB.
    /// </summary>
    public long MaxDecodedBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Whether a decoder may return the image still encoded (<see cref="DecodedImage.Encoded"/>)
    /// when a consumer such as a PDF writer can use that encoding directly. Defaults to
    /// <see langword="true"/>, which avoids a decompress and recompress round trip, and returns
    /// every supported JPEG undecoded. <see langword="false"/> decodes every format to samples.
    /// </summary>
    public bool AllowEncoded { get; init; } = true;

    /// <summary>Whether to read EXIF metadata. Defaults to <see langword="true"/>.</summary>
    public bool ReadExif { get; init; } = true;

    /// <summary>
    /// The size, in stored (not oriented) pixels, the caller will scale the image down to. A
    /// decoder that can decode smaller cheaply picks the largest reduction that keeps both sides at
    /// least this large, and <see cref="DecodedImage.Width"/> and <see cref="DecodedImage.Height"/>
    /// report the size it decoded at. Only JPEG reduces, by 1/2, 1/4 or 1/8 through scaled IDCTs;
    /// other formats ignore this. <see langword="null"/> (the default) decodes at full size.
    /// </summary>
    public ImageSize? TargetSize { get; init; }

    internal void Validate()
    {
        if (MaxPixels <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPixels), MaxPixels, "MaxPixels must be positive.");
        if (MaxDecodedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxDecodedBytes), MaxDecodedBytes, "MaxDecodedBytes must be positive.");
        if (TargetSize is { } target && (target.Width < 1 || target.Height < 1))
            throw new ArgumentOutOfRangeException(nameof(TargetSize), target, "TargetSize must be at least 1 x 1.");
    }

    /// <summary>
    /// Throws <see cref="ImagingErrorKind.LimitExceeded"/> or <see cref="ImagingErrorKind.Corrupt"/>
    /// unless an image of this size, decoded at the given bits per pixel, fits these options.
    /// Decoders call this from the header, before allocating.
    /// </summary>
    internal void EnsureWithinLimits(ImageFormat format, long width, long height, int bitsPerPixel)
    {
        if (width <= 0 || height <= 0)
            throw ImagingException.Corrupt(format, $"The image size {width} x {height} is not valid.");

        long pixels = width * height;
        if (pixels > MaxPixels)
            throw ImagingException.LimitExceeded(format, $"The image is {width} x {height} ({pixels:N0} pixels), more than the {MaxPixels:N0} allowed.");

        long bytes = (width * bitsPerPixel + 7) / 8 * height;
        if (bytes > MaxDecodedBytes)
            throw ImagingException.LimitExceeded(format, $"The image would need {bytes:N0} bytes decoded, more than the {MaxDecodedBytes:N0} allowed.");
    }
}
