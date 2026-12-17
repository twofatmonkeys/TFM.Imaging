using System.Collections;
using System.Globalization;
using System.Text;
using TFM.Imaging.Internal;
using TFM.Imaging.Exif;
using TFM.Imaging.Tiff;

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
    Gps,

    /// <summary>The interoperability sub-directory: which DCF rules the file follows.</summary>
    Interop,

    /// <summary>
    /// The directory of the embedded thumbnail (IFD1). Its tags describe the thumbnail, not the
    /// image, and reuse the primary directory's numbers and names.
    /// </summary>
    Thumbnail
}

/// <summary>The colour space an EXIF block declares.</summary>
public enum ExifColourSpace
{
    /// <summary>The block does not say.</summary>
    Unknown,

    /// <summary>ColorSpace is 1.</summary>
    Srgb,

    /// <summary>
    /// Adobe RGB: ColorSpace is 2, as some cameras write it, or it is uncalibrated and the
    /// interoperability index is "R03", which is how the DCF specification marks it.
    /// </summary>
    AdobeRgb,

    /// <summary>ColorSpace is 0xFFFF and nothing else says which space it is; a colour profile may.</summary>
    Uncalibrated
}

/// <summary>A fraction as EXIF stores it, exactly: two 32-bit integers, signed or unsigned.</summary>
/// <param name="Numerator">The number above the line.</param>
/// <param name="Denominator">The number below the line. Writers use 0 for "unknown".</param>
public readonly record struct Rational(long Numerator, long Denominator)
{
    /// <summary>The fraction divided out; 0 when the denominator is 0, as EXIF writers mark an unknown value.</summary>
    public double ToDouble() => Denominator == 0 ? 0 : (double)Numerator / Denominator;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
}

/// <summary>Where an image was taken, from the GPS directory.</summary>
/// <param name="Latitude">Signed decimal degrees, south negative.</param>
/// <param name="Longitude">Signed decimal degrees, west negative.</param>
public sealed record GpsData(double Latitude, double Longitude)
{
    /// <summary>Metres above sea level, negative below it.</summary>
    public double? Altitude { get; init; }

    /// <summary>When the position was fixed, which GPS records in UTC.</summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>The receiver's speed in kilometres per hour, whatever unit the file stores.</summary>
    public double? Speed { get; init; }

    /// <summary>The direction the camera faced, in degrees clockwise from north, 0 to 360.</summary>
    public double? ImageDirection { get; init; }

    /// <summary>The horizontal positioning error in metres.</summary>
    public double? HorizontalError { get; init; }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Latitude:0.######}, {Longitude:0.######}") +
        (Altitude is { } altitude ? string.Create(CultureInfo.InvariantCulture, $", {altitude:0.#} m") : "");
}

/// <summary>One EXIF value.</summary>
public sealed class ExifEntry
{
    /// <summary>A value larger than this is not kept: <see cref="Bytes"/> is then empty.</summary>
    internal const int MaxKeptBytes = 1 << 20;

    /// <summary>Values beyond this many in one entry are not converted; no meaningful EXIF field is longer.</summary>
    internal const int MaxNumbers = 1024;

    private static readonly double[] NoNumbers = [];
    private static readonly Rational[] NoRationals = [];

    private readonly byte[] _raw;
    private readonly bool _rawIsWhole;
    private string? _text;
    private double[]? _numbers;
    private Rational[]? _rationals;
    private string? _description;

    // raw holds the value's bytes as stored: all of them when rawIsWhole, otherwise the start of
    // a value too large to keep (its text, or its first MaxNumbers values).
    internal ExifEntry(ushort tag, string name, ExifDirectory directory, TiffFieldType type, int count, bool isArray,
        byte[] raw, bool rawIsWhole, bool isBigEndian, long valueOffset = -1)
    {
        ValueOffset = valueOffset;
        Tag = tag;
        Name = name;
        Directory = directory;
        Type = type;
        Count = count;
        IsArray = isArray;
        IsBigEndian = isBigEndian;
        _raw = raw;
        _rawIsWhole = rawIsWhole;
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
    public string? Text => Type == TiffFieldType.Ascii ? _text ??= DecodeAscii(_raw) : null;

    /// <summary>The values of a numeric entry, rationals divided out; empty for ASCII and undefined bytes.</summary>
    public IReadOnlyList<double> Numbers => _numbers ??= DecodeNumbers();

    /// <summary>
    /// The values of a rational entry exactly as stored, numerator and denominator; empty for
    /// every other type. <see cref="Numbers"/> holds the same values divided out.
    /// </summary>
    public IReadOnlyList<Rational> Rationals => _rationals ??= DecodeRationals();

    /// <summary>
    /// The value's bytes as the file stores them, which is the whole value for undefined and byte
    /// entries such as MakerNote and UserComment. Multi-byte numbers are in the order
    /// <see cref="IsBigEndian"/> says. Empty when the value is over 1 MiB.
    /// </summary>
    public ReadOnlyMemory<byte> Bytes => _rawIsWhole ? _raw : default;

    /// <summary>Whether the block stores multi-byte values most significant byte first.</summary>
    public bool IsBigEndian { get; }

    /// <summary>
    /// The value as a person would read it: "f/2.8", "1/250 sec", "Flash fired", "Rotate 90 CW",
    /// with the value itself for tags that need no interpreting. Worked out on first use.
    /// </summary>
    public string Description => _description ??= ExifDescriptions.Describe(this);

    /// <summary>
    /// Where the value sat in the block it was read from, or -1 for an entry that was not read
    /// from one. A maker note is written back at the same place when it can be, because makers
    /// address data inside it from the start of the block.
    /// </summary>
    internal long ValueOffset { get; }

    /// <summary>The value's bytes when all of them were kept: only such an entry can be written.</summary>
    internal byte[]? WritableBytes => _rawIsWhole ? _raw : null;

    /// <summary>Whether the value is text.</summary>
    public bool IsText => Type == TiffFieldType.Ascii;

    /// <summary>Whether the value is a whole number type.</summary>
    public bool IsInteger => Type is TiffFieldType.Byte or TiffFieldType.SByte or TiffFieldType.Short or
        TiffFieldType.SShort or TiffFieldType.Long or TiffFieldType.SLong or TiffFieldType.Long8 or TiffFieldType.SLong8;

    /// <summary>Whether the value is a fractional number type (rational or floating point).</summary>
    public bool IsReal => Type is TiffFieldType.Rational or TiffFieldType.SRational or TiffFieldType.Float or TiffFieldType.Double;

    public override string ToString() =>
        Name + " = " + (Text ?? string.Join(", ", Numbers.Select(n => n.ToString(CultureInfo.InvariantCulture))));

    private static string DecodeAscii(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end >= 0)
            bytes = bytes[..end];
        return Encoding.Latin1.GetString(bytes);
    }

    private double[] DecodeNumbers()
    {
        if (Type is TiffFieldType.Ascii or TiffFieldType.Undefined)
            return NoNumbers;

        int size = IfdReader.SizeOf(Type);
        var numbers = new double[Math.Min(_raw.Length / size, MaxNumbers)];
        for (int i = 0; i < numbers.Length; i++)
            IfdReader.TryDecodeDouble(_raw.AsSpan(i * size), Type, IsBigEndian, out numbers[i]);
        return numbers.Length == 0 ? NoNumbers : numbers;
    }

    private Rational[] DecodeRationals()
    {
        if (Type is not (TiffFieldType.Rational or TiffFieldType.SRational))
            return NoRationals;

        var rationals = new Rational[Math.Min(_raw.Length / 8, MaxNumbers)];
        for (int i = 0; i < rationals.Length; i++)
        {
            uint numerator = IfdReader.ReadUInt32(_raw.AsSpan(i * 8), IsBigEndian);
            uint denominator = IfdReader.ReadUInt32(_raw.AsSpan(i * 8 + 4), IsBigEndian);
            rationals[i] = Type == TiffFieldType.Rational
                ? new Rational(numerator, denominator)
                : new Rational((int)numerator, (int)denominator);
        }

        return rationals.Length == 0 ? NoRationals : rationals;
    }
}

/// <summary>The EXIF metadata of an image.</summary>
public sealed class ExifData : IReadOnlyList<ExifEntry>
{
    private readonly ExifEntry[] _entries;
    private readonly byte[] _thumbnail;
    private GpsData? _gps;
    private bool _gpsRead;

    internal ExifData(ExifEntry[] entries, byte[]? thumbnail = null, ExifEntry[]? unnamed = null, bool isBigEndian = false,
        bool isFromTiffFile = false)
    {
        _entries = entries;
        _thumbnail = thumbnail ?? [];
        Unnamed = unnamed ?? [];
        IsBigEndian = isBigEndian;
        IsFromTiffFile = isFromTiffFile;
    }

    /// <summary>
    /// Entries for tags this library does not name. They are not listed, but they are kept so
    /// that writing the block back does not lose what other software put there.
    /// </summary>
    internal ExifEntry[] Unnamed { get; }

    /// <summary>Whether the block stores multi-byte values most significant byte first.</summary>
    internal bool IsBigEndian { get; }

    /// <summary>
    /// Whether this was read from a TIFF file's own directory, whose tags also describe how the
    /// file's pixels are stored: those are not metadata, and are left behind when it is written
    /// as an EXIF block.
    /// </summary>
    internal bool IsFromTiffFile { get; }

    public int Count => _entries.Length;

    public ExifEntry this[int index] => _entries[index];

    /// <summary>
    /// The first entry with this name, or <see langword="null"/>. Entries of the
    /// <see cref="ExifDirectory.Thumbnail"/> directory are passed over, since they carry the
    /// primary directory's names for a different image; find those by tag and directory.
    /// </summary>
    public ExifEntry? Find(string name)
    {
        foreach (var entry in _entries)
        {
            if (entry.Directory != ExifDirectory.Thumbnail && string.Equals(entry.Name, name, StringComparison.Ordinal))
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
    /// When the picture was taken (DateTimeOriginal), or <see langword="null"/> when the tag is
    /// missing or not a date. EXIF records the camera's clock: the offset from UTC is the one in
    /// OffsetTimeOriginal when the file has it, and otherwise zero, which then means "unknown",
    /// not UTC. Fractions of a second come from SubsecTimeOriginal.
    /// </summary>
    public DateTimeOffset? DateTimeOriginal => ReadDate(0x9003, ExifDirectory.Exif, 0x9291, 0x9011);

    /// <summary>When the picture was stored as digital data (DateTimeDigitized); see <see cref="DateTimeOriginal"/>.</summary>
    public DateTimeOffset? DateTimeDigitised => ReadDate(0x9004, ExifDirectory.Exif, 0x9292, 0x9012);

    /// <summary>When the file was last changed (the primary directory's DateTime); see <see cref="DateTimeOriginal"/>.</summary>
    public DateTimeOffset? DateTimeModified => ReadDate(0x0132, ExifDirectory.Primary, 0x9290, 0x9010);

    /// <summary>The colour space the block declares, from ColorSpace and the interoperability index.</summary>
    public ExifColourSpace ColourSpace
    {
        get
        {
            var entry = Find(0xA001, ExifDirectory.Exif);
            if (entry is not { Numbers.Count: > 0 })
                return ExifColourSpace.Unknown;

            return entry.Numbers[0] switch
            {
                1 => ExifColourSpace.Srgb,
                2 => ExifColourSpace.AdobeRgb,
                0xFFFF => string.Equals(Find(0x0001, ExifDirectory.Interop)?.Text, "R03", StringComparison.Ordinal)
                    ? ExifColourSpace.AdobeRgb
                    : ExifColourSpace.Uncalibrated,
                _ => ExifColourSpace.Unknown
            };
        }
    }

    /// <summary>
    /// The embedded thumbnail, a small JPEG file of its own, or empty when the block has none.
    /// </summary>
    public ReadOnlyMemory<byte> Thumbnail => _thumbnail;

    /// <summary>
    /// The GPS directory's position and what goes with it, or <see langword="null"/> when there
    /// is no latitude and longitude or they are outside the globe.
    /// </summary>
    public GpsData? Gps
    {
        get
        {
            if (!_gpsRead)
            {
                _gps = ReadGps();
                _gpsRead = true;
            }

            return _gps;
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

    /// <summary>
    /// The entries as an EXIF block: TIFF-structured data without the "Exif\0\0" prefix a JPEG
    /// segment adds, ready for a PNG eXIf or WebP EXIF chunk, or for <see cref="ExifReader.Read(ReadOnlyMemory{byte})"/>.
    /// Entries, thumbnail and byte order are kept; the layout is this library's own. A value that
    /// was too large to keep when the block was read (over 1 MiB) is left out.
    /// </summary>
    public byte[] ToBlock() => ExifWriter.Write(this);

    public IEnumerator<ExifEntry> GetEnumerator() => ((IEnumerable<ExifEntry>)_entries).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _entries.GetEnumerator();

    public override string ToString() => $"{Count} EXIF entries";

    private GpsData? ReadGps()
    {
        if (!TryGetGpsPosition(out double latitude, out double longitude) ||
            !(Math.Abs(latitude) <= 90) || !(Math.Abs(longitude) <= 180))
        {
            return null;
        }

        double? altitude = Number(0x0006);
        if (altitude is not null && Number(0x0005) == 1)
            altitude = -altitude;

        // Speed is stored in the unit GPSSpeedRef names: K kilometres, M miles, N knots per hour.
        double? speed = Number(0x000D);
        if (speed is not null)
        {
            speed *= Find(0x000C, ExifDirectory.Gps)?.Text?.Trim().ToUpperInvariant() switch
            {
                "M" => 1.609344,
                "N" => 1.852,
                _ => 1
            };
        }

        double? direction = Number(0x0011);
        if (direction is < 0 or >= 360.0000001)
            direction = null;

        return new GpsData(latitude, longitude)
        {
            Altitude = altitude,
            Timestamp = ReadGpsTimestamp(),
            Speed = speed,
            ImageDirection = direction,
            HorizontalError = Number(0x001F)
        };

        double? Number(ushort tag) =>
            Find(tag, ExifDirectory.Gps) is { Numbers.Count: > 0 } entry && double.IsFinite(entry.Numbers[0]) ? entry.Numbers[0] : null;
    }

    /// <summary>GPSDateStamp ("YYYY:MM:DD") and GPSTimeStamp (hours, minutes, seconds), which are UTC.</summary>
    private DateTimeOffset? ReadGpsTimestamp()
    {
        var date = Find(0x001D, ExifDirectory.Gps)?.Text;
        var time = Find(0x0007, ExifDirectory.Gps);
        if (date is null || date.Length < 10 || time is not { Numbers.Count: 3 } ||
            !TryDigits(date, 0, 4, out int year) || !TryDigits(date, 5, 2, out int month) || !TryDigits(date, 8, 2, out int day))
        {
            return null;
        }

        double seconds = time.Numbers[0] * 3600 + time.Numbers[1] * 60 + time.Numbers[2];
        if (!(seconds >= 0 && seconds < 86400) || !IsDate(year, month, day))
            return null;

        return new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero).AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
    }

    /// <summary>
    /// An EXIF date, "YYYY:MM:DD HH:MM:SS", with the fraction and the UTC offset from their own
    /// tags in the EXIF directory. Blank and all-zero dates, which cameras without a set clock
    /// write, are not dates.
    /// </summary>
    private DateTimeOffset? ReadDate(ushort tag, ExifDirectory directory, ushort subsecondTag, ushort offsetTag)
    {
        var text = Find(tag, directory)?.Text;
        if (text is null || text.Length < 19 ||
            !TryDigits(text, 0, 4, out int year) || !TryDigits(text, 5, 2, out int month) || !TryDigits(text, 8, 2, out int day) ||
            !TryDigits(text, 11, 2, out int hour) || !TryDigits(text, 14, 2, out int minute) || !TryDigits(text, 17, 2, out int second) ||
            !IsDate(year, month, day) || hour > 23 || minute > 59 || second > 59)
        {
            return null;
        }

        var offset = TimeSpan.Zero;
        var offsetText = Find(offsetTag, ExifDirectory.Exif)?.Text;
        if (offsetText is { Length: >= 6 } && offsetText[0] is '+' or '-' &&
            TryDigits(offsetText, 1, 2, out int offsetHours) && TryDigits(offsetText, 4, 2, out int offsetMinutes) &&
            offsetHours <= 14 && offsetMinutes <= 59)
        {
            offset = new TimeSpan(offsetHours, offsetMinutes, 0);
            if (offsetText[0] == '-')
                offset = -offset;
        }

        long ticks = 0;
        var fraction = Find(subsecondTag, ExifDirectory.Exif)?.Text?.Trim();
        if (!string.IsNullOrEmpty(fraction) && fraction.All(char.IsAsciiDigit))
        {
            // The digits are a decimal fraction of a second: "5" is half a second, "05" a twentieth.
            var digits = fraction.Length > 7 ? fraction[..7] : fraction.PadRight(7, '0');
            ticks = long.Parse(digits, CultureInfo.InvariantCulture);
        }

        return MetadataDates.Create(new DateTime(year, month, day, hour, minute, second).AddTicks(ticks), offset);
    }

    private static bool IsDate(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);

    private static bool TryDigits(string text, int start, int length, out int value)
    {
        value = 0;
        if (start + length > text.Length)
            return false;

        for (int i = start; i < start + length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
                return false;
            value = value * 10 + (text[i] - '0');
        }

        return true;
    }
}
