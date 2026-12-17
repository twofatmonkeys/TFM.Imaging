using System.Buffers.Binary;
using System.Text;

namespace TFM.Imaging.Icc;

/// <summary>
/// Reads the text a profile tag holds, in the three types ICC.1 gives text: 'desc' (version 2
/// description: a counted ASCII string, then Unicode and Macintosh forms that are not needed),
/// 'text' (plain ASCII) and 'mluc' (version 4: UTF-16 strings by language).
/// </summary>
internal static class IccText
{
    public static string? Read(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 12)
            return null;

        string? text = null;
        if (tag.StartsWith("desc"u8))
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            if (count <= (uint)(tag.Length - 12))
                text = Ascii(tag.Slice(12, (int)count));
        }
        else if (tag.StartsWith("text"u8))
        {
            text = Ascii(tag[8..]);
        }
        else if (tag.StartsWith("mluc"u8))
        {
            text = MultiLocalised(tag);
        }

        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string Ascii(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end >= 0 ? bytes[..end] : bytes);
    }

    /// <summary>The English string of a multi-localised tag, or its first when none is English.</summary>
    private static string? MultiLocalised(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 16)
            return null;

        uint count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
        uint recordSize = BinaryPrimitives.ReadUInt32BigEndian(tag[12..]);
        if (recordSize < 12 || count > (uint)(tag.Length - 16) / recordSize)
            return null;

        string? first = null;
        for (int i = 0; i < (int)count; i++)
        {
            var record = tag.Slice(16 + i * (int)recordSize, 12);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            if (offset > (uint)tag.Length || length > (uint)tag.Length - offset)
                continue;

            string text = Encoding.BigEndianUnicode.GetString(tag.Slice((int)offset, (int)length & ~1));
            int end = text.IndexOf('\0');
            if (end >= 0)
                text = text[..end];

            if (record[0] == (byte)'e' && record[1] == (byte)'n')
                return text;
            first ??= text;
        }

        return first;
    }
}

/// <summary>
/// Recognises the common RGB working spaces from a profile's colorant tags. A space is defined by
/// the chromaticities of its primaries and its white; a matrix profile stores each primary as an
/// XYZ colour adapted to the connection space's D50 white. The expected colorants are worked out
/// here from the published chromaticities (the primaries' matrix, then the linear Bradford
/// adaptation ICC.1 prescribes), so nothing rests on a table copied from profiles.
/// </summary>
internal static class IccColorants
{
    /// <summary>
    /// How far a stored colorant may sit from the computed one. Profiles of the same space differ
    /// in the fourth decimal by how their makers rounded and adapted; different spaces differ in
    /// the second.
    /// </summary>
    private const double Tolerance = 0.004;

    /// <summary>The white of the profile connection space (ICC.1, the D50 illuminant).</summary>
    private static readonly double[] D50 = [0.9642, 1.0, 0.8249];

    private static readonly (double X, double Y) D65White = (0.3127, 0.3290);
    private static readonly (double X, double Y) D50White = (0.3457, 0.3585);

    private static readonly (IccWellKnownProfile Space, double[] Colorants)[] Known =
    [
        (IccWellKnownProfile.Srgb, Adapted((0.64, 0.33), (0.30, 0.60), (0.15, 0.06), D65White)),
        (IccWellKnownProfile.DisplayP3, Adapted((0.680, 0.320), (0.265, 0.690), (0.150, 0.060), D65White)),
        (IccWellKnownProfile.AdobeRgb, Adapted((0.64, 0.33), (0.21, 0.71), (0.15, 0.06), D65White)),
        (IccWellKnownProfile.ProPhotoRgb, Adapted((0.7347, 0.2653), (0.1596, 0.8404), (0.0366, 0.0001), D50White)),
        (IccWellKnownProfile.Rec2020, Adapted((0.708, 0.292), (0.170, 0.797), (0.131, 0.046), D65White))
    ];

    public static IccWellKnownProfile Recognise(IccProfile profile)
    {
        if (profile.ColourSpace != IccColourSpace.Rgb || profile.ConnectionSpace != IccColourSpace.Xyz)
            return IccWellKnownProfile.None;

        Span<double> stored = stackalloc double[9];
        if (!TryReadXyz(profile, "rXYZ", stored) || !TryReadXyz(profile, "gXYZ", stored[3..]) || !TryReadXyz(profile, "bXYZ", stored[6..]))
            return IccWellKnownProfile.None;

        // The primaries with a straight-line tone curve are a linear-light variant of the space,
        // not the space itself: a consumer that treats one as the other shows it far too dark.
        if (!profile.TryGetTagData("rTRC", out var curve) || !(MidTone(curve.Span) < 0.4))
            return IccWellKnownProfile.None;

        foreach (var (space, colorants) in Known)
        {
            bool matches = true;
            for (int i = 0; i < 9 && matches; i++)
                matches = Math.Abs(stored[i] - colorants[i]) <= Tolerance;
            if (matches)
                return space;
        }

        return IccWellKnownProfile.None;
    }

    /// <summary>An XYZ tag: 'XYZ ', four reserved bytes, then three s15Fixed16 numbers.</summary>
    private static bool TryReadXyz(IccProfile profile, string signature, Span<double> xyz)
    {
        if (!profile.TryGetTagData(signature, out var data) || data.Length < 20 || !data.Span.StartsWith("XYZ "u8))
            return false;

        for (int i = 0; i < 3; i++)
            xyz[i] = Fixed(data.Span[(8 + 4 * i)..]);
        return true;
    }

    /// <summary>
    /// What a tone curve gives for an input of one half, or NaN when the tag is not a curve this
    /// reads. A linear curve gives 0.5; the curves of real working spaces give between 0.2 and 0.3.
    /// </summary>
    private static double MidTone(ReadOnlySpan<byte> tag)
    {
        const double x = 0.5;
        if (tag.Length >= 12 && tag.StartsWith("curv"u8))
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            if (count == 0)
                return x;
            if (count > (uint)(tag.Length - 12) / 2)
                return double.NaN;
            if (count == 1)
                return Math.Pow(x, BinaryPrimitives.ReadUInt16BigEndian(tag[12..]) / 256.0);

            // A sampled curve: interpolate between the two entries either side of the middle.
            double position = x * (count - 1);
            int below = (int)position;
            int above = Math.Min(below + 1, (int)count - 1);
            double low = BinaryPrimitives.ReadUInt16BigEndian(tag[(12 + 2 * below)..]) / 65535.0;
            double high = BinaryPrimitives.ReadUInt16BigEndian(tag[(12 + 2 * above)..]) / 65535.0;
            return low + (high - low) * (position - below);
        }

        if (tag.Length >= 12 && tag.StartsWith("para"u8))
        {
            // ICC.1 table 68: the function type fixes how many of g, a, b, c, d, e, f follow.
            int type = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
            int needed = type switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => int.MaxValue };
            if (needed > (tag.Length - 12) / 4)
                return double.NaN;

            Span<double> p = stackalloc double[7];
            p.Clear();
            for (int i = 0; i < needed; i++)
                p[i] = Fixed(tag[(12 + 4 * i)..]);

            double g = p[0], a = p[1], b = p[2], c = p[3], d = p[4], e = p[5], f = p[6];
            return type switch
            {
                0 => Math.Pow(x, g),
                1 => x >= -b / a ? Math.Pow(a * x + b, g) : 0,
                2 => x >= -b / a ? Math.Pow(a * x + b, g) + c : c,
                3 => x >= d ? Math.Pow(a * x + b, g) : c * x,
                _ => x >= d ? Math.Pow(a * x + b, g) + e : c * x + f
            };
        }

        return double.NaN;
    }

    private static double Fixed(ReadOnlySpan<byte> four) => BinaryPrimitives.ReadInt32BigEndian(four) / 65536.0;

    /// <summary>
    /// The three primaries of a space as XYZ colours under D50, red then green then blue: nine
    /// numbers in the order a profile's rXYZ, gXYZ and bXYZ tags hold them.
    /// </summary>
    private static double[] Adapted((double X, double Y) red, (double X, double Y) green, (double X, double Y) blue, (double X, double Y) white)
    {
        // Each primary's XYZ at unit luminance, as the columns of a matrix; the scales that make
        // the three sum to the white are that matrix's inverse applied to the white.
        double[] primaries = ColumnsOf(Xyz(red), Xyz(green), Xyz(blue));
        double[] whiteXyz = Xyz(white);
        double[] scale = Multiply(Invert(primaries), whiteXyz);

        // Linear Bradford: into cone responses, scale each by destination over source white, back.
        double[] bradford = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];
        double[] sourceCone = Multiply(bradford, whiteXyz);
        double[] targetCone = Multiply(bradford, D50);
        double[] inverse = Invert(bradford);

        var result = new double[9];
        for (int primary = 0; primary < 3; primary++)
        {
            double[] xyz = [primaries[primary] * scale[primary], primaries[3 + primary] * scale[primary], primaries[6 + primary] * scale[primary]];
            double[] cone = Multiply(bradford, xyz);
            for (int i = 0; i < 3; i++)
                cone[i] *= targetCone[i] / sourceCone[i];
            Multiply(inverse, cone).CopyTo(result, primary * 3);
        }

        return result;
    }

    private static double[] Xyz((double X, double Y) chromaticity) =>
        [chromaticity.X / chromaticity.Y, 1.0, (1 - chromaticity.X - chromaticity.Y) / chromaticity.Y];

    private static double[] ColumnsOf(double[] a, double[] b, double[] c) =>
        [a[0], b[0], c[0], a[1], b[1], c[1], a[2], b[2], c[2]];

    private static double[] Multiply(double[] m, double[] v) =>
    [
        m[0] * v[0] + m[1] * v[1] + m[2] * v[2],
        m[3] * v[0] + m[4] * v[1] + m[5] * v[2],
        m[6] * v[0] + m[7] * v[1] + m[8] * v[2]
    ];

    private static double[] Invert(double[] m)
    {
        double a = m[4] * m[8] - m[5] * m[7];
        double b = m[5] * m[6] - m[3] * m[8];
        double c = m[3] * m[7] - m[4] * m[6];
        double det = m[0] * a + m[1] * b + m[2] * c;
        return
        [
            a / det, (m[2] * m[7] - m[1] * m[8]) / det, (m[1] * m[5] - m[2] * m[4]) / det,
            b / det, (m[0] * m[8] - m[2] * m[6]) / det, (m[2] * m[3] - m[0] * m[5]) / det,
            c / det, (m[1] * m[6] - m[0] * m[7]) / det, (m[0] * m[4] - m[1] * m[3]) / det
        ];
    }
}
