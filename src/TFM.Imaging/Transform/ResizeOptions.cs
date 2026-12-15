namespace TFM.Imaging;

/// <summary>How a resize fits the image to the box <see cref="ResizeOptions.Width"/> by <see cref="ResizeOptions.Height"/>.</summary>
public enum FitMode
{
    /// <summary>Stretch to exactly the box, ignoring the aspect ratio. For callers that size the output themselves.</summary>
    Exact,

    /// <summary>
    /// Fit inside the box, keeping the aspect ratio. Never enlarges unless
    /// <see cref="ResizeOptions.AllowUpscale"/>. A width or height of 0 leaves that side unbounded.
    /// </summary>
    Max,

    /// <summary>Cover the box, keeping the aspect ratio, and trim the overflow equally from both sides. The result is the box.</summary>
    Crop,

    /// <summary>Fit inside the box, keeping the aspect ratio, centred on <see cref="ResizeOptions.Background"/>. The result is the box.</summary>
    Pad
}

/// <summary>The resampling filter. Each is scaled with the reduction, so a large reduction averages every source pixel.</summary>
public enum ResizeFilter
{
    /// <summary><see cref="Bicubic"/> when reducing, <see cref="Bilinear"/> when enlarging.</summary>
    Auto,

    /// <summary>Averages the source pixels each output pixel covers. Sharp, can alias on fine detail.</summary>
    Box,

    /// <summary>Triangle filter. Soft.</summary>
    Bilinear,

    /// <summary>Cubic convolution (a = -0.5). The usual choice for photographs.</summary>
    Bicubic,

    /// <summary>Lanczos with three lobes. The sharpest; can ring at hard edges.</summary>
    Lanczos3
}

/// <summary>What <see cref="PixelImage.Resize"/> produces.</summary>
public sealed record ResizeOptions
{
    /// <summary>The box width in pixels. 0 means unbounded, which only <see cref="FitMode.Max"/> accepts.</summary>
    public int Width { get; init; }

    /// <summary>The box height in pixels. 0 means unbounded, which only <see cref="FitMode.Max"/> accepts.</summary>
    public int Height { get; init; }

    /// <summary>How the image fits the box. Defaults to <see cref="FitMode.Max"/>.</summary>
    public FitMode Fit { get; init; } = FitMode.Max;

    /// <summary>
    /// Whether <see cref="FitMode.Max"/> may enlarge an image smaller than the box. The other fits
    /// always produce the size asked for, enlarging if they must.
    /// </summary>
    public bool AllowUpscale { get; init; }

    /// <summary>
    /// For <see cref="FitMode.Pad"/>: the colour around the image. <see langword="null"/> (the
    /// default) leaves it transparent, and the result is <see cref="PixelLayout.Rgba8"/>.
    /// </summary>
    public RgbColour? Background { get; init; }

    /// <summary>The resampling filter. Defaults to <see cref="ResizeFilter.Auto"/>.</summary>
    public ResizeFilter Filter { get; init; } = ResizeFilter.Auto;

    internal void Validate()
    {
        if (Width < 0 || Height < 0)
            throw new ArgumentOutOfRangeException(nameof(Width), $"The box {Width} x {Height} has a negative side.");
        if (Fit == FitMode.Max ? Width == 0 && Height == 0 : Width == 0 || Height == 0)
            throw new ArgumentException(Fit == FitMode.Max
                ? "A Max fit needs a width, a height or both."
                : $"A {Fit} fit needs both a width and a height.", nameof(Width));
        if (!Enum.IsDefined(Fit))
            throw new ArgumentOutOfRangeException(nameof(Fit), Fit, "Not a fit mode.");
        if (!Enum.IsDefined(Filter))
            throw new ArgumentOutOfRangeException(nameof(Filter), Filter, "Not a resize filter.");
    }
}
