using System.Collections;
using System.Globalization;

namespace TFM.Imaging;

/// <summary>The value types a TIFF or EXIF directory entry can hold, numbered as in the specification.</summary>
public enum TiffFieldType : ushort
{
    Byte = 1,
    Ascii = 2,
    Short = 3,
    Long = 4,
    Rational = 5,
    SByte = 6,
    Undefined = 7,
    SShort = 8,
    SLong = 9,
    SRational = 10,
    Float = 11,
    Double = 12,
    Ifd = 13,
    Long8 = 16,
    SLong8 = 17,
    Ifd8 = 18
}

/// <summary>Which EXIF directory an entry came from.</summary>
public enum ExifDirectory
{
    /// <summary>The primary image directory (IFD0): camera make, model, orientation, resolution.</summary>
    Primary,

    /// <summary>The EXIF sub-directory: exposure, aperture, dates, lens.</summary>
    Exif,

    /// <summary>The GPS sub-directory.</summary>
    Gps
}

/// <summary>One EXIF value.</summary>
public sealed class ExifEntry
{
    private static readonly double[] NoNumbers = [];

    internal ExifEntry(ushort tag, string name, ExifDirectory directory, TiffFieldType type, int count, bool isArray,
        string? text, double[]? numbers)
    {
        Tag = tag;
        Name = name;
        Directory = directory;
        Type = type;
        Count = count;
        IsArray = isArray;
        Text = text;
        Numbers = numbers ?? NoNumbers;
    }

    /// <summary>The tag number.</summary>
    public ushort Tag { get; }

    /// <summary>The tag name, for example "Make" or "GPSLatitude".</summary>
    public string Name { get; }

    /// <summary>The directory the entry came from.</summary>
    public ExifDirectory Directory { get; }

    /// <summary>The type the file stores the value as.</summary>
    public TiffFieldType Type { get; }

    /// <summary>How many values the file stores (for ASCII, the length including any NUL).</summary>
    public int Count { get; }

    /// <summary>
    /// Whether the tag is defined as a list of values (for example GPSLatitude's degrees, minutes
    /// and seconds), as opposed to a single value. Fixed per tag, not per file.
    /// </summary>
    public bool IsArray { get; }

    /// <summary>The value of an ASCII entry; <see langword="null"/> for other types.</summary>
    public string? Text { get; }

    /// <summary>The values of a numeric entry, rationals divided out; empty for ASCII and undefined bytes.</summary>
    public IReadOnlyList<double> Numbers { get; }

    /// <summary>Whether the value is text.</summary>
    public bool IsText => Type == TiffFieldType.Ascii;

    /// <summary>Whether the value is a whole number type.</summary>
    public bool IsInteger => Type is TiffFieldType.Byte or TiffFieldType.SByte or TiffFieldType.Short or
        TiffFieldType.SShort or TiffFieldType.Long or TiffFieldType.SLong or TiffFieldType.Long8 or TiffFieldType.SLong8;

    /// <summary>Whether the value is a fractional number type (rational or floating point).</summary>
    public bool IsReal => Type is TiffFieldType.Rational or TiffFieldType.SRational or TiffFieldType.Float or TiffFieldType.Double;

    public override string ToString() =>
        Name + " = " + (Text ?? string.Join(", ", Numbers.Select(n => n.ToString(CultureInfo.InvariantCulture))));
}

/// <summary>The EXIF metadata of an image.</summary>
public sealed class ExifData : IReadOnlyList<ExifEntry>
{
    private readonly ExifEntry[] _entries;

    internal ExifData(ExifEntry[] entries) => _entries = entries;

    public int Count => _entries.Length;

    public ExifEntry this[int index] => _entries[index];

    /// <summary>The first entry with this name, or <see langword="null"/>.</summary>
    public ExifEntry? Find(string name)
    {
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.Name, name, StringComparison.Ordinal))
                return entry;
        }

        return null;
    }

    /// <summary>The first entry with this tag number in a directory, or <see langword="null"/>.</summary>
    public ExifEntry? Find(ushort tag, ExifDirectory directory)
    {
        foreach (var entry in _entries)
        {
            if (entry.Tag == tag && entry.Directory == directory)
                return entry;
        }

        return null;
    }

    /// <summary>
    /// The primary directory's Orientation: how the stored pixels must be turned to show upright.
    /// <see cref="ImageOrientation.TopLeft"/> when the tag is missing or holds a value outside 1 to 8.
    /// </summary>
    public ImageOrientation Orientation
    {
        get
        {
            var entry = Find(0x0112, ExifDirectory.Primary);
            return entry is { Numbers.Count: > 0 } && entry.Numbers[0] is >= 1 and <= 8 && entry.Numbers[0] % 1 == 0
                ? (ImageOrientation)(int)entry.Numbers[0]
                : ImageOrientation.TopLeft;
        }
    }

    /// <summary>
    /// The resolution the primary directory declares (XResolution, YResolution and
    /// ResolutionUnit, which defaults to inches as the specification says). Returns
    /// <see langword="false"/> when either resolution is missing or not positive.
    /// </summary>
    public bool TryGetResolution(out Resolution resolution)
    {
        resolution = Resolution.Unknown;
        var x = Find(0x011A, ExifDirectory.Primary);
        var y = Find(0x011B, ExifDirectory.Primary);
        if (x is null || y is null || x.Numbers.Count == 0 || y.Numbers.Count == 0 || x.Numbers[0] <= 0 || y.Numbers[0] <= 0)
            return false;

        var unitEntry = Find(0x0128, ExifDirectory.Primary);
        double unit = unitEntry is { Numbers.Count: > 0 } ? unitEntry.Numbers[0] : 2;
        var resolutionUnit = unit switch
        {
            3 => ResolutionUnit.PixelsPerCentimetre,
            1 => ResolutionUnit.AspectRatio,
            _ => ResolutionUnit.PixelsPerInch
        };

        resolution = new Resolution(x.Numbers[0], y.Numbers[0], resolutionUnit);
        return true;
    }

    /// <summary>
    /// The GPS position as signed decimal degrees (south and west negative), combining each
    /// degrees, minutes and seconds triple with its hemisphere reference.
    /// </summary>
    public bool TryGetGpsPosition(out double latitude, out double longitude)
    {
        bool hasLatitude = TryGetCoordinate("GPSLatitude", "GPSLatitudeRef", "S", out latitude);
        bool hasLongitude = TryGetCoordinate("GPSLongitude", "GPSLongitudeRef", "W", out longitude);
        return hasLatitude && hasLongitude;
    }

    /// <summary>
    /// One GPS coordinate as signed decimal degrees, from its degrees, minutes and seconds triple
    /// and its hemisphere reference.
    /// </summary>
    public bool TryGetCoordinate(string valueName, string referenceName, string negativeReference, out double degrees)
    {
        degrees = 0;
        var value = Find(valueName);
        if (value is null || value.Numbers.Count != 3)
            return false;

        degrees = value.Numbers[0] + value.Numbers[1] / 60.0 + value.Numbers[2] / 3600.0;
        if (string.Equals(Find(referenceName)?.Text?.Trim(), negativeReference, StringComparison.OrdinalIgnoreCase))
            degrees = -degrees;
        return true;
    }

    public IEnumerator<ExifEntry> GetEnumerator() => ((IEnumerable<ExifEntry>)_entries).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _entries.GetEnumerator();

    public override string ToString() => $"{Count} EXIF entries";
}
