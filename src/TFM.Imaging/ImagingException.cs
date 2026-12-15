namespace TFM.Imaging;

/// <summary>
/// Why an image could not be decoded, identified or processed.
/// </summary>
public enum ImagingErrorKind
{
    /// <summary>The data is a valid image, but uses a feature this library does not decode.</summary>
    Unsupported,

    /// <summary>The data is not a valid image: truncated, malformed or internally inconsistent.</summary>
    Corrupt,

    /// <summary>The image, or the working pixels it needs, is larger than <see cref="ImageDecodeOptions"/> allows.</summary>
    LimitExceeded
}

/// <summary>
/// Thrown when an image cannot be decoded, identified or processed. Every path that reads image
/// data reports failure through this type, so a caller handling untrusted input needs one catch,
/// and never sees an <see cref="IndexOutOfRangeException"/> or a decompression exception from
/// inside a decoder. Mistakes in the calling code are reported with the usual argument and state
/// exceptions instead.
/// </summary>
public sealed class ImagingException : Exception
{
    /// <summary>Creates an exception for a decoding failure.</summary>
    public ImagingException(ImagingErrorKind kind, ImageFormat format, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Format = format;
    }

    /// <summary>Why decoding failed.</summary>
    public ImagingErrorKind Kind { get; }

    /// <summary>The format being decoded when it failed, or <see cref="ImageFormat.Unknown"/>.</summary>
    public ImageFormat Format { get; }

    public override string ToString() => $"{nameof(ImagingException)} ({Kind}, {Format}): {Message}";

    internal static ImagingException Corrupt(ImageFormat format, string message, Exception? inner = null) =>
        new(ImagingErrorKind.Corrupt, format, message, inner);

    internal static ImagingException Unsupported(ImageFormat format, string message) =>
        new(ImagingErrorKind.Unsupported, format, message);

    internal static ImagingException LimitExceeded(ImageFormat format, string message) =>
        new(ImagingErrorKind.LimitExceeded, format, message);
}
