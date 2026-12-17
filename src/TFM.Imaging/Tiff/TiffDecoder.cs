using System.IO.Compression;
using TFM.Imaging.Internal;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Decodes the first image of a TIFF or BigTIFF file into the PDF image layout.
/// </summary>
/// <remarks>
/// Supported: uncompressed, LZW, Deflate, PackBits and CCITT (modified Huffman, T.4, T.6)
/// compression; horizontal predictor at 8 and 16 bits; grey (either polarity), RGB, palette,
/// CMYK and unsubsampled YCbCr; 1, 2, 4, 8 and 16 bits per sample; an alpha extra sample;
/// chunky or planar samples in strips or tiles; either fill order. A single strip or tile of
/// CCITT data is handed back undecoded when the options allow, since a PDF embeds it as it is.
/// Each strip or tile is decoded straight into its rows of the output where the stored layout
/// already matches it, and otherwise through one reused buffer, a row at a time.
/// </remarks>
internal static class TiffDecoder
{
    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var header = ReadHeader(data);
        int colourBits = DecodedImage.ComponentsOf(header.Colour) * header.OutputBits;
        options.EnsureWithinLimits(ImageFormat.Tiff, header.Width, header.Height, colourBits);

        var exif = options.ReadExif ? ExifReader.Read(data, general: true, gps: true, tiffFile: true) : null;

        if (header.Ccitt is { } ccitt && options.AllowEncoded && header.ChunkCount == 1 && header.ChunkWidth == header.Width)
            return PassThrough(data, header, ccitt, exif);

        return new Decoding(data, header, options).Run(exif);
    }

    /// <summary>
    /// The first image's size, and the metadata of its directory, where TIFF keeps the
    /// Orientation tag that EXIF borrowed.
    /// </summary>
    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlyMemory<byte> data)
    {
        var header = ReadHeader(data);
        return (header.Width, header.Height, ExifReader.Read(data, general: true, gps: true, tiffFile: true));
    }

    private static TiffHeader ReadHeader(ReadOnlyMemory<byte> data)
    {
        var reader = IfdReader.TryCreate(data) ?? throw ImagingException.Corrupt(ImageFormat.Tiff, "The TIFF header is not valid.");
        var entries = new List<IfdEntry>();
        if (!reader.TryReadDirectory(reader.FirstDirectoryOffset, entries, out _))
            throw ImagingException.Corrupt(ImageFormat.Tiff, "The first TIFF image directory lies outside the data.");

        return new TiffHeader(reader, entries);
    }

    /// <summary>
    /// Returns one strip or tile of CCITT data as it is. FillOrder 2 data is bit reversed into a
    /// pooled copy, because PDF always reads fax data most significant bit first.
    /// </summary>
    private static DecodedImage PassThrough(ReadOnlyMemory<byte> data, TiffHeader header, CcittParameters ccitt, ExifData? exif)
    {
        var (offset, length) = header.ChunkLocation(0, 0);
        var encodedData = data.Slice((int)offset, (int)length);
        PooledBuffer? copy = null;
        if (header.ReverseBits)
        {
            copy = PooledBuffer.Rent((int)length);
            TiffRows.ReverseBits(encodedData.Span, copy.Span);
            encodedData = copy.Memory;
        }

        var encoded = new EncodedImage(EncodedImageKind.Ccitt, encodedData, ccitt: ccitt);
        return new DecodedImage(ImageFormat.Tiff, header.Width, header.Height, ColourModel.Grey, 1, pixels: null,
            encoded: encoded, encodedBuffer: copy, resolution: header.Resolution, exif: exif);
    }

    /// <summary>The state of decoding one image: its buffers and the per image choices.</summary>
    private sealed class Decoding(ReadOnlyMemory<byte> data, TiffHeader header, ImageDecodeOptions options)
    {
        private readonly int _colourCount = DecodedImage.ComponentsOf(header.Colour);
        private readonly int _bytesPerSample = header.BitsPerSample == 16 ? 2 : 1;

        // A 16-bit sample is reduced to its most significant byte, which comes first in a big
        // endian file and second in a little endian one.
        private readonly int _highByte = header.BitsPerSample == 16 && !header.BigEndian ? 1 : 0;

        // Strips whose stored rows are already the output rows are decoded straight into place.
        private readonly bool _direct = !header.Tiled && !header.Planar && header.SamplesPerPixel == DecodedImage.ComponentsOf(header.Colour) && header.BitsPerSample <= 8;

        private int _stride;
        private PooledBuffer? _pixels;
        private PooledBuffer? _alpha;
        private PooledBuffer? _chunk;
        private PooledBuffer? _scratch;
        private LzwDecoder? _lzw;
        private ChunkStream? _zlibSource;

        public DecodedImage Run(ExifData? exif)
        {
            try
            {
                Allocate();
                for (int plane = 0; plane < header.Planes; plane++)
                {
                    int target = PlaneTarget(plane);
                    if (target == SkipPlane)
                        continue;
                    for (int down = 0; down < header.ChunksDown; down++)
                    {
                        for (int across = 0; across < header.ChunksAcross; across++)
                            DecodeChunk(plane, target, down, across);
                    }
                }

                FinishRows();

                if (_alpha is not null && _alpha.Span.IndexOfAnyExcept((byte)255) < 0)
                {
                    _alpha.Dispose();
                    _alpha = null;
                }

                var image = new DecodedImage(ImageFormat.Tiff, header.Width, header.Height, header.Colour, header.OutputBits,
                    _pixels, _alpha, header.Palette, resolution: header.Resolution, exif: exif);
                _pixels = null;
                _alpha = null;
                return image;
            }
            finally
            {
                _pixels?.Dispose();
                _alpha?.Dispose();
                _chunk?.Dispose();
                _scratch?.Dispose();
                _lzw?.Dispose();
            }
        }

        private const int SkipPlane = -2;
        private const int AlphaPlane = -1;

        /// <summary>
        /// For planar data, what a plane holds: a colour component index, the alpha plane, or an
        /// extra sample nobody needs, which is not decoded at all. Chunky data is one plane.
        /// </summary>
        private int PlaneTarget(int plane)
        {
            if (!header.Planar)
                return 0;
            if (plane < _colourCount)
                return plane;
            return plane == header.AlphaSample ? AlphaPlane : SkipPlane;
        }

        private void Allocate()
        {
            // Every size is worked out in 64 bits and checked before anything narrower uses it,
            // because a tile can claim to be far larger than the image it belongs to.
            long stride = ((long)header.Width * _colourCount * header.OutputBits + 7) / 8;
            if (stride > Array.MaxLength || header.ChunkRowBytes > Array.MaxLength)
                throw TooLarge();

            long pixelBytes = stride * header.Height;
            long alphaBytes = header.AlphaSample >= 0 ? (long)header.Width * header.Height : 0;
            long chunkSize = header.ChunkRowBytes * header.ChunkHeight;
            if (pixelBytes > Array.MaxLength || alphaBytes > Array.MaxLength || chunkSize > Array.MaxLength)
                throw TooLarge();

            long chunkBytes = _direct || header.Compression == TiffHeader.CompressionNone ? 0 : chunkSize;
            long total = pixelBytes + alphaBytes + chunkBytes;
            if (total > options.MaxDecodedBytes)
                throw ImagingException.LimitExceeded(ImageFormat.Tiff, $"The image would need {total:N0} bytes to decode, more than the {options.MaxDecodedBytes:N0} allowed.");

            _stride = (int)stride;
            _pixels = PooledBuffer.Rent((int)pixelBytes);
            if (alphaBytes > 0)
                _alpha = PooledBuffer.Rent((int)alphaBytes);
            if (chunkBytes > 0)
                _chunk = PooledBuffer.Rent((int)chunkBytes);
            if (header.Compression == TiffHeader.CompressionLzw)
                _lzw = new LzwDecoder();
        }

        private static ImagingException TooLarge() =>
            ImagingException.LimitExceeded(ImageFormat.Tiff, "The image or one of its strips or tiles is too large to hold in memory.");

        private void DecodeChunk(int plane, int target, int down, int across)
        {
            int index = (plane * header.ChunksDown + down) * header.ChunksAcross + across;
            int y0 = down * header.ChunkHeight;
            int x0 = across * header.ChunkWidth;
            int rows = Math.Min(header.ChunkHeight, header.Height - y0);
            int columns = Math.Min(header.ChunkWidth, header.Width - x0);

            // Tiles are always stored whole, padded past the image edge; the last strip holds
            // only the rows that are left.
            int storedRows = header.Tiled ? header.ChunkHeight : rows;
            int rowBytes = (int)header.ChunkRowBytes;
            int expected = storedRows * rowBytes;

            var (offset, length) = header.ChunkLocation(index, expected);
            var raw = data.Slice((int)offset, (int)length);
            if (header.ReverseBits)
            {
                EnsureScratch((int)length);
                TiffRows.ReverseBits(raw.Span, _scratch!.Span);
                raw = _scratch.Memory[..(int)length];
            }

            Span<byte> destination = _direct
                ? _pixels!.Span.Slice(y0 * _stride, expected)
                : header.Compression == TiffHeader.CompressionNone ? default : _chunk!.Span[..expected];

            ReadOnlySpan<byte> stored;
            if (header.Compression == TiffHeader.CompressionNone)
            {
                if (length < expected)
                    throw ImagingException.Corrupt(ImageFormat.Tiff, $"Strip or tile {index} holds {length:N0} bytes, fewer than the {expected:N0} expected.");
                stored = raw.Span[..expected];
                if (_direct)
                    stored.CopyTo(destination);
            }
            else
            {
                Decompress(raw, destination, header.Tiled ? header.ChunkWidth : header.Width, storedRows, rowBytes);
                if (header.Predictor == 2)
                {
                    TiffRows.UndoHorizontalPredictor(destination, rowBytes, storedRows, header.ChunkWidth,
                        header.Planar ? 1 : header.SamplesPerPixel, _bytesPerSample, header.BigEndian);
                }
                stored = destination;
            }

            if (!_direct)
                Place(stored, rowBytes, target, x0, y0, columns, rows);
        }

        private void Decompress(ReadOnlyMemory<byte> raw, Span<byte> destination, int width, int rows, int rowBytes)
        {
            switch (header.Compression)
            {
                case TiffHeader.CompressionLzw:
                    _lzw!.Decode(raw.Span, destination);
                    break;
                case TiffHeader.CompressionDeflate:
                case TiffHeader.CompressionDeflateOld:
                    Inflate(raw, destination);
                    break;
                case TiffHeader.CompressionPackBits:
                    PackBits.Decode(raw.Span, destination);
                    break;
                default:
                    CcittDecoder.Decode(raw.Span, width, rows, header.Ccitt!, destination, rowBytes);
                    break;
            }
        }

        /// <summary>
        /// Inflates one zlib stream, reading only as much as the destination holds, so a stream
        /// that claims to expand without limit still costs no more than the expected size.
        /// </summary>
        private void Inflate(ReadOnlyMemory<byte> raw, Span<byte> destination)
        {
            _zlibSource ??= new ChunkStream();
            _zlibSource.Reset(raw);
            int total = 0;
            try
            {
                using var zlib = new ZLibStream(_zlibSource, CompressionMode.Decompress, leaveOpen: true);
                while (total < destination.Length)
                {
                    int read = zlib.Read(destination[total..]);
                    if (read == 0)
                        break;
                    total += read;
                }
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                // Damaged data surfaces as InvalidDataException, or as an IOException from the
                // zlib layer when inflate reports an unexpected state.
                throw ImagingException.Corrupt(ImageFormat.Tiff, "The Deflate data is not valid.", e);
            }

            if (total < destination.Length)
                throw ImagingException.Corrupt(ImageFormat.Tiff, $"The Deflate data ends after {total:N0} of the {destination.Length:N0} bytes expected.");
        }

        /// <summary>Copies the visible part of a decoded strip or tile into the output, a row at a time.</summary>
        private void Place(ReadOnlySpan<byte> stored, int rowBytes, int target, int x0, int y0, int columns, int rows)
        {
            var pixels = _pixels!.Span;
            int width = header.Width;

            if (header.BitsPerSample < 8)
            {
                // One sample per pixel below 8 bits: a bit copy, byte aligned whenever the tile
                // width is a whole number of bytes, as TIFF's multiple of 16 rule ensures.
                int bits = header.BitsPerSample;
                for (int r = 0; r < rows; r++)
                {
                    var source = stored.Slice(r * rowBytes, rowBytes);
                    var row = pixels.Slice((y0 + r) * _stride, _stride);
                    TiffRows.CopyBits(source, row, x0 * bits, columns * bits);
                }

                return;
            }

            int step = (header.Planar ? 1 : header.SamplesPerPixel) * _bytesPerSample;
            var alpha = _alpha is null ? default : _alpha.Span;
            for (int r = 0; r < rows; r++)
            {
                var source = stored.Slice(r * rowBytes, rowBytes);
                var row = pixels.Slice((y0 + r) * _stride, _stride);
                int y = y0 + r;

                if (header.Planar)
                {
                    if (target == AlphaPlane)
                        TiffRows.CopyChannel(source, _highByte, step, alpha, y * width + x0, 1, columns);
                    else
                        TiffRows.CopyChannel(source, _highByte, step, row, x0 * _colourCount + target, _colourCount, columns);
                    continue;
                }

                if (step == _colourCount)
                {
                    source[..(columns * _colourCount)].CopyTo(row[(x0 * _colourCount)..]);
                }
                else
                {
                    for (int c = 0; c < _colourCount; c++)
                        TiffRows.CopyChannel(source, c * _bytesPerSample + _highByte, step, row, x0 * _colourCount + c, _colourCount, columns);
                }

                if (header.AlphaSample >= 0)
                    TiffRows.CopyChannel(source, header.AlphaSample * _bytesPerSample + _highByte, step, alpha, y * width + x0, 1, columns);
            }
        }

        /// <summary>
        /// Whole-row conversions that need every sample of a pixel, so they run once all planes
        /// are in place: YCbCr to RGB, removing premultiplied alpha, WhiteIsZero inversion, and
        /// clearing the padding bits at the end of each row so the output is deterministic.
        /// </summary>
        private void FinishRows()
        {
            var pixels = _pixels!.Span;
            var alpha = _alpha is null ? default : _alpha.Span;
            int width = header.Width;
            bool ycbcr = header.Photometric == TiffHeader.PhotometricYCbCr;
            bool premultiplied = header.AssociatedAlpha && _alpha is not null;

            // CCITT decoding already writes black as 0, whatever the stored polarity.
            bool invert = header.Photometric == TiffHeader.PhotometricWhiteIsZero && header.Ccitt is null;
            int padding = (int)((8 - (long)width * _colourCount * header.OutputBits % 8) % 8);
            if (!ycbcr && !premultiplied && !invert && padding == 0)
                return;

            byte paddingMask = (byte)(0xFF << padding);
            for (int y = 0; y < header.Height; y++)
            {
                var row = pixels.Slice(y * _stride, _stride);
                if (ycbcr)
                    TiffRows.YCbCrToRgb(row[..(width * 3)]);
                if (premultiplied)
                    TiffRows.Unpremultiply(row, alpha.Slice(y * width, width), _colourCount);
                if (invert)
                    TiffRows.Invert(row);
                if (padding != 0)
                    row[^1] &= paddingMask;
            }
        }

        private void EnsureScratch(int length)
        {
            if (_scratch is not null && _scratch.Length >= length)
                return;
            _scratch?.Dispose();
            _scratch = PooledBuffer.Rent(length);
        }
    }

    /// <summary>
    /// A read-only stream over one strip or tile, reset for each, so inflating a strip needs no
    /// copy of its bytes and no new source stream.
    /// </summary>
    private sealed class ChunkStream : Stream
    {
        private ReadOnlyMemory<byte> _data;
        private int _position;

        public void Reset(ReadOnlyMemory<byte> data)
        {
            _data = data;
            _position = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, _data.Length - _position);
            _data.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
