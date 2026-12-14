using System.Buffers;

namespace TFM.Imaging.Internal;

/// <summary>
/// A byte buffer rented from <see cref="ArrayPool{T}.Shared"/> and returned on dispose. Rented
/// arrays are usually longer than asked for, so <see cref="Length"/> is the part in use.
/// </summary>
internal sealed class PooledBuffer : IDisposable
{
    private byte[]? _array;

    private PooledBuffer(byte[] array, int length)
    {
        _array = array;
        Length = length;
    }

    /// <summary>The number of bytes in use.</summary>
    public int Length { get; }

    /// <summary>The bytes in use. Empty once disposed.</summary>
    public Memory<byte> Memory => _array is null ? Memory<byte>.Empty : _array.AsMemory(0, Length);

    /// <summary>The bytes in use, for writing. Throws once disposed.</summary>
    public Span<byte> Span => (_array ?? throw new ObjectDisposedException(nameof(PooledBuffer))).AsSpan(0, Length);

    /// <summary>Rents a buffer of at least <paramref name="length"/> bytes, contents unspecified.</summary>
    public static PooledBuffer Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new PooledBuffer(ArrayPool<byte>.Shared.Rent(length), length);
    }

    /// <summary>Rents a buffer of <paramref name="length"/> bytes, all zero.</summary>
    public static PooledBuffer RentCleared(int length)
    {
        var buffer = Rent(length);
        buffer.Span.Clear();
        return buffer;
    }

    public void Dispose()
    {
        var array = Interlocked.Exchange(ref _array, null);
        if (array is not null)
            ArrayPool<byte>.Shared.Return(array);
    }
}
