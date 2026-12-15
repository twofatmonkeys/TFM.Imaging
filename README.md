# TFM.Imaging

Pure managed image decoding for .NET: JPEG, PNG, GIF, TIFF, WebP and BMP, with EXIF. Built for PDF
output and Blazor WebAssembly. No package dependencies, no native code, no `unsafe`.

## Install

```
dotnet add package TFM.Imaging
```

Published to [nuget.org](https://www.nuget.org/packages/TFM.Imaging) and to GitHub Packages under
`twofatmonkeys`. Targets `net8.0` and `net10.0`.

## Usage

```csharp
using TFM.Imaging;

using DecodedImage image = ImageDecoder.Decode(File.ReadAllBytes("photo.png"));
```

`ImageDecoder.Decode` detects the format from the data (`ImageDecoder.DetectFormat` does that on
its own). It is static, stateless and safe to call concurrently.

## The result

`DecodedImage` holds the image in the layout of a PDF image stream:

| Member | Content |
|---|---|
| `Width`, `Height` | Size in pixels. |
| `Colour` | `Grey`, `Rgb`, `Cmyk` or `Indexed`, as the source stores it. |
| `BitsPerComponent` | 1, 2, 4 or 8, as the source stores it. 16-bit sources are reduced to 8. |
| `Pixels`, `Stride` | Packed rows, top first, most significant bits first. |
| `Palette` | RGB triplets, for `Indexed`. |
| `Alpha` | One byte per pixel. Empty when every pixel is opaque. |
| `ColourKey` | Single colour transparency (PNG `tRNS`, GIF transparent index), as a PDF `/Mask` range. |
| `Encoded` | The source data, undecoded, when a PDF can embed it as is (below). `Pixels` is then empty. |
| `Resolution` | Declared resolution, or unknown. |
| `Exif` | EXIF entries, or null. |

Nothing is expanded: grey stays grey, a palette stays a palette, 1-bit stays 1-bit.

Buffers are rented from `ArrayPool<byte>.Shared`; dispose the image when done. Encoded JPEG, and
PNG data held in one IDAT chunk, is a slice of the memory passed in, so keep that memory unchanged
while the image is in use.

## Encoded pass-through

These come back in `Encoded` rather than decoded, with no decompression:

| Source | Kind | PDF filter |
|---|---|---|
| Any supported JPEG | `Jpeg` | `DCTDecode`. `InvertedCmyk` marks Adobe CMYK (`/Decode [1 0 1 0 1 0 1 0]`). |
| PNG, not interlaced, 8 bits or fewer, grey, RGB or palette, no alpha channel | `PngDeflate` | `FlateDecode`, `/Predictor 15` |
| TIFF CCITT Group 3 or 4 in one strip or tile | `Ccitt` | `CCITTFaxDecode`, parameters in `Encoded.Ccitt` |

Set `ImageDecodeOptions.AllowEncoded = false` to decode PNG and TIFF instead. JPEG samples are
never decoded.

## Formats

| Format | Supported | Not supported |
|---|---|---|
| JPEG | Baseline, extended sequential and progressive Huffman (SOF0, SOF1, SOF2); 8-bit; 1, 3 or 4 components; JFIF density; EXIF. Headers only. | Arithmetic coding, lossless, hierarchical, 12-bit, height in a DNL segment. |
| PNG | Every colour type and bit depth; Adam7; all filters; `PLTE`, `tRNS`, `pHYs`, `eXIf`. | Unknown critical chunks. CRCs are not checked. |
| GIF | 87a and 89a; first frame; interlaced; global and local colour tables; transparency. Truncated data decodes with the rest filled. | Later frames. |
| TIFF | First page; classic and BigTIFF; both byte orders; strips and tiles; chunky and planar; none, LZW, Deflate, PackBits, CCITT modified Huffman, Group 3, Group 4; horizontal predictor; grey (both polarities), RGB, palette, CMYK, YCbCr without subsampling; 1 to 16 bits per sample; associated and unassociated alpha; fill order 2; EXIF. | JPEG compression, floating point and 32-bit samples, floating point predictor, subsampled YCbCr, 16-bit palettes, RGB or CMYK below 8 bits, CIELab. |
| WebP | Lossy (VP8, bit-exact with libwebp 1.6.0); lossless (VP8L); alpha; extended format; first frame of an animation; EXIF, including resolution. | Later frames. ICC profiles and XMP are skipped. |
| BMP | Windows core, info and V2 to V5 headers; OS/2 1.x and 2.x headers; 1, 2, 4 and 8-bit palettes; 16, 24 and 32-bit, default or bit-field channel layouts, with alpha; RLE4, RLE8 and OS/2 RLE24; bottom-up and top-down. Truncated data decodes with the rest transparent. | Embedded JPEG and PNG (`BI_JPEG`, `BI_PNG`), OS/2 Huffman 1D, 64 bits per pixel, CMYK. Colour profiles are skipped. |

A still lossless WebP whose last transform is colour indexing comes back `Indexed`. A 32-bit BMP
whose alpha bytes are all zero is opaque, and pixels an RLE BMP skips are transparent, as browsers
show them.

## Errors and limits

Every failure is an `ImagingException` with a `Kind`: `Unsupported`, `Corrupt` or
`LimitExceeded`. No other exception escapes a decoder, whatever the input.

`ImageDecodeOptions` (the defaults suit untrusted input):

| Option | Default | |
|---|---|---|
| `MaxPixels` | 100,000,000 | Checked from the header, before allocating. |
| `MaxDecodedBytes` | 1 GiB | Samples, alpha and working buffers together. |
| `AllowEncoded` | `true` | Return pass-through data where possible. |
| `ReadExif` | `true` | Read EXIF metadata. |

```csharp
var options = new ImageDecodeOptions { MaxPixels = 40_000_000, MaxDecodedBytes = 256L << 20 };

try
{
    using var image = ImageDecoder.Decode(upload, options);
}
catch (ImagingException ex)
{
    // ex.Kind, ex.Format, ex.Message
}
```

## EXIF

`DecodedImage.Exif` holds the primary, EXIF and GPS directories, by tag name (`Make`, `FNumber`,
`GPSLatitude`). `ExifData.TryGetGpsPosition` returns signed decimal degrees and
`ExifData.TryGetResolution` the declared resolution. `ExifReader.Read` reads a raw EXIF block.

## Performance

Decoding to samples is faster than SixLabors.ImageSharp 3.1.12 on every PNG, GIF, TIFF, WebP and BMP
file in the benchmark corpus. JPEG and other pass-through images take microseconds. Figures in
[docs/benchmarks.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/benchmarks.md); harness and corpus in
[benchmarks/](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/benchmarks/README.md).

## Documentation

- [docs/benchmarks.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/benchmarks.md): decode and end-to-end results against ImageSharp
- [docs/conventions.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/conventions.md): layout, naming, project properties
- [docs/versioning.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/versioning.md): the `MAJOR.YY.DDD.N` schema
- [docs/publishing.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/publishing.md): feeds, credentials, releases
- [AGENTS.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/AGENTS.md): architecture and rules for contributors

## Licence

MIT. See [LICENSE.txt](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/LICENSE.txt). The WebP decoder ports parts of libwebp (BSD 3-Clause); its
licence and patent grant are in [THIRD-PARTY-NOTICES.txt](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/THIRD-PARTY-NOTICES.txt).

Made by [Two Fat Monkeys](https://twofatmonkeys.com).
