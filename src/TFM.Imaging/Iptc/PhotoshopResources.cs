using System.Buffers.Binary;

namespace TFM.Imaging.Iptc;

/// <summary>
/// Walks Photoshop image resource blocks, the container IPTC travels in: a JPEG's APP13 segment
/// after "Photoshop 3.0", or TIFF tag 34377. Each resource is a four character signature
/// ("8BIM"), a two byte identifier, a Pascal string name padded to an even length, a four byte
/// data length, and the data padded to an even length (Photoshop file format specification,
/// "Image Resource Blocks").
/// </summary>
internal ref struct PhotoshopResources(ReadOnlySpan<byte> data)
{
    /// <summary>The identifier of the resource that holds the IPTC-IIM datasets.</summary>
    public const ushort IptcId = 0x0404;

    /// <summary>The identifier of the resource holding the MD5 of the IPTC datasets, by which Photoshop tells whether they changed.</summary>
    public const ushort IptcDigestId = 0x0425;

    private readonly ReadOnlySpan<byte> _data = data;
    private int _next;

    /// <summary>What a JPEG APP13 segment holding image resources starts with.</summary>
    public static ReadOnlySpan<byte> App13Prefix => "Photoshop 3.0\0"u8;

    /// <summary>The current resource's identifier.</summary>
    public ushort Id { get; private set; }

    /// <summary>Where the current resource starts, at its signature.</summary>
    public int ResourceStart { get; private set; }

    /// <summary>Where the current resource's data starts.</summary>
    public int DataStart { get; private set; }

    /// <summary>The length of the current resource's data, without its padding.</summary>
    public int DataLength { get; private set; }

    /// <summary>Where the current resource ends, after its padding.</summary>
    public readonly int ResourceEnd => Math.Min(DataStart + DataLength + (DataLength & 1), _data.Length);

    /// <summary>Moves to the next resource. Returns <see langword="false"/> at the end, or at one that does not fit.</summary>
    public bool MoveNext()
    {
        int pos = _next;
        if (pos + 12 > _data.Length)
            return false;

        int nameLength = _data[pos + 6];
        int afterName = pos + 6 + ((1 + nameLength + 1) & ~1);
        if (afterName + 4 > _data.Length)
            return false;

        uint length = BinaryPrimitives.ReadUInt32BigEndian(_data[afterName..]);
        if (length > (uint)(_data.Length - afterName - 4))
            return false;

        Id = BinaryPrimitives.ReadUInt16BigEndian(_data[(pos + 4)..]);
        ResourceStart = pos;
        DataStart = afterName + 4;
        DataLength = (int)length;
        _next = ResourceEnd;
        return true;
    }

    /// <summary>The data of the first resource with this identifier, as a range of <paramref name="data"/>.</summary>
    public static bool TryFind(ReadOnlySpan<byte> data, ushort id, out int start, out int length)
    {
        var resources = new PhotoshopResources(data);
        while (resources.MoveNext())
        {
            if (resources.Id == id)
            {
                start = resources.DataStart;
                length = resources.DataLength;
                return true;
            }
        }

        start = length = 0;
        return false;
    }

    /// <summary>One resource with no name: "8BIM", the identifier, an empty Pascal string, the length and the data, padded to even.</summary>
    public static byte[] Wrap(ushort id, ReadOnlySpan<byte> data)
    {
        var resource = new byte[12 + data.Length + (data.Length & 1)];
        "8BIM"u8.CopyTo(resource);
        BinaryPrimitives.WriteUInt16BigEndian(resource.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32BigEndian(resource.AsSpan(8), (uint)data.Length);
        data.CopyTo(resource.AsSpan(12));
        return resource;
    }
}
