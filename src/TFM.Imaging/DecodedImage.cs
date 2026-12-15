using System.Text;
using TFM.Imaging.Internal;
using TFM.Imaging.Pixels;

namespace TFM.Imaging;

/// <summary>How a pixel's samples describe its colour.</summary>
public enum ColourModel
{
    /// <summary>One sample per pixel, from black (0) to white (the maximum).</summary>
    Grey,

    /// <summary>Three samples per pixel: red, green, blue.</summary>
    Rgb,

    /// <summary>Four samples per pixel: cyan, magenta, yellow, black, where 0 is no ink.</summary>
    Cmyk,

    /// <summary>One sample per pixel, an index into <see cref="DecodedImage.Palette"/>.</summary>
    Indexed
}

/// <summary>What a resolution's numbers are measured in.</summary>
public enum ResolutionUnit
{
    /// <summary>No unit: the two numbers only give the pixel aspect ratio.</summary>
    AspectRatio,

    /// <summary>Pixels per inch.</summary>
    PixelsPerInch,

    /// <summary>Pixels per centimetre.</summary>
    PixelsPerCentimetre
}

/// <summary>The resolution an image declares, if any.</summary>
public readonly record struct Resolution(double Horizontal, double Vertical, ResolutionUnit Unit)
{
    /// <summary>No declared resolution.</summary>
    public static Resolution Unknown => default;

    /// <summary>Whether both numbers are positive and measured in a real unit.</summary>
    public bool IsKnown => Horizontal > 0 && Vertical > 0 && Unit != ResolutionUnit.AspectRatio;

    public override string ToString() => IsKnown ? $"{Horizontal:0.##} x {Vertical:0.##} {Unit}" : "unknown";
}

/// <summary>
/// A colour key: pixels whose samples all fall within these ranges are fully transparent, and all
/// other pixels are fully opaque. This is the form of a PNG tRNS chunk on a grey or RGB image, and
/// of a GIF's transparent index, and it is exactly a PDF image's colour key /Mask array.
/// </summary>
public sealed class ColourKey
{
    private readonly int[] _ranges;

    /// <summary>Creates a key from a minimum and maximum per sample, in sample order.</summary>
    public ColourKey(params int[] ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Length == 0 || ranges.Length % 2 != 0)
            throw new ArgumentException("A colour key needs a minimum and a maximum for each sample.", nameof(ranges));
        for (int i = 0; i < ranges.Length; i += 2)
        {
            if (ranges[i] < 0 || ranges[i] > ranges[i + 1])
                throw new ArgumentException($"The range {ranges[i]} to {ranges[i + 1]} is not valid.", nameof(ranges));
        }

        _ranges = (int[])ranges.Clone();
    }

    /// <summary>The minimum and maximum for each sample: min0, max0, min1, max1 and so on.</summary>
    public IReadOnlyList<int> Ranges => _ranges;

    public override string ToString() => "[" + string.Join(' ', _ranges) + "]";
}

/// <summary>The encodings a decoder may hand back undecoded.</summary>
public enum EncodedImageKind
{
    /// <summary>A whole JPEG file (baseline or progressive, Huffman coded, 8 bits per sample).</summary>
    Jpeg,

    /// <summary>
    /// A zlib stream of PNG-filtered rows, as found in a PNG's IDAT chunks. Each row starts with
    /// its PNG filter type byte; the colours, bits per component and columns come from the image.
    /// </summary>
    PngDeflate,

    /// <summary>CCITT Group 3 or Group 4 fax data; see <see cref="EncodedImage.Ccitt"/>.</summary>
    Ccitt
}

/// <summary>
/// The parameters a CCITT decoder needs. <see cref="K"/> follows the PDF and TIFF convention:
/// negative for Group 4, 0 for one-dimensional Group 3, positive for two-dimensional Group 3.
/// </summary>
public sealed record CcittParameters(int K, bool BlackIs1, bool EncodedByteAlign, bool EndOfLine);

/// <summary>
/// Image data left in its original encoding, because the consumer can use that encoding as it
/// is. The image's <see cref="DecodedImage.Width"/>, <see cref="DecodedImage.Height"/>,
/// <see cref="DecodedImage.Colour"/> and <see cref="DecodedImage.BitsPerComponent"/> describe it.
/// </summary>
public sealed class EncodedImage
{
    internal EncodedImage(EncodedImageKind kind, ReadOnlyMemory<byte> data, bool invertedCmyk = false, CcittParameters? ccitt = null)
    {
        if (kind == EncodedImageKind.Ccitt && ccitt is null)
            throw new ArgumentException("CCITT data needs its parameters.", nameof(ccitt));

        Kind = kind;
        Data = data;
        InvertedCmyk = invertedCmyk;
        Ccitt = ccitt;
    }

    /// <summary>How <see cref="Data"/> is encoded.</summary>
    public EncodedImageKind Kind { get; }

    /// <summary>
    /// The encoded bytes. For JPEG, and for a PNG whose image data sits in one IDAT chunk, this is
    /// a slice of the memory passed to <see cref="ImageDecoder.Decode"/>, not a copy, so that
    /// memory must stay unchanged while this is in use.
    /// </summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>
    /// For a four component JPEG: whether the samples are stored inverted, as Adobe applications
    /// write CMYK and YCCK JPEGs (marked by an APP14 Adobe segment). A PDF consumer writes
    /// /Decode [1 0 1 0 1 0 1 0] for these.
    /// </summary>
    public bool InvertedCmyk { get; }

    /// <summary>For <see cref="EncodedImageKind.Ccitt"/>: how the data was coded.</summary>
    public CcittParameters? Ccitt { get; }

    public override string ToString() => $"{Kind}, {Data.Length:N0} bytes" + (InvertedCmyk ? ", inverted CMYK" : "");
}

/// <summary>
/// A decoded image, in the layout a PDF image stream holds: packed rows of samples at the image's
/// own colour model and bit depth, with any alpha as a separate plane. Grey stays grey, a palette
/// stays a palette and 1-bit stays 1-bit, so nothing is expanded on the way to the output.
/// </summary>
/// <remarks>
/// Either <see cref="Pixels"/> or <see cref="Encoded"/> holds the image. The buffers are rented
/// from a pool; dispose the image when done with it, after which its memory must not be read.
/// </remarks>
public sealed class DecodedImage : IDisposable
{
    private PooledBuffer? _pixels;
    private PooledBuffer? _alpha;
    private PooledBuffer? _encodedBuffer;
    private bool _disposed;

    internal DecodedImage(
        ImageFormat source,
        int width,
        int height,
        ColourModel colour,
        int bitsPerComponent,
        PooledBuffer? pixels,
        PooledBuffer? alpha = null,
        byte[]? palette = null,
        ColourKey? colourKey = null,
        EncodedImage? encoded = null,
        PooledBuffer? encodedBuffer = null,
        Resolution resolution = default,
        ExifData? exif = null)
    {
        Source = source;
        Width = width;
        Height = height;
        Colour = colour;
        BitsPerComponent = bitsPerComponent;
        _pixels = pixels;
        _alpha = alpha;
        Palette = palette ?? [];
        ColourKey = colourKey;
        Encoded = encoded;
        _encodedBuffer = encodedBuffer;
        Resolution = resolution;
        Exif = exif;

        Validate();
    }

    /// <summary>The format the image was decoded from.</summary>
    public ImageFormat Source { get; private set; }

    /// <summary>Relabels an image decoded by another format's decoder from inside a container, such as a PNG inside an icon.</summary>
    internal DecodedImage WithSource(ImageFormat source)
    {
        Source = source;
        return this;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>How the samples describe colour.</summary>
    public ColourModel Colour { get; }

    /// <summary>Bits per sample: 1, 2, 4 or 8. Sixteen bit sources are reduced to 8.</summary>
    public int BitsPerComponent { get; }

    /// <summary>Samples per pixel: 3 for RGB, 4 for CMYK, otherwise 1.</summary>
    public int ComponentCount => ComponentsOf(Colour);

    /// <summary>Bytes per row of <see cref="Pixels"/>. Rows are packed and start on a byte boundary.</summary>
    public int Stride => (int)(((long)Width * ComponentCount * BitsPerComponent + 7) / 8);

    /// <summary>
    /// The samples, <see cref="Stride"/> bytes per row, top row first, most significant bits first
    /// within a byte. Empty when the image is held in <see cref="Encoded"/>.
    /// </summary>
    public ReadOnlyMemory<byte> Pixels => _pixels?.Memory ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Alpha, one byte per pixel (0 transparent, 255 opaque), top row first. Empty when the image
    /// is fully opaque or its transparency is a <see cref="ColourKey"/>.
    /// </summary>
    public ReadOnlyMemory<byte> Alpha => _alpha?.Memory ?? ReadOnlyMemory<byte>.Empty;

    /// <summary>Whether the image carries an alpha plane.</summary>
    public bool HasAlpha => _alpha is not null;

    /// <summary>For <see cref="ColourModel.Indexed"/>: the palette as red, green, blue byte triplets.</summary>
    public ReadOnlyMemory<byte> Palette { get; }

    /// <summary>The colour key marking transparent pixels, when transparency takes that form.</summary>
    public ColourKey? ColourKey { get; }

    /// <summary>The image left in its original encoding, when the decoder could do that.</summary>
    public EncodedImage? Encoded { get; }

    /// <summary>The resolution the image declares.</summary>
    public Resolution Resolution { get; }

    /// <summary>EXIF metadata, when the image carries it and it was asked for.</summary>
    public ExifData? Exif { get; }

    /// <summary>
    /// Expands the samples to working pixels; see <see cref="ImageDecoder.DecodePixels"/> for the
    /// layout chosen. The result is a separate image, and this one still needs disposing.
    /// </summary>
    /// <exception cref="InvalidOperationException">The image is held <see cref="Encoded"/>, so there are no samples to expand.</exception>
    /// <exception cref="ImagingException">The working pixels would not fit in one buffer.</exception>
    public PixelImage ToPixels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PixelConverter.ToPixels(this, long.MaxValue);
    }

    /// <summary>Returns the pooled buffers. The image's memory must not be read afterwards.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _pixels?.Dispose();
        _alpha?.Dispose();
        _encodedBuffer?.Dispose();
        _pixels = null;
        _alpha = null;
        _encodedBuffer = null;
    }

    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(Source).Append(' ').Append(Width).Append(" x ").Append(Height).Append(", ")
            .Append(Colour).Append(' ').Append(BitsPerComponent).Append("-bit");
        if (Colour == ColourModel.Indexed)
            text.Append(", ").Append(Palette.Length / 3).Append(" colours");
        if (HasAlpha)
            text.Append(", alpha");
        if (ColourKey is not null)
            text.Append(", colour key ").Append(ColourKey);
        if (Encoded is not null)
            text.Append(", encoded ").Append(Encoded);
        return text.ToString();
    }

    internal static int ComponentsOf(ColourModel colour) => colour switch
    {
        ColourModel.Rgb => 3,
        ColourModel.Cmyk => 4,
        _ => 1
    };

    private void Validate()
    {
        if (Width <= 0 || Height <= 0)
            throw new ArgumentException($"The size {Width} x {Height} is not valid.");
        if (BitsPerComponent is not (1 or 2 or 4 or 8))
            throw new ArgumentException($"{BitsPerComponent} bits per component is not supported.");
        if (Colour is ColourModel.Rgb or ColourModel.Cmyk && BitsPerComponent != 8)
            throw new ArgumentException($"{Colour} images are held at 8 bits per component.");
        if (Colour == ColourModel.Indexed && (Palette.Length == 0 || Palette.Length % 3 != 0 || Palette.Length / 3 > 1 << BitsPerComponent))
            throw new ArgumentException($"An indexed image needs a palette of 1 to {1 << BitsPerComponent} RGB colours.");

        if (Encoded is null)
        {
            if (_pixels is null || _pixels.Length != (long)Stride * Height)
                throw new ArgumentException($"The pixels must be {Stride} x {Height} bytes.");
        }
        else if (_pixels is not null)
        {
            throw new ArgumentException("An image is held either as pixels or encoded, not both.");
        }

        if (_alpha is not null && _alpha.Length != (long)Width * Height)
            throw new ArgumentException($"The alpha plane must be {Width} x {Height} bytes.");
        if (_alpha is not null && ColourKey is not null)
            throw new ArgumentException("An image has either an alpha plane or a colour key, not both.");
        if (ColourKey is not null && ColourKey.Ranges.Count != 2 * ComponentCount)
            throw new ArgumentException($"A colour key for {Colour} needs {2 * ComponentCount} values.");
    }
}
