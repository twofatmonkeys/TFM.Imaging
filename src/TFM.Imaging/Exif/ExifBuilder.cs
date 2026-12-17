using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using TFM.Imaging.Tiff;

namespace TFM.Imaging;

/// <summary>
/// Builds EXIF metadata: from nothing, or from what a file carries with some of it changed or
/// removed. <see cref="Build"/> gives an <see cref="ExifData"/>, which an encoder can embed and
/// <see cref="ExifData.ToBlock"/> turns into bytes.
/// </summary>
/// <remarks>
/// Entries are set by tag number and directory. Entries this library has no name for, which a
/// builder made <see cref="From"/> existing metadata carries along, are written back as they
/// were. The pointers between directories and to the thumbnail are laid out when the block is
/// written and cannot be set.
/// </remarks>
public sealed class ExifBuilder
{
    private readonly Dictionary<(ExifDirectory Directory, ushort Tag), ExifEntry> _entries = [];
    private byte[] _thumbnail = [];
    private readonly bool _isBigEndian;
    private readonly bool _isFromTiffFile;

    /// <summary>An empty builder. Blocks are written little-endian, as nearly every camera does.</summary>
    public ExifBuilder()
    {
    }

    private ExifBuilder(ExifData source)
    {
        _isBigEndian = source.IsBigEndian;
        _isFromTiffFile = source.IsFromTiffFile;
        _thumbnail = source.Thumbnail.ToArray();
        foreach (var entry in source)
            _entries[(entry.Directory, entry.Tag)] = entry;
        foreach (var entry in source.Unnamed)
            _entries[(entry.Directory, entry.Tag)] = entry;
    }

    /// <summary>
    /// A builder holding everything <paramref name="source"/> does: its entries, named or not, its
    /// thumbnail and its byte order.
    /// </summary>
    public static ExifBuilder From(ExifData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new ExifBuilder(source);
    }

    /// <summary>
    /// Sets a text entry. EXIF text is single-byte: characters beyond Latin-1 cannot be stored
    /// and are refused; XMP is where such text goes.
    /// </summary>
    public ExifBuilder SetText(ushort tag, ExifDirectory directory, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        foreach (char c in value)
        {
            if (c is '\0' or > '\u00FF')
                throw new ArgumentException($"EXIF text holds Latin-1 characters only; '{c}' is not one.", nameof(value));
        }

        var bytes = new byte[value.Length + 1];
        Encoding.Latin1.GetBytes(value, bytes);
        return Put(tag, directory, TiffFieldType.Ascii, bytes);
    }

    /// <summary>Sets an entry of 16-bit unsigned numbers.</summary>
    public ExifBuilder SetShort(ushort tag, ExifDirectory directory, params ushort[] values)
    {
        var bytes = Allocate(values, 2);
        for (int i = 0; i < values.Length; i++)
        {
            if (_isBigEndian)
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), values[i]);
            else
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), values[i]);
        }

        return Put(tag, directory, TiffFieldType.Short, bytes);
    }

    /// <summary>Sets an entry of 32-bit unsigned numbers.</summary>
    public ExifBuilder SetLong(ushort tag, ExifDirectory directory, params uint[] values)
    {
        var bytes = Allocate(values, 4);
        for (int i = 0; i < values.Length; i++)
            WriteUInt32(bytes.AsSpan(i * 4), values[i]);
        return Put(tag, directory, TiffFieldType.Long, bytes);
    }

    /// <summary>Sets an entry of unsigned fractions; each part must fit 32 bits unsigned.</summary>
    public ExifBuilder SetRational(ushort tag, ExifDirectory directory, params Rational[] values)
    {
        var bytes = Allocate(values, 8);
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].Numerator is < 0 or > uint.MaxValue || values[i].Denominator is < 0 or > uint.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(values), values[i], "Each part of an unsigned rational is 0 to 4,294,967,295.");
            WriteUInt32(bytes.AsSpan(i * 8), (uint)values[i].Numerator);
            WriteUInt32(bytes.AsSpan(i * 8 + 4), (uint)values[i].Denominator);
        }

        return Put(tag, directory, TiffFieldType.Rational, bytes);
    }

    /// <summary>Sets an entry of signed fractions; each part must fit 32 bits signed.</summary>
    public ExifBuilder SetSignedRational(ushort tag, ExifDirectory directory, params Rational[] values)
    {
        var bytes = Allocate(values, 8);
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].Numerator is < int.MinValue or > int.MaxValue || values[i].Denominator is < int.MinValue or > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(values), values[i], "Each part of a signed rational is -2,147,483,648 to 2,147,483,647.");
            WriteUInt32(bytes.AsSpan(i * 8), (uint)(int)values[i].Numerator);
            WriteUInt32(bytes.AsSpan(i * 8 + 4), (uint)(int)values[i].Denominator);
        }

        return Put(tag, directory, TiffFieldType.SRational, bytes);
    }

    /// <summary>
    /// Sets an entry of bytes: <see cref="TiffFieldType.Undefined"/> (the default, for values
    /// such as ExifVersion and UserComment) or <see cref="TiffFieldType.Byte"/>.
    /// </summary>
    public ExifBuilder SetBytes(ushort tag, ExifDirectory directory, ReadOnlySpan<byte> value, TiffFieldType type = TiffFieldType.Undefined)
    {
        if (type is not (TiffFieldType.Undefined or TiffFieldType.Byte))
            throw new ArgumentOutOfRangeException(nameof(type), type, "Bytes are stored as Undefined or Byte.");
        if (value.IsEmpty)
            throw new ArgumentException("An entry needs at least one value.", nameof(value));
        return Put(tag, directory, type, value.ToArray());
    }

    /// <summary>Copies an entry from other metadata, replacing any with its tag and directory.</summary>
    public ExifBuilder Set(ExifEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        CheckSettable(entry.Tag, entry.Directory);
        if (entry.WritableBytes is null)
            throw new ArgumentException($"{entry.Name} was too large to keep when it was read, so it cannot be copied.", nameof(entry));

        _entries[(entry.Directory, entry.Tag)] = entry;
        return this;
    }

    /// <summary>Removes an entry, if it is there.</summary>
    public ExifBuilder Remove(ushort tag, ExifDirectory directory)
    {
        _entries.Remove((directory, tag));
        return this;
    }

    /// <summary>
    /// Removes every entry of a directory: <see cref="ExifDirectory.Gps"/> to take out where an
    /// image was taken, <see cref="ExifDirectory.Thumbnail"/> to take out the thumbnail with its
    /// directory.
    /// </summary>
    public ExifBuilder RemoveDirectory(ExifDirectory directory)
    {
        foreach (var key in _entries.Keys.Where(k => k.Directory == directory).ToList())
            _entries.Remove(key);
        if (directory == ExifDirectory.Thumbnail)
            _thumbnail = [];
        return this;
    }

    /// <summary>Sets the primary directory's Orientation.</summary>
    public ExifBuilder SetOrientation(ImageOrientation orientation)
    {
        if (!Enum.IsDefined(orientation))
            throw new ArgumentOutOfRangeException(nameof(orientation), orientation, "Not an orientation.");
        return SetShort(0x0112, ExifDirectory.Primary, (ushort)orientation);
    }

    /// <summary>
    /// Sets the GPS position from signed decimal degrees (south and west negative), and the
    /// altitude in metres (negative below sea level) when given. Seconds are kept to a ten
    /// thousandth, about three millimetres on the ground.
    /// </summary>
    public ExifBuilder SetGpsPosition(double latitude, double longitude, double? altitude = null)
    {
        if (!(Math.Abs(latitude) <= 90))
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude is -90 to 90.");
        if (!(Math.Abs(longitude) <= 180))
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude is -180 to 180.");
        if (altitude is { } metres && !(Math.Abs(metres) <= 1_000_000))
            throw new ArgumentOutOfRangeException(nameof(altitude), altitude, "Altitude is within a million metres of sea level.");

        if (!_entries.ContainsKey((ExifDirectory.Gps, 0x0000)))
            SetBytes(0x0000, ExifDirectory.Gps, [2, 3, 0, 0], TiffFieldType.Byte);

        SetText(0x0001, ExifDirectory.Gps, latitude < 0 ? "S" : "N");
        SetRational(0x0002, ExifDirectory.Gps, DegreesMinutesSeconds(latitude));
        SetText(0x0003, ExifDirectory.Gps, longitude < 0 ? "W" : "E");
        SetRational(0x0004, ExifDirectory.Gps, DegreesMinutesSeconds(longitude));

        if (altitude is { } height)
        {
            SetBytes(0x0005, ExifDirectory.Gps, [(byte)(height < 0 ? 1 : 0)], TiffFieldType.Byte);
            SetRational(0x0006, ExifDirectory.Gps, new Rational((long)Math.Round(Math.Abs(height) * 1000), 1000));
        }

        return this;
    }

    /// <summary>
    /// Sets when the picture was taken: DateTimeOriginal as the clock time, OffsetTimeOriginal as
    /// its offset from UTC, and SubsecTimeOriginal as the milliseconds when there are any.
    /// </summary>
    public ExifBuilder SetDateTimeOriginal(DateTimeOffset value)
    {
        SetText(0x9003, ExifDirectory.Exif, value.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture));

        var offset = value.Offset;
        string sign = offset < TimeSpan.Zero ? "-" : "+";
        SetText(0x9011, ExifDirectory.Exif, sign + offset.Duration().ToString("hh\\:mm", CultureInfo.InvariantCulture));

        if (value.Millisecond != 0)
            SetText(0x9291, ExifDirectory.Exif, value.Millisecond.ToString("000", CultureInfo.InvariantCulture));
        else
            Remove(0x9291, ExifDirectory.Exif);
        return this;
    }

    /// <summary>Sets the embedded thumbnail, a small JPEG file of its own.</summary>
    public ExifBuilder SetThumbnail(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            throw new ArgumentException("The thumbnail must be a JPEG file.", nameof(jpeg));
        _thumbnail = jpeg.ToArray();

        // Compression 6 in the thumbnail's directory is what says the thumbnail is a JPEG.
        return SetShort(0x0103, ExifDirectory.Thumbnail, 6);
    }

    /// <summary>The metadata as built so far. The builder can go on being used.</summary>
    public ExifData Build()
    {
        var named = new List<ExifEntry>();
        var unnamed = new List<ExifEntry>();
        foreach (var entry in _entries.Values.OrderBy(e => e.Directory).ThenBy(e => e.Tag))
            (entry.Name.Length > 0 ? named : unnamed).Add(entry);

        return new ExifData([.. named], _thumbnail, [.. unnamed], _isBigEndian, _isFromTiffFile);
    }

    private ExifBuilder Put(ushort tag, ExifDirectory directory, TiffFieldType type, byte[] bytes)
    {
        CheckSettable(tag, directory);
        if (!ExifReader.TryName(tag, directory, out string name, out bool isArray))
            name = string.Empty;

        _entries[(directory, tag)] = new ExifEntry(tag, name, directory, type, bytes.Length / IfdReader.SizeOf(type), isArray,
            bytes, rawIsWhole: true, _isBigEndian);
        return this;
    }

    private static void CheckSettable(ushort tag, ExifDirectory directory)
    {
        if (!Enum.IsDefined(directory))
            throw new ArgumentOutOfRangeException(nameof(directory), directory, "Not an EXIF directory.");
        if (ExifReader.IsPointer(tag, directory))
            throw new ArgumentException($"Tag 0x{tag:X4} locates data inside the block; it is worked out when the block is written.", nameof(tag));
    }

    private static byte[] Allocate<T>(T[] values, int size)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length == 0)
            throw new ArgumentException("An entry needs at least one value.", nameof(values));
        return new byte[values.Length * size];
    }

    private void WriteUInt32(Span<byte> target, uint value)
    {
        if (_isBigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(target, value);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(target, value);
    }

    /// <summary>Whole degrees, whole minutes and seconds in ten thousandths, with any carry from rounding taken up.</summary>
    private static Rational[] DegreesMinutesSeconds(double degrees)
    {
        const long PerSecond = 10_000;
        long total = (long)Math.Round(Math.Abs(degrees) * 3600 * PerSecond);
        long wholeDegrees = total / (3600 * PerSecond);
        long rest = total % (3600 * PerSecond);
        return [new Rational(wholeDegrees, 1), new Rational(rest / (60 * PerSecond), 1), new Rational(rest % (60 * PerSecond), PerSecond)];
    }
}
