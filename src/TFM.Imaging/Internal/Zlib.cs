using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace TFM.Imaging.Internal;

/// <summary>
/// Compresses and decompresses the small zlib streams metadata is stored in. Inflating is to a
/// limit, since the inflated size is not known beforehand and a few bytes of zlib data can claim
/// to expand without end.
/// </summary>
internal static class Zlib
{
    /// <summary>
    /// The inflated bytes, or <see langword="null"/> when the stream is not valid zlib data or
    /// would inflate to more than <paramref name="maxBytes"/>.
    /// </summary>
    public static byte[]? TryInflate(ReadOnlyMemory<byte> zlib, int maxBytes)
    {
        if (zlib.IsEmpty)
            return null;

        // The stream classes read arrays; memory that is not over an array is copied once.
        if (!MemoryMarshal.TryGetArray(zlib, out var segment))
            segment = new ArraySegment<byte>(zlib.ToArray());

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(maxBytes, Math.Max(4096, zlib.Length * 4)));
        try
        {
            using var source = new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
            using var inflate = new ZLibStream(source, CompressionMode.Decompress);

            Span<byte> probe = stackalloc byte[1];
            int length = 0;
            while (true)
            {
                // A rented array may be longer than asked for; the limit still holds.
                int limit = Math.Min(buffer.Length, maxBytes);
                if (length == limit)
                {
                    // Full at the limit: one more byte means the data is over it.
                    if (limit == maxBytes)
                        return inflate.Read(probe) == 0 ? buffer.AsSpan(0, length).ToArray() : null;

                    byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(maxBytes, (long)length * 2));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                    continue;
                }

                int read = inflate.Read(buffer, length, limit - length);
                if (read == 0)
                    return buffer.AsSpan(0, length).ToArray();
                length += read;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // Damaged data surfaces as InvalidDataException, or as an IOException from the zlib
            // layer when inflate reports a state it does not expect: a stream that asks for a
            // preset dictionary is one.
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The data as a zlib stream.</summary>
    public static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        using var compressed = new MemoryStream(Math.Max(64, data.Length / 2));
        using (var deflate = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data);
        return compressed.ToArray();
    }
}
