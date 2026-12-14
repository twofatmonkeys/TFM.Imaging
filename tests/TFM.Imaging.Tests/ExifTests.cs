using System.Buffers.Binary;

namespace TFM.Imaging.Tests;

public class ExifTests
{
    [Fact]
    public void CameraExif_ReadsNamesTypesAndArrayDefinitions()
    {
        var exif = ReadCameraExif();

        var make = exif.Find("Make")!;
        Assert.Equal("Acme", make.Text);
        Assert.True(make.IsText);
        Assert.Equal(ExifDirectory.Primary, make.Directory);

        var fNumber = exif.Find("FNumber")!;
        Assert.True(fNumber.IsReal);
        Assert.Equal(2.8, fNumber.Numbers[0], 6);
        Assert.Equal(ExifDirectory.Exif, fNumber.Directory);

        var orientation = exif.Find("Orientation")!;
        Assert.True(orientation.IsInteger);
        Assert.False(orientation.IsArray);

        // Defined as lists whatever the count in the file.
        Assert.True(exif.Find("ISOSpeedRatings")!.IsArray);
        Assert.True(exif.Find("GPSLatitude")!.IsArray);
        Assert.Equal(ExifDirectory.Gps, exif.Find("GPSLatitude")!.Directory);
    }

    [Fact]
    public void SubDirectoryPointers_AreNotReportedAsValues()
    {
        var exif = ReadCameraExif();
        Assert.DoesNotContain(exif, e => e.Tag is 0x8769 or 0x8825);
    }

    [Fact]
    public void GpsPosition_CombinesTheTripleWithItsHemisphere()
    {
        Assert.True(ReadCameraExif().TryGetGpsPosition(out double latitude, out double longitude));
        Assert.Equal(51.5074, latitude, 4);
        Assert.Equal(-0.1277, longitude, 4);
    }

    [Fact]
    public void NotTiffStructured_ReturnsNull()
    {
        Assert.Null(ExifReader.Read(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }));
        Assert.Null(ExifReader.Read(ReadOnlyMemory<byte>.Empty));
    }

    [Fact]
    public void DirectoryThatPointsAtItself_IsReadOnce()
    {
        // IFD0 with one Make entry, and an EXIF pointer back to IFD0.
        var block = new byte[64];
        "II"u8.CopyTo(block);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8), 2);
        WriteEntry(block, 10, 0x010F, 2, 4, "Acm\0"u8);
        var pointer = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pointer, 8);
        WriteEntry(block, 22, 0x8769, 4, 1, pointer);

        var exif = ExifReader.Read(block)!;
        Assert.Single(exif, e => e.Name == "Make");
    }

    [Fact]
    public void EntryPointingOutsideTheBlock_IsSkipped_NotThrown()
    {
        var block = new byte[32];
        "MM"u8.CopyTo(block);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(10), 0x010F);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(14), 100);
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(18), 0xFFFFFF00);

        Assert.Null(ExifReader.Read(block));
    }

    [Fact]
    public void HugeEntryCount_IsRejected_NotAllocated()
    {
        var block = new byte[16];
        "II"u8.CopyTo(block);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8), ushort.MaxValue);

        Assert.Null(ExifReader.Read(block));
    }

    [Fact]
    public void RandomBytes_NeverThrow()
    {
        var random = new Random(1234);
        var block = new byte[256];
        for (int i = 0; i < 5000; i++)
        {
            random.NextBytes(block);
            block[0] = block[1] = (byte)(i % 2 == 0 ? 'I' : 'M');
            block[i % 2 == 0 ? 2 : 3] = 42;
            block[i % 2 == 0 ? 3 : 2] = 0;
            _ = ExifReader.Read(block);
        }
    }

    private static ExifData ReadCameraExif()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load("jpeg", "exif_first_camera.jpg"));
        return image.Exif ?? throw new InvalidOperationException("The camera fixture has no EXIF.");
    }

    private static void WriteEntry(byte[] block, int at, ushort tag, ushort type, uint count, ReadOnlySpan<byte> value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(at), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(at + 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(at + 4), count);
        value.CopyTo(block.AsSpan(at + 8));
    }
}
