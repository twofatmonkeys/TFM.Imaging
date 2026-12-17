using System.Buffers.Binary;
using System.Numerics;

namespace TFM.Imaging.Internal;

/// <summary>
/// The MD5 digest (RFC 1321), which the XMP specification makes the name of an Extended XMP
/// packet. It identifies a packet; nothing here relies on it for security.
/// </summary>
/// <remarks>
/// Written out here because the platform's MD5 is not available in a browser, where this library
/// has to run, and the function is forty lines.
/// </remarks>
internal static class Md5
{
    /// <summary>How far each step of the four rounds rotates.</summary>
    private static ReadOnlySpan<byte> Shifts =>
    [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21
    ];

    /// <summary>The 64 constants: the integer part of 2^32 times the absolute sine of 1 to 64 radians.</summary>
    private static readonly uint[] Sines = CreateSines();

    /// <summary>The digest as 32 upper case hexadecimal digits, the form Extended XMP uses.</summary>
    public static string HashToHex(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[16];
        Hash(data, digest);
        return Convert.ToHexString(digest);
    }

    public static void Hash(ReadOnlySpan<byte> data, Span<byte> digest)
    {
        uint a = 0x67452301, b = 0xEFCDAB89, c = 0x98BADCFE, d = 0x10325476;

        int whole = data.Length & ~63;
        for (int at = 0; at < whole; at += 64)
            Block(data.Slice(at, 64), ref a, ref b, ref c, ref d);

        // The tail: the bytes left over, a 1 bit, zeros, and the length in bits in the last eight bytes.
        Span<byte> tail = stackalloc byte[128];
        tail.Clear();
        var rest = data[whole..];
        rest.CopyTo(tail);
        tail[rest.Length] = 0x80;
        int tailLength = rest.Length < 56 ? 64 : 128;
        BinaryPrimitives.WriteUInt64LittleEndian(tail[(tailLength - 8)..], (ulong)data.Length * 8);
        for (int at = 0; at < tailLength; at += 64)
            Block(tail.Slice(at, 64), ref a, ref b, ref c, ref d);

        BinaryPrimitives.WriteUInt32LittleEndian(digest, a);
        BinaryPrimitives.WriteUInt32LittleEndian(digest[4..], b);
        BinaryPrimitives.WriteUInt32LittleEndian(digest[8..], c);
        BinaryPrimitives.WriteUInt32LittleEndian(digest[12..], d);
    }

    private static void Block(ReadOnlySpan<byte> block, ref uint a0, ref uint b0, ref uint c0, ref uint d0)
    {
        Span<uint> words = stackalloc uint[16];
        for (int i = 0; i < 16; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(block[(4 * i)..]);

        uint a = a0, b = b0, c = c0, d = d0;
        var shifts = Shifts;
        for (int i = 0; i < 64; i++)
        {
            uint f;
            int g;
            switch (i >> 4)
            {
                case 0:
                    f = (b & c) | (~b & d);
                    g = i;
                    break;
                case 1:
                    f = (d & b) | (~d & c);
                    g = (5 * i + 1) & 15;
                    break;
                case 2:
                    f = b ^ c ^ d;
                    g = (3 * i + 5) & 15;
                    break;
                default:
                    f = c ^ (b | ~d);
                    g = (7 * i) & 15;
                    break;
            }

            uint next = b + BitOperations.RotateLeft(a + f + Sines[i] + words[g], shifts[i]);
            a = d;
            d = c;
            c = b;
            b = next;
        }

        a0 += a;
        b0 += b;
        c0 += c;
        d0 += d;
    }

    private static uint[] CreateSines()
    {
        var sines = new uint[64];
        for (int i = 0; i < 64; i++)
            sines[i] = (uint)(long)Math.Floor(Math.Abs(Math.Sin(i + 1)) * 4294967296.0);
        return sines;
    }
}
