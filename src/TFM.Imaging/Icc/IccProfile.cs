using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using TFM.Imaging.Icc;

namespace TFM.Imaging;

/// <summary>What kind of device or transform an ICC profile describes (the header's profile class).</summary>
public enum IccProfileClass
{
    /// <summary>A class this library does not name.</summary>
    Unknown,

    /// <summary>A scanner or camera ('scnr').</summary>
    Input,

    /// <summary>A display, which is also what working spaces such as sRGB are ('mntr').</summary>
    Display,

    /// <summary>A printer or press ('prtr').</summary>
    Output,

    /// <summary>A fixed link between two devices ('link').</summary>
    DeviceLink,

    /// <summary>A conversion between colour spaces ('spac').</summary>
    ColourSpace,

    /// <summary>An effect within the connection space ('abst').</summary>
    Abstract,

    /// <summary>A list of named colours ('nmcl').</summary>
    NamedColour
}

/// <summary>A colour space as an ICC profile header names it.</summary>
public enum IccColourSpace
{
    /// <summary>A space this library does not name, such as the 2 to 15 colour device spaces.</summary>
    Unknown,
    Xyz,
    Lab,
    Luv,
    YCbCr,
    Yxy,
    Rgb,
    Grey,
    Hsv,
    Hls,
    Cmyk,
    Cmy
}

/// <summary>How colours outside the destination's range are to be handled (the header's rendering intent).</summary>
public enum IccRenderingIntent
{
    Perceptual = 0,
    RelativeColorimetric = 1,
    Saturation = 2,
    AbsoluteColorimetric = 3
}

/// <summary>The common RGB working spaces a profile can be recognised as.</summary>
public enum IccWellKnownProfile
{
    /// <summary>None of the spaces below, or not an RGB profile with colorants.</summary>
    None,
    Srgb,
    DisplayP3,
    AdobeRgb,
    ProPhotoRgb,
    Rec2020
}

/// <summary>One entry of a profile's tag table.</summary>
/// <param name="Signature">The tag's four characters, for example "desc" or "rXYZ".</param>
/// <param name="Offset">Where its data starts in the profile.</param>
/// <param name="Length">How long its data is.</param>
public readonly record struct IccTag(string Signature, int Offset, int Length);

/// <summary>
/// An ICC colour profile: what the colour numbers of an image mean. This library reads what a
/// profile says about itself and carries its bytes from one file to another; it does not convert
/// pixels between colour spaces.
/// </summary>
public sealed class IccProfile
{
    private const int HeaderSize = 128;

    /// <summary>More tags than any real profile has; a bigger count means a damaged one.</summary>
    private const int MaxTags = 1024;

    private readonly byte[] _data;
    private readonly IccTag[] _tags;
    private string? _description;
    private bool _descriptionRead;
    private string? _copyright;
    private bool _copyrightRead;
    private IccWellKnownProfile? _wellKnown;

    private IccProfile(byte[] data, IccTag[] tags)
    {
        _data = data;
        _tags = tags;
    }

    /// <summary>
    /// Reads a profile, copying its bytes. Returns <see langword="false"/> when the data is not a
    /// profile: too short, without the "acsp" signature, or with a size the data does not hold.
    /// A tag that points outside the profile is left out of <see cref="Tags"/> instead.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IccProfile? profile)
    {
        profile = null;
        if (!TryMeasure(data, out int size))
            return false;

        profile = Create(data[..size].ToArray());
        return true;
    }

    /// <summary>As <see cref="TryParse"/>, taking over an array nothing else holds instead of copying it.</summary>
    internal static IccProfile? FromOwned(byte[] data)
    {
        if (!TryMeasure(data, out int size))
            return null;

        return Create(size == data.Length ? data : data[..size]);
    }

    /// <summary>The whole profile, as it is embedded in a file.</summary>
    public ReadOnlyMemory<byte> Data => _data;

    /// <summary>The profile format version, for example 2.4.0 or 4.3.0.</summary>
    public Version Version => new(_data[8], _data[9] >> 4, _data[9] & 0x0F);

    /// <summary>What the profile describes.</summary>
    public IccProfileClass Class => Signature(12) switch
    {
        "scnr" => IccProfileClass.Input,
        "mntr" => IccProfileClass.Display,
        "prtr" => IccProfileClass.Output,
        "link" => IccProfileClass.DeviceLink,
        "spac" => IccProfileClass.ColourSpace,
        "abst" => IccProfileClass.Abstract,
        "nmcl" => IccProfileClass.NamedColour,
        _ => IccProfileClass.Unknown
    };

    /// <summary>The colour space of the image data the profile applies to.</summary>
    public IccColourSpace ColourSpace => SpaceOf(Signature(16));

    /// <summary>The space the profile connects to: <see cref="IccColourSpace.Xyz"/> or <see cref="IccColourSpace.Lab"/>.</summary>
    public IccColourSpace ConnectionSpace => SpaceOf(Signature(20));

    /// <summary>
    /// How many components a pixel has in <see cref="ColourSpace"/>: 1 for grey, 3 for RGB, 4 for
    /// CMYK, and 0 when the space is not one this library names.
    /// </summary>
    public int ComponentCount => ColourSpace switch
    {
        IccColourSpace.Grey => 1,
        IccColourSpace.Cmyk => 4,
        IccColourSpace.Unknown => 0,
        _ => 3
    };

    /// <summary>The intent the profile asks for by default.</summary>
    public IccRenderingIntent RenderingIntent => (IccRenderingIntent)(BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(64)) & 3);

    /// <summary>When the profile was made (UTC), or <see langword="null"/> when the header's date is not one.</summary>
    public DateTime? Created
    {
        get
        {
            var d = _data.AsSpan(24, 12);
            int year = BinaryPrimitives.ReadUInt16BigEndian(d), month = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
            int day = BinaryPrimitives.ReadUInt16BigEndian(d[4..]), hour = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
            int minute = BinaryPrimitives.ReadUInt16BigEndian(d[8..]), second = BinaryPrimitives.ReadUInt16BigEndian(d[10..]);
            if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) ||
                hour > 23 || minute > 59 || second > 59)
            {
                return null;
            }

            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// The profile ID, an MD5 digest of the profile that version 4 writers may store; all zero
    /// when it was not computed.
    /// </summary>
    public ReadOnlyMemory<byte> ProfileId => _data.AsMemory(84, 16);

    /// <summary>The tags whose data lies inside the profile, in table order.</summary>
    public IReadOnlyList<IccTag> Tags => _tags;

    /// <summary>
    /// The profile's name for itself ("sRGB IEC61966-2.1", "Display P3"), from its description
    /// tag: English when the profile has several languages. <see langword="null"/> without one.
    /// </summary>
    public string? Description
    {
        get
        {
            if (!_descriptionRead)
            {
                _description = TryGetTagData("desc", out var tag) ? IccText.Read(tag.Span) : null;
                _descriptionRead = true;
            }

            return _description;
        }
    }

    /// <summary>The profile's copyright text, or <see langword="null"/> without one.</summary>
    public string? Copyright
    {
        get
        {
            if (!_copyrightRead)
            {
                _copyright = TryGetTagData("cprt", out var tag) ? IccText.Read(tag.Span) : null;
                _copyrightRead = true;
            }

            return _copyright;
        }
    }

    /// <summary>
    /// Which common RGB working space this is, judged by what the profile does, not by what it
    /// calls itself: its three colorants must be that space's primaries (as adapted to the
    /// connection space's D50 white) and its tone curve must not be linear.
    /// </summary>
    public IccWellKnownProfile WellKnown => _wellKnown ??= IccColorants.Recognise(this);

    /// <summary>The data of the first tag with this signature.</summary>
    public bool TryGetTagData(string signature, out ReadOnlyMemory<byte> data)
    {
        foreach (var tag in _tags)
        {
            if (string.Equals(tag.Signature, signature, StringComparison.Ordinal))
            {
                data = _data.AsMemory(tag.Offset, tag.Length);
                return true;
            }
        }

        data = default;
        return false;
    }

    public override string ToString() =>
        $"{Description ?? "ICC profile"} ({ColourSpace}, {Class}, v{Version.Major}.{Version.Minor}, {_data.Length:N0} bytes)";

    /// <summary>Checks the header and gives the profile's own size, which may be less than the data.</summary>
    private static bool TryMeasure(ReadOnlySpan<byte> data, out int size)
    {
        size = 0;
        if (data.Length < HeaderSize + 4 || !data.Slice(36, 4).SequenceEqual("acsp"u8))
            return false;

        uint declared = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (declared < HeaderSize + 4 || declared > (uint)data.Length)
            return false;

        size = (int)declared;
        return true;
    }

    private static IccProfile Create(byte[] data)
    {
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(HeaderSize));
        int fits = (data.Length - HeaderSize - 4) / 12;
        int tagCount = (int)Math.Min(count, (uint)Math.Min(fits, MaxTags));

        var tags = new List<IccTag>(tagCount);
        for (int i = 0; i < tagCount; i++)
        {
            var entry = data.AsSpan(HeaderSize + 4 + i * 12, 12);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (offset > (uint)data.Length || length > (uint)data.Length - offset)
                continue;

            tags.Add(new IccTag(SignatureText(entry), (int)offset, (int)length));
        }

        return new IccProfile(data, [.. tags]);
    }

    private string Signature(int at) => SignatureText(_data.AsSpan(at, 4));

    private static string SignatureText(ReadOnlySpan<byte> four) => Encoding.Latin1.GetString(four[..4]);

    private static IccColourSpace SpaceOf(string signature) => signature switch
    {
        "XYZ " => IccColourSpace.Xyz,
        "Lab " => IccColourSpace.Lab,
        "Luv " => IccColourSpace.Luv,
        "YCbr" => IccColourSpace.YCbCr,
        "Yxy " => IccColourSpace.Yxy,
        "RGB " => IccColourSpace.Rgb,
        "GRAY" => IccColourSpace.Grey,
        "HSV " => IccColourSpace.Hsv,
        "HLS " => IccColourSpace.Hls,
        "CMYK" => IccColourSpace.Cmyk,
        "CMY " => IccColourSpace.Cmy,
        _ => IccColourSpace.Unknown
    };
}
