using TFM.Imaging.Internal;
using TFM.Imaging.Pixels;
using TFM.Imaging.Transform;

namespace TFM.Imaging;

/// <summary>How a <see cref="PixelImage"/> holds each pixel: 8 bits per sample, packed rows, top row first.</summary>
public enum PixelLayout
{
    /// <summary>One byte per pixel: grey, 0 black to 255 white.</summary>
    Grey8,

    /// <summary>Three bytes per pixel: red, green, blue.</summary>
    Rgb8,

    /// <summary>Four bytes per pixel: red, green, blue, alpha. Alpha is straight (not premultiplied); 0 is transparent.</summary>
    Rgba8
}

/// <summary>An opaque colour, used as the background that transparency is flattened onto.</summary>
public readonly record struct RgbColour(byte R, byte G, byte B)
{
    /// <summary>White, the background a JPEG gets by default.</summary>
    public static RgbColour White => new(255, 255, 255);

    /// <summary>Black.</summary>
    public static RgbColour Black => new(0, 0, 0);

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// Working pixels: 8 bits per sample in one of three <see cref="PixelLayout"/>s, ready to orient,
/// crop, resize and encode. <see cref="ImageDecoder.DecodePixels"/> and
/// <see cref="DecodedImage.ToPixels"/> produce one from any decoded image.
/// </summary>
/// <remarks>
/// Every operation returns a new image and leaves this one as it was, for its owner to dispose,
/// even when there is nothing to do (<see cref="Orient()"/> on an upright image still copies), so
/// <c>using</c> is always right. The buffer is rented from a pool; once disposed the image's
/// memory must not be read.
/// </remarks>
public sealed class PixelImage : IDisposable
{
    private PooledBuffer? _buffer;

    /// <summary>Creates an image with every sample 0: black, and in <see cref="PixelLayout.Rgba8"/> transparent.</summary>
    /// <param name="width">The width in pixels, at least 1.</param>
    /// <param name="height">The height in pixels, at least 1.</param>
    /// <param name="layout">How each pixel is held.</param>
    /// <param name="orientation">How the pixels must be turned to show upright; see <see cref="Orientation"/>.</param>
    public PixelImage(int width, int height, PixelLayout layout, ImageOrientation orientation = ImageOrientation.TopLeft)
        : this(width, height, layout, orientation, cleared: true)
    {
    }

    private PixelImage(int width, int height, PixelLayout layout, ImageOrientation orientation, bool cleared)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (!Enum.IsDefined(layout))
            throw new ArgumentOutOfRangeException(nameof(layout), layout, "Not a pixel layout.");
        if (!Enum.IsDefined(orientation))
            throw new ArgumentOutOfRangeException(nameof(orientation), orientation, "Not an orientation.");

        int bytesPerPixel = BytesPer(layout);
        long length = (long)width * height * bytesPerPixel;
        if (length > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(width), $"{width} x {height} {layout} pixels need {length:N0} bytes, more than one buffer can hold.");

        Width = width;
        Height = height;
        Layout = layout;
        Orientation = orientation;
        _buffer = cleared ? PooledBuffer.RentCleared((int)length) : PooledBuffer.Rent((int)length);
    }

    /// <summary>Creates an image whose samples the caller fills in full before handing it out.</summary>
    internal static PixelImage CreateUninitialised(int width, int height, PixelLayout layout, ImageOrientation orientation = ImageOrientation.TopLeft) =>
        new(width, height, layout, orientation, cleared: false);

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>How each pixel is held.</summary>
    public PixelLayout Layout { get; }

    /// <summary>
    /// How the pixels must be turned to show the image upright, from the source's EXIF.
    /// <see cref="Orient()"/> applies it; the result is <see cref="ImageOrientation.TopLeft"/>.
    /// </summary>
    public ImageOrientation Orientation { get; }

    /// <summary>Bytes per pixel: 1, 3 or 4.</summary>
    public int BytesPerPixel => BytesPer(Layout);

    /// <summary>Bytes per row. Rows are packed: <see cref="Width"/> times <see cref="BytesPerPixel"/>.</summary>
    public int Stride => Width * BytesPerPixel;

    /// <summary>Whether the layout carries alpha (<see cref="PixelLayout.Rgba8"/>).</summary>
    public bool HasAlpha => Layout == PixelLayout.Rgba8;

    /// <summary>The samples, <see cref="Stride"/> bytes per row, top row first.</summary>
    /// <exception cref="ObjectDisposedException">The image has been disposed.</exception>
    public Memory<byte> Pixels => Buffer.Memory;

    private PooledBuffer Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PixelImage));

    /// <summary>
    /// Converts to another layout. Removing alpha composites each pixel onto
    /// <paramref name="background"/> (white when <see langword="null"/>); adding it makes every
    /// pixel opaque. Colour to grey uses the ITU-R BT.601 weights, as most libraries do.
    /// </summary>
    public PixelImage ConvertTo(PixelLayout layout, RgbColour? background = null)
    {
        if (!Enum.IsDefined(layout))
            throw new ArgumentOutOfRangeException(nameof(layout), layout, "Not a pixel layout.");
        return PixelConverter.Convert(this, layout, background ?? RgbColour.White);
    }

    /// <summary>
    /// Composites every pixel onto <paramref name="background"/> and returns opaque
    /// <see cref="PixelLayout.Rgb8"/>: what a format without alpha, such as JPEG, needs.
    /// </summary>
    public PixelImage Flatten(RgbColour background) => ConvertTo(PixelLayout.Rgb8, background);

    /// <summary>Turns the pixels upright as <see cref="Orientation"/> says. The result is <see cref="ImageOrientation.TopLeft"/>.</summary>
    public PixelImage Orient() => Orient(Orientation);

    /// <summary>
    /// Transforms the pixels as <paramref name="orientation"/> says to show them upright, whatever
    /// <see cref="Orientation"/> holds. The result is <see cref="ImageOrientation.TopLeft"/>.
    /// </summary>
    public PixelImage Orient(ImageOrientation orientation)
    {
        if (!Enum.IsDefined(orientation))
            throw new ArgumentOutOfRangeException(nameof(orientation), orientation, "Not an orientation.");
        return Orienter.Apply(this, orientation);
    }

    /// <summary>
    /// Resizes as <paramref name="options"/> says: <see cref="FitMode.Exact"/>, <see cref="FitMode.Max"/>,
    /// <see cref="FitMode.Crop"/> or <see cref="FitMode.Pad"/>. Sizes are rounded to the nearest
    /// pixel, at least 1. The box is in stored pixels, so orient first to fit what the viewer sees.
    /// </summary>
    /// <remarks>
    /// The filter's support widens with the reduction, so a large reduction averages every source
    /// pixel rather than sampling a few: no aliasing, and no mipmaps needed. Alpha is premultiplied
    /// for filtering. The arithmetic follows Pillow's <c>Image.resize</c>.
    /// </remarks>
    /// <exception cref="ArgumentException">The box does not suit the fit (see <see cref="ResizeOptions"/>).</exception>
    public PixelImage Resize(ResizeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _ = Buffer;
        return Resampler.Apply(this, options);
    }

    /// <summary>
    /// Copies a rectangle of the stored pixels. The rectangle is in stored coordinates and the
    /// result keeps <see cref="Orientation"/>, so orient first to crop what the viewer sees.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is empty or not inside the image.</exception>
    public PixelImage Crop(int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if ((long)x + width > Width || (long)y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(width), $"The rectangle {width} x {height} at {x}, {y} is not inside the {Width} x {Height} image.");

        var source = Buffer.Span;
        var result = CreateUninitialised(width, height, Layout, Orientation);
        var target = result.Buffer.Span;
        int bpp = BytesPerPixel, sourceStride = Stride, targetStride = result.Stride;
        for (int row = 0; row < height; row++)
            source.Slice((y + row) * sourceStride + x * bpp, targetStride).CopyTo(target.Slice(row * targetStride, targetStride));
        return result;
    }

    /// <summary>Returns the pooled buffer. The image's memory must not be read afterwards.</summary>
    public void Dispose()
    {
        _buffer?.Dispose();
        _buffer = null;
    }

    public override string ToString() =>
        $"{Width} x {Height} {Layout}" + (Orientation == ImageOrientation.TopLeft ? "" : $", {Orientation}");

    internal Span<byte> Span => Buffer.Span;

    internal static int BytesPer(PixelLayout layout) => layout switch
    {
        PixelLayout.Grey8 => 1,
        PixelLayout.Rgb8 => 3,
        _ => 4
    };
}
