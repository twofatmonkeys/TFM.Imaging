namespace TFM.Imaging.Tests;

/// <summary>
/// What the robustness tests do to a file and with it: damage it, then put it through every entry
/// point that reads untrusted bytes. Shared with tests/TFM.Imaging.Stress, which runs the same
/// thing for far longer and with other seeds, so the two cannot drift apart.
/// </summary>
internal static class Fuzz
{
    private static readonly ImageDecodeOptions Limits = new() { MaxPixels = 4_000_000, MaxDecodedBytes = 64L << 20 };

    private static readonly RenderOptions Thumbnail = new()
    {
        Resize = new ResizeOptions { Width = 16, Height = 16 },
        Decode = Limits
    };

    private static readonly RenderOptions ThumbnailWithMetadata = Thumbnail with { Metadata = MetadataKinds.All };

    /// <summary>A copy of the file cut short, with bits flipped, with a run of noise, or with a marker byte planted.</summary>
    public static byte[] Mutate(byte[] original, Random random)
    {
        // An empty file has nothing to flip or truncate; decoding it as it is still has to fail cleanly.
        if (original.Length == 0)
            return original;

        switch (random.Next(4))
        {
            case 0:
                return original[..random.Next(original.Length)];
            case 1:
            {
                var copy = (byte[])original.Clone();
                int flips = 1 + random.Next(8);
                for (int f = 0; f < flips; f++)
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                return copy;
            }
            case 2:
            {
                var copy = (byte[])original.Clone();
                int at = random.Next(copy.Length);
                int run = Math.Min(copy.Length - at, 1 + random.Next(16));
                random.NextBytes(copy.AsSpan(at, run));
                return copy;
            }
            default:
            {
                var copy = (byte[])original.Clone();
                int at = random.Next(Math.Max(1, copy.Length - 4));
                copy[at] = 0xFF;
                if (at + 1 < copy.Length)
                    copy[at + 1] = (byte)random.Next(256);
                return copy;
            }
        }
    }

    /// <summary>
    /// Puts a damaged file through the header reader, the decoder, the metadata reader and
    /// everything parsed on demand behind it, the rewriter, and by turns the working-pixel path
    /// and the renderer with and without metadata. Each may refuse the file with an <see cref="ImagingException"/>,
    /// which is swallowed here; anything else is a defect and is left to escape.
    /// </summary>
    public static void Exercise(byte[] mutated, int round)
    {
        ImageDecoder.TryIdentify(mutated, out _);
        try
        {
            using var decoded = ImageDecoder.Decode(mutated, Limits);
        }
        catch (ImagingException)
        {
        }

        if (ImageDecoder.TryReadMetadata(mutated, out var metadata))
        {
            Touch(metadata);
            try
            {
                switch (round % 3)
                {
                    case 0: MetadataRewriter.Strip(mutated); break;
                    case 1: MetadataRewriter.Strip(mutated, MetadataKinds.Gps); break;
                    default: MetadataRewriter.Rewrite(mutated, metadata); break;
                }
            }
            catch (ImagingException)
            {
            }
        }

        try
        {
            switch (round % 4)
            {
                case 0 or 2:
                    using (var pixels = ImageDecoder.DecodePixels(mutated, Limits))
                    using (pixels.Orient())
                    {
                    }

                    break;
                case 1:
                    ImageRenderer.Render(mutated, Thumbnail);
                    break;
                default:
                    ImageRenderer.Render(mutated, ThumbnailWithMetadata);
                    break;
            }
        }
        catch (ImagingException)
        {
        }
    }

    /// <summary>Asks for everything that is worked out on first use, so that it is worked out on damaged data too.</summary>
    private static void Touch(ImageMetadata metadata)
    {
        if (metadata.Exif is { } exif)
        {
            _ = exif.Gps;
            _ = exif.DateTimeOriginal;
            _ = exif.DateTimeDigitised;
            _ = exif.DateTimeModified;
            _ = exif.ColourSpace;
            foreach (var entry in exif)
                _ = entry.Description;
        }

        if (metadata.Xmp is { } xmp)
        {
            foreach (var property in xmp.Properties)
                _ = property.Path;
            _ = xmp.Title;
            _ = xmp.CreateDate;
        }

        if (metadata.IccProfile is { } profile)
        {
            _ = profile.Description;
            _ = profile.Copyright;
            _ = profile.WellKnown;
            _ = profile.Created;
        }

        if (metadata.Iptc is { } iptc)
            _ = iptc.DateCreated;
    }
}
