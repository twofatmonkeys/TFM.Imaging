# TFM.Imaging

Fast, pure managed image decoding for JPEG, PNG, GIF, TIFF and WebP, with EXIF, built for PDF
output and Blazor WebAssembly. No package dependencies and no native code.

## Install

```
dotnet add package TFM.Imaging
```

Published to GitHub Packages under the `twofatmonkeys` organisation, so the feed must be
configured and authenticated. See [docs/publishing.md](docs/publishing.md).

## Target frameworks

`net8.0` and `net10.0`.

## Usage

```csharp
using TFM.Imaging;

byte[] file = File.ReadAllBytes("photo.png");

try
{
    using DecodedImage image = ImageDecoder.Decode(file);

    // image.Width, image.Height, image.Colour (Grey, Rgb, Cmyk, Indexed), image.BitsPerComponent
    // image.Pixels   - packed rows, image.Stride bytes each, at the image's own bit depth
    // image.Alpha    - one byte per pixel, empty when the image is opaque
    // image.Palette  - RGB triplets for an Indexed image
    // image.ColourKey - single colour transparency (a PNG tRNS or GIF transparent index)
    // image.Encoded  - the data still encoded, when it can be used as is (see below)
    // image.Resolution, image.Exif
}
catch (ImagingException ex) when (ex.Kind == ImagingErrorKind.Unsupported)
{
    // A valid image using a feature this library does not decode.
}
```

### What comes back

The result is laid out the way a PDF image stream holds an image, so a PDF writer copies bytes
rather than converting pixels:

- Images keep their own colour model and bit depth: a 1-bit image stays 1-bit, grey stays grey, a
  palette stays a palette. Nothing is expanded to RGB. Sixteen bit images are reduced to 8.
- Alpha is a separate 8-bit plane, and only present when some pixel is not opaque. Single colour
  transparency is a `ColourKey` instead, which a PDF writes as a `/Mask` array.
- Where a PDF can embed the original encoding, the image comes back still encoded in
  `DecodedImage.Encoded`, with no decompression at all: every JPEG (DCTDecode), a PNG without
  alpha or interlacing (FlateDecode with PNG predictors), and CCITT fax TIFF in one strip
  (CCITTFaxDecode). Set `ImageDecodeOptions.AllowEncoded = false` to get samples instead (except
  JPEG, which this library never decodes).

`DecodedImage` holds buffers rented from `ArrayPool<byte>.Shared`; dispose it when done. Encoded
JPEG and single-chunk PNG data is a slice of the memory you passed in, not a copy, so keep that
memory unchanged while the result is in use.

### Untrusted input

Every failure is an `ImagingException` with a `Kind` of `Unsupported`, `Corrupt` or
`LimitExceeded`; nothing else escapes a decoder. `ImageDecodeOptions` limits the pixel count and
the decoded size, checked from the header before anything is allocated:

```csharp
var options = new ImageDecodeOptions { MaxPixels = 40_000_000, MaxDecodedBytes = 256L << 20 };
using var image = ImageDecoder.Decode(upload, options);
```

### EXIF

`DecodedImage.Exif` lists the primary, EXIF and GPS directory entries by name ("Make",
"FNumber", "GPSLatitude"). `ExifData.TryGetGpsPosition` gives signed decimal degrees.
`ExifReader.Read` reads a raw EXIF block on its own.

## Performance

Measured against SixLabors.ImageSharp in [docs/benchmarks.md](docs/benchmarks.md). The harness and
corpus are in [benchmarks/](benchmarks/README.md).

## Documentation

- [docs/conventions.md](docs/conventions.md) - layout, naming, project properties
- [docs/versioning.md](docs/versioning.md) - the `MAJOR.YY.DDD.N` schema
- [docs/publishing.md](docs/publishing.md) - feeds, credentials, releases

## Licence

MIT. See [LICENSE.txt](LICENSE.txt). The WebP decoder is a port of libwebp, whose BSD 3-Clause
licence is included beside it.
