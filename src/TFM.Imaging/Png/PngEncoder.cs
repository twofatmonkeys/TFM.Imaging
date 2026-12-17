using System.Buffers.Binary;
using System.IO.Compression;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Png;

/// <summary>
/// Writes PNG from working pixels: grey, RGB or RGBA at 8 bits, not interlaced, each row given the
/// filter, of Sub, Up and Paeth, whose output has the smallest sum of absolute values (libpng's
/// heuristic over three of its five filters), deflated with
/// the BCL's zlib. Only IHDR, IDAT and IEND are written, and no gamma; metadata chunks, a colour
/// profile among them, only when the options carry some (<see cref="PngMetadata.Write"/>).
/// </summary>
internal static class PngEncoder
{
    private const int IdatChunkSize = 64 * 1024;

    public static void Encode(PixelImage image, PngEncodeOptions options, Stream destination)
    {
        int width = image.Width, height = image.Height, bpp = image.BytesPerPixel, stride = image.Stride;
        byte colourType = image.Layout switch
        {
            PixelLayout.Grey8 => 0,
            PixelLayout.Rgb8 => 2,
            _ => 6
        };

        destination.Write(ImageDecoder.PngSignature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = 8;
        header[9] = colourType;
        WriteChunk(destination, "IHDR"u8, header);
        if (options.Metadata is { IsEmpty: false } metadata)
            PngMetadata.Write(destination, metadata);

        using (var idat = new IdatStream(destination))
        using (var zlib = OpenDeflate(idat, options.Compression))
        using (var candidates = PooledBuffer.Rent(Filters.Length * (stride + 1)))
        {
            var pixels = image.Span;
            for (int y = 0; y < height; y++)
            {
                var row = pixels.Slice(y * stride, stride);
                var previous = y == 0 ? ReadOnlySpan<byte>.Empty : pixels.Slice((y - 1) * stride, stride);
                zlib.Write(BestFilter(row, previous, bpp, candidates.Span));
            }
        }

        WriteChunk(destination, "IEND"u8, []);
    }

    /// <summary>
    /// The deflate settings behind each <see cref="PngCompression"/>. From .NET 9 the BCL takes a zlib
    /// level and ships zlib-ng, so Fastest is level 2 there (.NET 9 and 11 checked to behave as
    /// .NET 10 does: level 1 about 51%, level 2 about 8% over Balanced on a subset). Measured
    /// December 2026 on .NET 10 over 29 photographs and graphics, deflate alone against Balanced: zlib-ng's level 1
    /// wrote files 71% larger (geometric mean, up to 662%) in 0.31x the time; level 2 8.8% larger,
    /// at most 23.5%, in 0.44x. Run-length-only was close on average (7.6%, 0.30x) but up to 114%
    /// larger on flat graphics, the content PNG is mostly chosen for. Smallest stays the preset:
    /// level 9 Filtered was 0.4 points smaller overall but larger than Balanced on some files.
    /// </summary>
    private static ZLibStream OpenDeflate(Stream destination, PngCompression compression)
    {
#if NET9_0_OR_GREATER
        if (compression == PngCompression.Fastest)
            return new ZLibStream(destination, new ZLibCompressionOptions { CompressionLevel = 2 }, leaveOpen: true);
#endif
        var level = compression switch
        {
            PngCompression.Fastest => CompressionLevel.Fastest,
            PngCompression.Smallest => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };
        return new ZLibStream(destination, level, leaveOpen: true);
    }

    /// <summary>
    /// The filters each row is tried with: Sub, Up and Paeth. None and Average almost never win under
    /// the heuristic and cost a filter pass each: over photographs, diagrams and screenshots,
    /// dropping them kept every file within 0.5% of its size and saved 1 to 3% of encode time on
    /// photographs and about 10% on flat graphics at the default compression.
    /// </summary>
    private static ReadOnlySpan<byte> Filters => [1, 2, 4];

    /// <summary>The filtered row, with its filter type byte first, whose bytes as signed values sum smallest.</summary>
    internal static ReadOnlySpan<byte> BestFilter(ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, int bpp, Span<byte> candidates)
    {
        int length = row.Length + 1;
        int best = 0;
        long bestSum = long.MaxValue;
        for (int i = 0; i < Filters.Length; i++)
        {
            var candidate = candidates.Slice(i * length, length);
            candidate[0] = Filters[i];
            PngFilter.Filter(Filters[i], row, previous, candidate[1..], bpp);

            long sum = PngFilter.SumOfMagnitudes(candidate[1..]);
            if (sum < bestSum)
            {
                bestSum = sum;
                best = i;
            }
        }

        return candidates.Slice(best * length, length);
    }

    internal static void WriteChunk(Stream destination, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(prefix, (uint)data.Length);
        type.CopyTo(prefix[4..]);
        destination.Write(prefix);
        destination.Write(data);

        uint crc = Crc32.Update(Crc32.Start, type);
        crc = Crc32.Update(crc, data);
        Span<byte> suffix = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(suffix, ~crc);
        destination.Write(suffix);
    }

    /// <summary>Collects deflated data and writes it out as IDAT chunks of up to 64 KiB.</summary>
    private sealed class IdatStream(Stream destination) : Stream
    {
        private readonly PooledBuffer _buffer = PooledBuffer.Rent(IdatChunkSize);
        private int _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                int n = Math.Min(data.Length, IdatChunkSize - _length);
                data[..n].CopyTo(_buffer.Span[_length..]);
                _length += n;
                data = data[n..];
                if (_length == IdatChunkSize)
                    Flush();
            }
        }

        public override void Flush()
        {
            if (_length == 0)
                return;
            WriteChunk(destination, "IDAT"u8, _buffer.Span[.._length]);
            _length = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Flush();
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>The CRC-32 PNG chunks carry (ISO 3309, polynomial 0xEDB88320), table driven.</summary>
internal static class Crc32
{
    public const uint Start = 0xFFFFFFFF;

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    /// <summary>Continues a running CRC; the finished value is the complement.</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
