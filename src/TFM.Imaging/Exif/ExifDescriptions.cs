using System.Globalization;
using System.Text;

namespace TFM.Imaging.Exif;

/// <summary>
/// Turns an EXIF value into what a person would read: the meaning of a code ("Flash fired"), a
/// number with its unit ("f/2.8", "1/250 sec"), text that the file stores as bytes. The meanings
/// are those of the EXIF 3.0 and TIFF 6.0 specifications. A tag with nothing to interpret gives
/// its value as it is.
/// </summary>
internal static class ExifDescriptions
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Describe(ExifEntry entry)
    {
        string? described = entry.Directory switch
        {
            ExifDirectory.Gps => DescribeGps(entry),
            ExifDirectory.Interop => DescribeInterop(entry),
            _ => DescribeGeneral(entry)
        };

        return described ?? Plain(entry);
    }

    /// <summary>The value with no interpretation: text, numbers separated by commas, or a byte count.</summary>
    private static string Plain(ExifEntry entry)
    {
        if (entry.Text is { } text)
            return text.Trim();
        if (entry.Type == TiffFieldType.Undefined)
            return $"({entry.Count} bytes)";

        var numbers = entry.Numbers;
        if (numbers.Count == 1)
            return Number(numbers[0]);

        var builder = new StringBuilder();
        for (int i = 0; i < numbers.Count; i++)
        {
            if (i > 0)
                builder.Append(", ");
            builder.Append(Number(numbers[i]));
        }

        if (entry.Count > numbers.Count)
            builder.Append(", ...");
        return builder.ToString();
    }

    private static string? DescribeGeneral(ExifEntry entry)
    {
        double? first = entry.Numbers.Count > 0 ? entry.Numbers[0] : null;
        int code = first is { } f && f >= 0 && f <= int.MaxValue && f % 1 == 0 ? (int)f : -1;

        switch (entry.Tag)
        {
            case 0x0103: // Compression
                return code switch
                {
                    1 => "Uncompressed",
                    2 => "CCITT modified Huffman",
                    3 => "CCITT Group 3",
                    4 => "CCITT Group 4",
                    5 => "LZW",
                    6 => "JPEG (old style)",
                    7 => "JPEG",
                    8 or 32946 => "Deflate",
                    32773 => "PackBits",
                    _ => null
                };
            case 0x0106: // PhotometricInterpretation
                return code switch
                {
                    0 => "White is zero",
                    1 => "Black is zero",
                    2 => "RGB",
                    3 => "Palette",
                    4 => "Transparency mask",
                    5 => "CMYK",
                    6 => "YCbCr",
                    8 => "CIELab",
                    _ => null
                };
            case 0x0112: // Orientation
                return code switch
                {
                    1 => "Upright",
                    2 => "Mirrored left to right",
                    3 => "Rotated 180",
                    4 => "Mirrored top to bottom",
                    5 => "Mirrored left to right and rotated 270 CW",
                    6 => "Rotate 90 CW",
                    7 => "Mirrored left to right and rotated 90 CW",
                    8 => "Rotate 270 CW",
                    _ => null
                };
            case 0x011C: // PlanarConfiguration
                return code switch { 1 => "Chunky", 2 => "Planar", _ => null };
            case 0x0128: // ResolutionUnit
            case 0xA210: // FocalPlaneResolutionUnit
                return code switch { 1 => "None", 2 => "Inch", 3 => "Centimetre", _ => null };
            case 0x0213: // YCbCrPositioning
                return code switch { 1 => "Centred", 2 => "Co-sited", _ => null };
            case 0x829A: // ExposureTime
                return first is > 0 ? Duration(first.Value) : null;
            case 0x829D: // FNumber
                return first is > 0 ? "f/" + Number(first.Value) : null;
            case 0x8822: // ExposureProgram
                return code switch
                {
                    0 => "Not defined",
                    1 => "Manual",
                    2 => "Normal program",
                    3 => "Aperture priority",
                    4 => "Shutter priority",
                    5 => "Creative program",
                    6 => "Action program",
                    7 => "Portrait mode",
                    8 => "Landscape mode",
                    _ => null
                };
            case 0x8830: // SensitivityType
                return code switch
                {
                    0 => "Unknown",
                    1 => "Standard output sensitivity",
                    2 => "Recommended exposure index",
                    3 => "ISO speed",
                    4 => "Standard output sensitivity and recommended exposure index",
                    5 => "Standard output sensitivity and ISO speed",
                    6 => "Recommended exposure index and ISO speed",
                    7 => "Standard output sensitivity, recommended exposure index and ISO speed",
                    _ => null
                };
            case 0x9000: // ExifVersion
            case 0xA000: // FlashpixVersion
                return Version(entry.Bytes.Span);
            case 0x9101: // ComponentsConfiguration
                return Components(entry.Bytes.Span);
            case 0x9201: // ShutterSpeedValue, APEX: time is 2 to the power of minus the value
                return first is { } tv && Math.Abs(tv) < 64 ? Duration(Math.Pow(2, -tv)) : null;
            case 0x9202: // ApertureValue, APEX: f-number is the square root of 2 to the power of the value
            case 0x9205: // MaxApertureValue
                return first is { } av && Math.Abs(av) < 64 ? "f/" + Math.Round(Math.Pow(2, av / 2), 1).ToString("0.#", Invariant) : null;
            case 0x9204: // ExposureBiasValue
                return first is { } bias ? (bias > 0 ? "+" : "") + Number(bias) + " EV" : null;
            case 0x9206: // SubjectDistance
                if (entry.Rationals.Count > 0 && entry.Rationals[0].Numerator == uint.MaxValue)
                    return "Infinity";
                return first switch { null => null, 0 => "Unknown", _ => Number(first.Value) + " m" };
            case 0x9207: // MeteringMode
                return code switch
                {
                    0 => "Unknown",
                    1 => "Average",
                    2 => "Centre weighted average",
                    3 => "Spot",
                    4 => "Multi-spot",
                    5 => "Pattern",
                    6 => "Partial",
                    255 => "Other",
                    _ => null
                };
            case 0x9208: // LightSource
                return code switch
                {
                    0 => "Unknown",
                    1 => "Daylight",
                    2 => "Fluorescent",
                    3 => "Tungsten",
                    4 => "Flash",
                    9 => "Fine weather",
                    10 => "Cloudy",
                    11 => "Shade",
                    12 => "Daylight fluorescent",
                    13 => "Day white fluorescent",
                    14 => "Cool white fluorescent",
                    15 => "White fluorescent",
                    16 => "Warm white fluorescent",
                    17 => "Standard light A",
                    18 => "Standard light B",
                    19 => "Standard light C",
                    20 => "D55",
                    21 => "D65",
                    22 => "D75",
                    23 => "D50",
                    24 => "ISO studio tungsten",
                    255 => "Other",
                    _ => null
                };
            case 0x9209: // Flash
                return code >= 0 ? Flash(code) : null;
            case 0x920A: // FocalLength
            case 0xA405: // FocalLengthIn35mmFilm
                return first switch { null => null, 0 => "Unknown", _ => Number(first.Value) + " mm" };
            case 0x9286: // UserComment
                return CharacterCoded(entry);
            case >= 0x9C9B and <= 0x9C9F: // XPTitle, XPComment, XPAuthor, XPKeywords, XPSubject
                return Utf16(entry.Bytes.Span, bigEndian: false);
            case 0x927C: // MakerNote
                return $"({entry.Count} bytes)";
            case 0xA001: // ColorSpace
                return code switch { 1 => "sRGB", 2 => "Adobe RGB", 0xFFFF => "Uncalibrated", _ => null };
            case 0xA217: // SensingMethod
                return code switch
                {
                    1 => "Not defined",
                    2 => "One-chip colour area sensor",
                    3 => "Two-chip colour area sensor",
                    4 => "Three-chip colour area sensor",
                    5 => "Colour sequential area sensor",
                    7 => "Trilinear sensor",
                    8 => "Colour sequential linear sensor",
                    _ => null
                };
            case 0xA300: // FileSource
                return SingleByte(entry) switch
                {
                    1 => "Film scanner",
                    2 => "Reflection print scanner",
                    3 => "Digital still camera",
                    _ => null
                };
            case 0xA301: // SceneType
                return SingleByte(entry) == 1 ? "Directly photographed" : null;
            case 0xA401: // CustomRendered
                return code switch { 0 => "Normal process", 1 => "Custom process", _ => null };
            case 0xA402: // ExposureMode
                return code switch { 0 => "Auto exposure", 1 => "Manual exposure", 2 => "Auto bracket", _ => null };
            case 0xA403: // WhiteBalance
                return code switch { 0 => "Auto white balance", 1 => "Manual white balance", _ => null };
            case 0xA404: // DigitalZoomRatio
                return first switch { null => null, 0 => "Not used", _ => Number(first.Value) + "x" };
            case 0xA406: // SceneCaptureType
                return code switch { 0 => "Standard", 1 => "Landscape", 2 => "Portrait", 3 => "Night scene", _ => null };
            case 0xA407: // GainControl
                return code switch
                {
                    0 => "None",
                    1 => "Low gain up",
                    2 => "High gain up",
                    3 => "Low gain down",
                    4 => "High gain down",
                    _ => null
                };
            case 0xA408: // Contrast
            case 0xA40A: // Sharpness
                return code switch { 0 => "Normal", 1 => "Soft", 2 => "Hard", _ => null };
            case 0xA409: // Saturation
                return code switch { 0 => "Normal", 1 => "Low saturation", 2 => "High saturation", _ => null };
            case 0xA40C: // SubjectDistanceRange
                return code switch { 0 => "Unknown", 1 => "Macro", 2 => "Close view", 3 => "Distant view", _ => null };
            case 0xA432: // LensSpecification
                return LensSpecification(entry.Numbers);
            default:
                return null;
        }
    }

    private static string? DescribeGps(ExifEntry entry)
    {
        string? text = entry.Text?.Trim().ToUpperInvariant();
        var numbers = entry.Numbers;

        switch (entry.Tag)
        {
            case 0x0000: // GPSVersionID
                return numbers.Count == 4 ? string.Join(".", numbers.Select(n => Number(n))) : null;
            case 0x0001: // GPSLatitudeRef
            case 0x0013: // GPSDestLatitudeRef
                return text switch { "N" => "North", "S" => "South", _ => null };
            case 0x0003: // GPSLongitudeRef
            case 0x0015: // GPSDestLongitudeRef
                return text switch { "E" => "East", "W" => "West", _ => null };
            case 0x0002: // GPSLatitude
            case 0x0004: // GPSLongitude
            case 0x0014: // GPSDestLatitude
            case 0x0016: // GPSDestLongitude
                return numbers.Count == 3
                    ? string.Create(Invariant, $"{Number(numbers[0])}\u00B0 {Number(numbers[1])}' {numbers[2]:0.##}\"")
                    : null;
            case 0x0005: // GPSAltitudeRef
                return numbers.Count > 0 ? numbers[0] switch { 0 => "Above sea level", 1 => "Below sea level", _ => null } : null;
            case 0x0006: // GPSAltitude
            case 0x001F: // GPSHPositioningError
                return numbers.Count > 0 ? Number(numbers[0]) + " m" : null;
            case 0x0007: // GPSTimeStamp
                return numbers.Count == 3
                    ? string.Create(Invariant, $"{numbers[0]:00}:{numbers[1]:00}:{numbers[2]:00.###} UTC")
                    : null;
            case 0x0009: // GPSStatus
                return text switch { "A" => "Measurement in progress", "V" => "Measurement interrupted", _ => null };
            case 0x000A: // GPSMeasureMode
                return text switch { "2" => "2-dimensional", "3" => "3-dimensional", _ => null };
            case 0x000C: // GPSSpeedRef
                return text switch { "K" => "Kilometres per hour", "M" => "Miles per hour", "N" => "Knots", _ => null };
            case 0x000E: // GPSTrackRef
            case 0x0010: // GPSImgDirectionRef
            case 0x0017: // GPSDestBearingRef
                return text switch { "T" => "True north", "M" => "Magnetic north", _ => null };
            case 0x000F: // GPSTrack
            case 0x0011: // GPSImgDirection
            case 0x0018: // GPSDestBearing
                return numbers.Count > 0 ? Number(numbers[0]) + "\u00B0" : null;
            case 0x0019: // GPSDestDistanceRef
                return text switch { "K" => "Kilometres", "M" => "Miles", "N" => "Nautical miles", _ => null };
            case 0x001B: // GPSProcessingMethod
            case 0x001C: // GPSAreaInformation
                return CharacterCoded(entry);
            case 0x001E: // GPSDifferential
                return numbers.Count > 0 ? numbers[0] switch { 0 => "No correction", 1 => "Differential correction", _ => null } : null;
            default:
                return null;
        }
    }

    private static string? DescribeInterop(ExifEntry entry) => entry.Tag switch
    {
        0x0001 => entry.Text?.Trim() switch
        {
            "R98" => "R98 (DCF basic file, sRGB)",
            "R03" => "R03 (DCF option file, Adobe RGB)",
            "THM" => "THM (DCF thumbnail file)",
            _ => null
        },
        0x0002 => Version(entry.Bytes.Span),
        _ => null
    };

    private static string Number(double value) => Math.Round(value, 4).ToString("0.####", Invariant);

    /// <summary>A time in seconds as photographers write it: a fraction under a second, decimals above.</summary>
    private static string Duration(double seconds)
    {
        if (!(seconds > 0) || double.IsInfinity(seconds))
            return Number(seconds) + " sec";
        if (seconds >= 0.3)
            return Math.Round(seconds, 1).ToString("0.#", Invariant) + " sec";
        return "1/" + Math.Round(1 / seconds).ToString("0", Invariant) + " sec";
    }

    /// <summary>Four ASCII digits, "0232", as "2.32"; a trailing zero is dropped as "0230" is 2.3.</summary>
    private static string? Version(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 4)
            return null;
        foreach (byte b in bytes)
        {
            if (b is < (byte)'0' or > (byte)'9')
                return null;
        }

        int major = (bytes[0] - '0') * 10 + (bytes[1] - '0');
        string minor = bytes[3] == '0' ? ((char)bytes[2]).ToString() : $"{(char)bytes[2]}{(char)bytes[3]}";
        return $"{major}.{minor}";
    }

    private static string? Components(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 4)
            return null;

        var builder = new StringBuilder();
        foreach (byte b in bytes)
        {
            switch (b)
            {
                case 0: break;
                case 1: builder.Append('Y'); break;
                case 2: builder.Append("Cb"); break;
                case 3: builder.Append("Cr"); break;
                case 4: builder.Append('R'); break;
                case 5: builder.Append('G'); break;
                case 6: builder.Append('B'); break;
                default: return null;
            }
        }

        return builder.ToString();
    }

    /// <summary>The Flash tag's bits: fired, strobe return, mode, whether a flash exists, red-eye reduction.</summary>
    private static string Flash(int value)
    {
        if ((value & 0x20) != 0)
            return "No flash function";

        var builder = new StringBuilder((value & 0x01) != 0 ? "Flash fired" : "Flash did not fire");
        switch ((value >> 3) & 3)
        {
            case 1: builder.Append(", compulsory"); break;
            case 2: builder.Append(", suppressed"); break;
            case 3: builder.Append(", auto"); break;
        }

        switch ((value >> 1) & 3)
        {
            case 2: builder.Append(", return not detected"); break;
            case 3: builder.Append(", return detected"); break;
        }

        if ((value & 0x40) != 0)
            builder.Append(", red-eye reduction");
        return builder.ToString();
    }

    /// <summary>Minimum and maximum focal length, then the widest aperture at each: "24-70 mm f/2.8".</summary>
    private static string? LensSpecification(IReadOnlyList<double> numbers)
    {
        if (numbers.Count != 4 || !(numbers[0] > 0))
            return null;

        string focal = numbers[1] > numbers[0] ? $"{Number(numbers[0])}-{Number(numbers[1])} mm" : $"{Number(numbers[0])} mm";
        if (!(numbers[2] > 0))
            return focal;

        string aperture = numbers[3] > numbers[2] ? $"f/{Number(numbers[2])}-{Number(numbers[3])}" : $"f/{Number(numbers[2])}";
        return focal + " " + aperture;
    }

    private static int SingleByte(ExifEntry entry) => entry.Bytes.Length >= 1 ? entry.Bytes.Span[0] : -1;

    /// <summary>
    /// Text behind an eight byte character code, as UserComment and two GPS tags store it:
    /// "ASCII", "UNICODE" (UTF-16 in the block's byte order) or "JIS". An undefined code is read
    /// as ASCII when its bytes are printable.
    /// </summary>
    private static string? CharacterCoded(ExifEntry entry)
    {
        var bytes = entry.Bytes.Span;
        if (bytes.Length < 8)
            return null;

        var code = bytes[..8];
        var body = bytes[8..];
        if (code.SequenceEqual("UNICODE\0"u8))
            return Utf16(body, entry.IsBigEndian);
        if (code.SequenceEqual("JIS\0\0\0\0\0"u8))
            return null;

        int end = body.IndexOf((byte)0);
        if (end >= 0)
            body = body[..end];
        foreach (byte b in body)
        {
            if (b is < 0x20 or > 0x7E)
                return null;
        }

        return Encoding.ASCII.GetString(body).Trim();
    }

    private static string? Utf16(ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        if (bytes.Length < 2)
            return bytes.IsEmpty ? null : string.Empty;

        var encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
        string text = encoding.GetString(bytes[..(bytes.Length & ~1)]);
        int end = text.IndexOf('\0');
        return (end >= 0 ? text[..end] : text).Trim();
    }
}
