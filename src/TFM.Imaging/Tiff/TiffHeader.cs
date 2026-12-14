namespace TFM.Imaging.Tiff;

/// <summary>
/// The first image directory of a TIFF, read and checked: what the image is, how its samples
/// are laid out in strips or tiles, and what it decodes to. Anything this library cannot decode
/// is rejected here, before any buffer is allocated.
/// </summary>
/// <remarks>
/// <see cref="IfdReader"/> is lenient because EXIF is secondary metadata; image structure is not,
/// so a required tag that is missing or unreadable is <see cref="ImagingErrorKind.Corrupt"/>.
/// </remarks>
internal sealed class TiffHeader
{
    private const ushort ImageWidthTag = 256;
    private const ushort ImageLengthTag = 257;
    private const ushort BitsPerSampleTag = 258;
    private const ushort CompressionTag = 259;
    private const ushort PhotometricTag = 262;
    private const ushort FillOrderTag = 266;
    private const ushort StripOffsetsTag = 273;
    private const ushort SamplesPerPixelTag = 277;
    private const ushort RowsPerStripTag = 278;
    private const ushort StripByteCountsTag = 279;
    private const ushort XResolutionTag = 282;
    private const ushort YResolutionTag = 283;
    private const ushort PlanarConfigurationTag = 284;
    private const ushort T4OptionsTag = 292;
    private const ushort ResolutionUnitTag = 296;
    private const ushort PredictorTag = 317;
    private const ushort ColorMapTag = 320;
    private const ushort TileWidthTag = 322;
    private const ushort TileLengthTag = 323;
    private const ushort TileOffsetsTag = 324;
    private const ushort TileByteCountsTag = 325;
    private const ushort InkSetTag = 332;
    private const ushort ExtraSamplesTag = 338;
    private const ushort SampleFormatTag = 339;
    private const ushort YCbCrSubSamplingTag = 530;

    public const int CompressionNone = 1;
    public const int CompressionCcittRle = 2;
    public const int CompressionCcittT4 = 3;
    public const int CompressionCcittT6 = 4;
    public const int CompressionLzw = 5;
    public const int CompressionDeflate = 8;
    public const int CompressionPackBits = 32773;
    public const int CompressionDeflateOld = 32946;

    public const int PhotometricWhiteIsZero = 0;
    public const int PhotometricBlackIsZero = 1;
    public const int PhotometricYCbCr = 6;

    /// <summary>
    /// The K a PDF CCITTFaxDecode filter is given for two-dimensional Group 3 data. PDF only
    /// distinguishes negative, zero and positive K, and each T.4 line carries its own 1D or 2D
    /// tag bit, so the value is the T.4 maximum for fine resolution rather than anything read.
    /// </summary>
    private const int Group3TwoDimensionalK = 4;

    private readonly IfdReader _reader;

    public TiffHeader(IfdReader reader, List<IfdEntry> entries)
    {
        _reader = reader;
        BigEndian = reader.BigEndian;

        long width = Required(entries, ImageWidthTag, "ImageWidth");
        long height = Required(entries, ImageLengthTag, "ImageLength");
        if (width <= 0 || height <= 0)
            throw Corrupt($"The image size {width} x {height} is not valid.");
        if (width > int.MaxValue || height > int.MaxValue)
            throw ImagingException.LimitExceeded(ImageFormat.Tiff, $"The image size {width} x {height} is beyond what this library decodes.");
        Width = (int)width;
        Height = (int)height;

        long compression = Optional(entries, CompressionTag, CompressionNone);
        if (compression is 6 or 7)
            throw Unsupported("JPEG compressed TIFF images are not supported.");
        if (compression is not (CompressionNone or CompressionCcittRle or CompressionCcittT4 or CompressionCcittT6 or
            CompressionLzw or CompressionDeflate or CompressionPackBits or CompressionDeflateOld))
            throw Unsupported($"TIFF compression {compression} is not supported.");
        Compression = (int)compression;
        bool ccitt = Compression is CompressionCcittRle or CompressionCcittT4 or CompressionCcittT6;

        long photometric = Required(entries, PhotometricTag, "PhotometricInterpretation");
        if (photometric is < 0 or > ushort.MaxValue)
            throw Corrupt($"The TIFF photometric interpretation {photometric} is not valid.");
        Photometric = (int)photometric;

        long samples = Optional(entries, SamplesPerPixelTag, 1);
        if (samples is < 1 or > ushort.MaxValue)
            throw Corrupt($"The TIFF gives {samples} samples per pixel.");
        SamplesPerPixel = (int)samples;

        BitsPerSample = ReadBitsPerSample(entries);
        ReadSampleFormat(entries);

        long planar = Optional(entries, PlanarConfigurationTag, 1);
        if (planar is not (1 or 2))
            throw Corrupt($"The TIFF planar configuration {planar} is not valid.");
        Planar = planar == 2 && SamplesPerPixel > 1;

        long fillOrder = Optional(entries, FillOrderTag, 1);
        if (fillOrder is not (1 or 2))
            throw Corrupt($"The TIFF fill order {fillOrder} is not valid.");
        ReverseBits = fillOrder == 2;

        ColourSamples = ReadColourModel(entries, ccitt);
        ReadExtraSamples(entries);
        Predictor = ReadPredictor(entries);
        ReadChunkLayout(entries);
        Resolution = ReadResolution(entries);

        if (ccitt)
        {
            bool blackIsZero = Photometric == PhotometricBlackIsZero;
            Ccitt = Compression switch
            {
                CompressionCcittRle => new CcittParameters(0, blackIsZero, EncodedByteAlign: true, EndOfLine: false),
                CompressionCcittT4 => ReadT4Parameters(entries, blackIsZero),
                _ => new CcittParameters(-1, blackIsZero, EncodedByteAlign: false, EndOfLine: false)
            };
        }
    }

    public bool BigEndian { get; }
    public int Width { get; }
    public int Height { get; }
    public int Compression { get; }
    public int Photometric { get; }
    public int SamplesPerPixel { get; }
    public int BitsPerSample { get; }

    /// <summary>Whether samples are stored one plane per sample (PlanarConfiguration 2).</summary>
    public bool Planar { get; }

    /// <summary>Whether bits are stored least significant first in each byte (FillOrder 2).</summary>
    public bool ReverseBits { get; }

    /// <summary>The predictor to undo: 1 none or 2 horizontal differencing.</summary>
    public int Predictor { get; }

    public ColourModel Colour { get; private set; }

    /// <summary>Bits per output component: the TIFF depth, with 16 reduced to 8.</summary>
    public int OutputBits { get; private set; }

    /// <summary>Samples per pixel that carry colour: 1, 3 or 4.</summary>
    public int ColourSamples { get; }

    /// <summary>The index of the alpha sample within a pixel, or -1 for none.</summary>
    public int AlphaSample { get; private set; } = -1;

    /// <summary>Whether the colour samples are premultiplied by alpha.</summary>
    public bool AssociatedAlpha { get; private set; }

    public byte[]? Palette { get; private set; }

    /// <summary>For CCITT compression: how the data is coded, in PDF CCITTFaxDecode terms.</summary>
    public CcittParameters? Ccitt { get; }

    public Resolution Resolution { get; }

    public bool Tiled { get; private set; }
    public int ChunkWidth { get; private set; }
    public int ChunkHeight { get; private set; }
    public int ChunksAcross { get; private set; }
    public int ChunksDown { get; private set; }

    /// <summary>Strips or tiles per sample plane: one plane unless <see cref="Planar"/>.</summary>
    public int Planes => Planar ? SamplesPerPixel : 1;

    /// <summary>Bytes in one decoded row of a strip or tile.</summary>
    public long ChunkRowBytes => ((long)ChunkWidth * (Planar ? 1 : SamplesPerPixel) * BitsPerSample + 7) / 8;

    public int ChunkCount => ChunksAcross * ChunksDown * Planes;

    private IfdEntry Offsets { get; set; }
    private IfdEntry? ByteCounts { get; set; }

    /// <summary>
    /// The stored bytes of strip or tile <paramref name="index"/>, checked to lie within the data.
    /// Without byte counts (uncompressed data only) the expected size is assumed.
    /// </summary>
    public (long Offset, long Length) ChunkLocation(int index, long expectedBytes)
    {
        if (!_reader.TryGetInteger(Offsets, index, out long offset))
            throw Corrupt("A strip or tile offset is not readable.");

        long length = expectedBytes;
        if (ByteCounts is { } counts && !_reader.TryGetInteger(counts, index, out length))
            throw Corrupt("A strip or tile byte count is not readable.");

        long available = _reader.Data.Length;
        if (offset < 0 || length < 0 || offset > available || length > available - offset)
            throw Corrupt($"Strip or tile {index} ({length:N0} bytes at {offset:N0}) lies outside the {available:N0} byte file.");

        return (offset, length);
    }

    private int ReadBitsPerSample(List<IfdEntry> entries)
    {
        if (!TryFind(entries, BitsPerSampleTag, out var entry))
            return 1;

        long count = Math.Min(entry.Count, SamplesPerPixel);
        if (!_reader.TryGetInteger(entry, 0, out long bits))
            throw Corrupt("The TIFF BitsPerSample is not readable.");
        for (int i = 1; i < count; i++)
        {
            if (!_reader.TryGetInteger(entry, i, out long other) || other != bits)
                throw Unsupported("TIFF images with a different depth per sample are not supported.");
        }

        if (bits is 32 or 64)
            throw Unsupported($"{bits}-bit TIFF samples are not supported.");
        if (bits is not (1 or 2 or 4 or 8 or 16))
            throw Unsupported($"{bits} bits per sample is not supported; 1, 2, 4, 8 and 16 are.");
        return (int)bits;
    }

    private void ReadSampleFormat(List<IfdEntry> entries)
    {
        if (!TryFind(entries, SampleFormatTag, out var entry))
            return;

        long count = Math.Min(entry.Count, SamplesPerPixel);
        for (int i = 0; i < count; i++)
        {
            if (!_reader.TryGetInteger(entry, i, out long format))
                throw Corrupt("The TIFF SampleFormat is not readable.");

            // 4 is "undefined data", which readers treat as unsigned integers.
            if (format is 1 or 4)
                continue;
            throw Unsupported(format switch
            {
                2 => "Signed integer TIFF samples are not supported.",
                3 => "Floating point TIFF samples are not supported.",
                _ => $"TIFF sample format {format} is not supported."
            });
        }
    }

    private int ReadColourModel(List<IfdEntry> entries, bool ccitt)
    {
        int colourSamples;
        switch (Photometric)
        {
            case PhotometricWhiteIsZero:
            case PhotometricBlackIsZero:
                Colour = ColourModel.Grey;
                colourSamples = 1;
                break;

            case 2:
                Colour = ColourModel.Rgb;
                colourSamples = 3;
                break;

            case 3:
                Colour = ColourModel.Indexed;
                colourSamples = 1;
                break;

            case 5:
                if (Optional(entries, InkSetTag, 1) != 1)
                    throw Unsupported("Separated TIFF images with inks other than CMYK are not supported.");
                Colour = ColourModel.Cmyk;
                colourSamples = 4;
                break;

            case PhotometricYCbCr:
                if (!SubsamplingIsOne(entries))
                    throw Unsupported("Subsampled YCbCr TIFF images are not supported.");
                Colour = ColourModel.Rgb;
                colourSamples = 3;
                break;

            default:
                throw Unsupported($"TIFF photometric interpretation {Photometric} is not supported.");
        }

        if (SamplesPerPixel < colourSamples)
            throw Corrupt($"The TIFF has {SamplesPerPixel} samples per pixel, fewer than its colour model needs.");

        if (ccitt && (SamplesPerPixel != 1 || BitsPerSample != 1 || Colour != ColourModel.Grey))
            throw Corrupt("CCITT compression is only valid for one-bit black and white images.");

        if (Colour is ColourModel.Rgb or ColourModel.Cmyk && BitsPerSample < 8)
            throw Unsupported($"{Colour} TIFF images at {BitsPerSample} bits per sample are not supported.");
        if (SamplesPerPixel > colourSamples && BitsPerSample < 8)
            throw Unsupported($"TIFF extra samples at {BitsPerSample} bits per sample are not supported.");

        OutputBits = Math.Min(BitsPerSample, 8);
        if (Colour == ColourModel.Indexed)
            Palette = ReadPalette(entries);

        return colourSamples;
    }

    private bool SubsamplingIsOne(List<IfdEntry> entries)
    {
        // TIFF 6.0 makes 2 x 2 the default, so a missing tag means subsampled.
        if (!TryFind(entries, YCbCrSubSamplingTag, out var entry) || entry.Count < 2)
            return false;
        return _reader.TryGetInteger(entry, 0, out long h) && _reader.TryGetInteger(entry, 1, out long v) && h == 1 && v == 1;
    }

    private byte[] ReadPalette(List<IfdEntry> entries)
    {
        if (BitsPerSample > 8)
            throw Unsupported("TIFF palette images deeper than 8 bits are not supported.");
        if (!TryFind(entries, ColorMapTag, out var map))
            throw Corrupt("The TIFF palette image has no ColorMap.");

        int colours = 1 << BitsPerSample;
        if (map.Count != 3L * colours)
            throw Corrupt($"The TIFF ColorMap has {map.Count} values, not the {3 * colours} its depth needs.");

        // The map holds all reds, then all greens, then all blues, 16 bits each.
        var palette = new byte[colours * 3];
        for (int i = 0; i < colours; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                if (!_reader.TryGetInteger(map, c * colours + i, out long value))
                    throw Corrupt("The TIFF ColorMap is not readable.");
                palette[i * 3 + c] = (byte)(value >> 8);
            }
        }

        return palette;
    }

    private void ReadExtraSamples(List<IfdEntry> entries)
    {
        int extras = SamplesPerPixel - ColourSamples;
        if (extras == 0 || !TryFind(entries, ExtraSamplesTag, out var entry))
            return;

        // 1 is associated (premultiplied) alpha, 2 unassociated alpha, 0 unspecified data that
        // is skipped. The first alpha sample wins.
        long count = Math.Min(entry.Count, extras);
        for (int i = 0; i < count; i++)
        {
            if (!_reader.TryGetInteger(entry, i, out long kind))
                throw Corrupt("The TIFF ExtraSamples is not readable.");
            if (kind is 1 or 2)
            {
                AlphaSample = ColourSamples + i;
                AssociatedAlpha = kind == 1;
                break;
            }
        }

        if (AssociatedAlpha && (Colour == ColourModel.Indexed || Photometric == PhotometricYCbCr))
            throw Unsupported("Premultiplied alpha is not supported on palette or YCbCr TIFF images.");
    }

    private int ReadPredictor(List<IfdEntry> entries)
    {
        // libtiff applies a predictor only with the general purpose compressions; with the others
        // the tag has no meaning and is ignored.
        if (Compression is not (CompressionLzw or CompressionDeflate or CompressionDeflateOld))
            return 1;

        long predictor = Optional(entries, PredictorTag, 1);
        return predictor switch
        {
            1 => 1,
            2 when BitsPerSample is 8 or 16 => 2,
            2 => throw Unsupported($"The TIFF horizontal predictor at {BitsPerSample} bits per sample is not supported."),
            3 => throw Unsupported("The TIFF floating point predictor is not supported."),
            _ => throw Corrupt($"The TIFF predictor {predictor} is not valid.")
        };
    }

    private void ReadChunkLayout(List<IfdEntry> entries)
    {
        Tiled = TryFind(entries, TileWidthTag, out _) || TryFind(entries, TileLengthTag, out _) || TryFind(entries, TileOffsetsTag, out _);

        IfdEntry offsets;
        IfdEntry? counts = null;
        if (Tiled)
        {
            long tileWidth = Required(entries, TileWidthTag, "TileWidth");
            long tileLength = Required(entries, TileLengthTag, "TileLength");
            if (tileWidth is <= 0 or > int.MaxValue || tileLength is <= 0 or > int.MaxValue)
                throw Corrupt($"The TIFF tile size {tileWidth} x {tileLength} is not valid.");
            ChunkWidth = (int)tileWidth;
            ChunkHeight = (int)tileLength;
            if (!TryFind(entries, TileOffsetsTag, out offsets))
                throw Corrupt("The tiled TIFF has no readable TileOffsets.");
            if (TryFind(entries, TileByteCountsTag, out var tileCounts))
                counts = tileCounts;
        }
        else
        {
            long rowsPerStrip = Optional(entries, RowsPerStripTag, Height);
            if (rowsPerStrip <= 0)
                throw Corrupt($"The TIFF gives {rowsPerStrip} rows per strip.");
            ChunkWidth = Width;
            ChunkHeight = (int)Math.Min(rowsPerStrip, Height);
            if (!TryFind(entries, StripOffsetsTag, out offsets))
                throw Corrupt("The TIFF has no readable StripOffsets.");
            if (TryFind(entries, StripByteCountsTag, out var stripCounts))
                counts = stripCounts;
        }

        ChunksAcross = (int)(((long)Width + ChunkWidth - 1) / ChunkWidth);
        ChunksDown = (int)(((long)Height + ChunkHeight - 1) / ChunkHeight);
        long chunkCount = (long)ChunksAcross * ChunksDown * Planes;

        if (offsets.Count < chunkCount)
            throw Corrupt($"The TIFF lists {offsets.Count} strip or tile offsets for {chunkCount} strips or tiles.");
        if (counts is { } c && c.Count < chunkCount)
            throw Corrupt($"The TIFF lists {c.Count} strip or tile byte counts for {chunkCount} strips or tiles.");
        if (counts is null && Compression != CompressionNone)
            throw Corrupt("The compressed TIFF has no strip or tile byte counts.");

        Offsets = offsets;
        ByteCounts = counts;
    }

    private Resolution ReadResolution(List<IfdEntry> entries)
    {
        if (!TryFind(entries, XResolutionTag, out var xEntry) || !TryFind(entries, YResolutionTag, out var yEntry) ||
            !_reader.TryGetDouble(xEntry, 0, out double x) || !_reader.TryGetDouble(yEntry, 0, out double y) || x <= 0 || y <= 0)
            return Resolution.Unknown;

        return Optional(entries, ResolutionUnitTag, 2) switch
        {
            1 => new Resolution(x, y, ResolutionUnit.AspectRatio),
            2 => new Resolution(x, y, ResolutionUnit.PixelsPerInch),
            3 => new Resolution(x, y, ResolutionUnit.PixelsPerCentimetre),
            _ => Resolution.Unknown
        };
    }

    private CcittParameters ReadT4Parameters(List<IfdEntry> entries, bool blackIsZero)
    {
        // Bit 0: some lines are two-dimensional. Bit 2: fill bits before each end of line code
        // so it ends on a byte boundary, which PDF calls EncodedByteAlign. T.4 data always has
        // end of line codes.
        long options = Optional(entries, T4OptionsTag, 0);
        int k = (options & 1) != 0 ? Group3TwoDimensionalK : 0;
        return new CcittParameters(k, blackIsZero, EncodedByteAlign: (options & 4) != 0, EndOfLine: true);
    }

    private long Required(List<IfdEntry> entries, ushort tag, string name)
    {
        if (!TryFind(entries, tag, out var entry))
            throw Corrupt($"The TIFF has no readable {name}.");
        if (!_reader.TryGetInteger(entry, 0, out long value))
            throw Corrupt($"The TIFF {name} is not an integer.");
        return value;
    }

    private long Optional(List<IfdEntry> entries, ushort tag, long fallback)
    {
        if (!TryFind(entries, tag, out var entry))
            return fallback;
        if (!_reader.TryGetInteger(entry, 0, out long value))
            throw Corrupt($"The TIFF tag {tag} is not an integer.");
        return value;
    }

    /// <summary>Finds the first entry for a tag; a repeated tag is ignored, as libtiff does.</summary>
    private static bool TryFind(List<IfdEntry> entries, ushort tag, out IfdEntry entry)
    {
        foreach (var candidate in entries)
        {
            if (candidate.Tag == tag)
            {
                entry = candidate;
                return true;
            }
        }

        entry = default;
        return false;
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Tiff, message);

    private static ImagingException Unsupported(string message) => ImagingException.Unsupported(ImageFormat.Tiff, message);
}
