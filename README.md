# TFM.Imaging

Pure managed image decoding, resizing, encoding and metadata for .NET: reads JPEG, PNG, GIF, TIFF,
WebP, BMP and ICO; writes JPEG, PNG and WebP; reads and writes EXIF, GPS, XMP, ICC colour profiles
and IPTC, and reads them from HEIC and AVIF too. Built for PDF output, server-side image pipelines
and Blazor WebAssembly. No package dependencies, no native code, no `unsafe`.

```csharp
// An upload to a 400 pixel thumbnail, upright, as JPEG:
RenderedImage thumb = ImageRenderer.Render(upload, new RenderOptions { Resize = new ResizeOptions { Width = 400, Height = 400 } });
```

## Install

```
dotnet add package TFM.Imaging
```

Published to [nuget.org](https://www.nuget.org/packages/TFM.Imaging) and to the private Forgejo
package registry at `git.twofatmonkeys.com` under `twofatmonkeys`. Targets `net8.0`, `net9.0`, `net10.0` and `net11.0`.

## Usage

```csharp
using TFM.Imaging;

byte[] upload = File.ReadAllBytes("photo.jpg");
using DecodedImage image = ImageDecoder.Decode(upload);
```

| To | Call |
|---|---|
| Check what a file is, and its size, without decoding | `ImageDecoder.Identify`, `TryIdentify` |
| Read a file's metadata without decoding | `ImageDecoder.ReadMetadata`, `TryReadMetadata` |
| Strip or replace a file's metadata without re-encoding it | `MetadataRewriter.Strip`, `Rewrite` |
| Embed an image in a PDF (pass-through where possible) | `ImageDecoder.Decode`, returning `DecodedImage` |
| Process pixels: orient, crop, resize, flatten | `ImageDecoder.DecodePixels`, returning `PixelImage` |
| Write JPEG, PNG or WebP | `ImageEncoder` |
| Upload to thumbnail or rendition in one call | `ImageRenderer.Render` |

Input is a `ReadOnlyMemory<byte>` holding the whole file (a `byte[]` converts); read a stream into
memory first. The format is detected from the data (`ImageDecoder.DetectFormat` does that on its
own), never from a file name. Every entry point is static, stateless and safe to call concurrently.

## Reading the headers only

```csharp
ImageInfo info = ImageDecoder.Identify(upload);          // throws ImagingException
if (!ImageDecoder.TryIdentify(upload, out var probe)) { /* not an image this library reads */ }

// info.Format, info.Width, info.Height (as stored), info.Orientation (TopLeft when the file records none),
// info.DisplayWidth, info.DisplayHeight (once upright), info.SwapsAxes, info.PixelCount
```

`Identify` reads no pixels and applies no limit, so the size can be checked or reported before
deciding to decode. Headers `Decode` would reject throw here too.

## Working pixels

```csharp
using PixelImage pixels = ImageDecoder.DecodePixels(upload);   // any format, never encoded
using PixelImage upright = pixels.Orient();                    // applies the EXIF orientation
using PixelImage opaque = upright.Flatten(RgbColour.White);    // alpha onto white, Rgb8
using PixelImage square = opaque.Crop(0, 0, 100, 100);
```

`PixelImage` holds 8 bits per sample, packed rows, top first, in one of three layouts: `Grey8`,
`Rgb8` or `Rgba8` (straight alpha). `DecodePixels` gives `Grey8` for an opaque grey image, `Rgb8`
for any other opaque image and `Rgba8` when there is an alpha plane or a colour key; palettes are
looked up and CMYK is converted naively (255 minus ink plus black, not colour managed).
`DecodedImage.ToPixels` does the same for an image already decoded.

| Member | |
|---|---|
| `Orientation` | From EXIF; `Orient()` applies it and the result is `TopLeft`. `Orient(orientation)` applies a given one. |
| `ConvertTo(layout, background)` | Removing alpha composites onto the background (white by default); colour to grey uses BT.601 weights. |
| `Flatten(background)` | `ConvertTo(Rgb8, background)`. |
| `Crop(x, y, width, height)` | In stored coordinates; orient first to crop what the viewer sees. |
| `Resize(options)` | Below. |

Every operation returns a new image and leaves the source for its owner to dispose. Pixels live in
buffers rented from `ArrayPool<byte>.Shared`, so dispose each image (a `using` declaration, as above)
or the buffer is never returned to the pool.

## Resizing

```csharp
using PixelImage thumb = upright.Resize(new ResizeOptions { Width = 400, Height = 400 });                       // fit inside, never enlarge
using PixelImage tile = upright.Resize(new ResizeOptions { Width = 300, Height = 300, Fit = FitMode.Crop });    // fill, trim the overflow
using PixelImage card = upright.Resize(new ResizeOptions { Width = 300, Height = 200, Fit = FitMode.Pad, Background = RgbColour.White });
```

| Fit | Result |
|---|---|
| `Max` (default) | Fits inside the box, keeping the aspect ratio. A width or height of 0 leaves that side unbounded. Never enlarges unless `AllowUpscale`. |
| `Crop` | Covers the box and trims the overflow equally from both sides. Always the box size. |
| `Pad` | Fits inside and centres the image on `Background`, or on transparency when that is null. Always the box size. |
| `Exact` | Stretches to the box. |

Sizes are rounded to the nearest pixel (ties to even) and are at least 1. Filters: `Auto`
(bicubic when reducing, bilinear when enlarging), `Box`, `Bilinear`, `Bicubic`, `Lanczos3`. The
filter widens with the reduction, so a large reduction averages every source pixel instead of
sampling a few: no aliasing, no mipmaps. The arithmetic follows Pillow's `Image.resize`, within 1
per sample. Alpha is premultiplied for filtering. Resampling is in encoded sRGB, not linear light,
as in Pillow and SkiaSharp.

## Encoding

```csharp
byte[] jpeg = ImageEncoder.EncodeJpeg(pixels, new JpegEncodeOptions { Quality = 85 });
byte[] png = ImageEncoder.EncodePng(pixels);
byte[] webp = ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Quality = 80 });          // lossy
byte[] exact = ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Lossless = true });     // lossless
byte[] small = ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Lossless = true, HigherEffort = true });  // slower, smaller
ImageEncoder.EncodeJpeg(pixels, stream);                       // or straight to a stream
byte[] any = ImageEncoder.Encode(pixels, ImageFormat.Png, 85);  // format chosen at run time
```

| Format | Output |
|---|---|
| JPEG | Baseline, JFIF, standard tables. `Quality` 1 to 100 (default 85) on the IJG scale libjpeg, Pillow and SkiaSharp use; `Subsampling` 4:2:0 (default) or 4:4:4; one component for grey. Transparency is flattened onto `Background` (default white). The file is byte for byte what libjpeg-turbo writes at the same settings. |
| PNG | 8-bit grey, RGB or RGBA as the image holds it, each row with its best filter, deflated at `Compression` Fastest, Balanced (default) or Smallest. Lossless. On .NET 9 and later Fastest is zlib level 2 (about 9% above Balanced in under half its deflate time); the net8.0 build uses the BCL's preset level. The levels trade time for size on typical images, but sizes are not guaranteed to be ordered: on some images Fastest is smaller than Balanced, or Smallest larger. |
| WebP lossless | `Lossless = true`: VP8L in the simple format (the extended format when metadata is written with it), alpha when any pixel uses it, every pixel kept exactly (the colour of transparent pixels too). By default it encodes at the effort SkiaSharp uses, libwebp's method 0; `HigherEffort = true` is libwebp's own default, method 4, which takes four to five times as long on a photograph for a file about a sixth smaller (more on flat artwork). `Quality` 1 to 100 (default 80) trades time for size as in libwebp, mostly with `HigherEffort`. The file is byte for byte what libwebp 1.6.0 writes at the same quality and method with `exact` set. |
| WebP lossy | The default. VP8 as libwebp 1.6.0 writes it at the same quality and method 3, the effort SkiaSharp uses, or method 4 (libwebp's default) with `HigherEffort = true`; the two take the same time and differ in size by a percent or so (with transparency, `HigherEffort` may code the alpha plane twice to keep the smaller). The frame is, on every case tested, byte for byte libwebp's. An image with transparency gets its alpha plane in an ALPH chunk, kept exactly, filtered and compressed as libwebp does by default (the chunk is byte for byte libwebp's), and its colour is treated as libwebp treats it without `exact`: chroma is averaged weighted by alpha, so colour hidden under transparency does not bleed into visible edges, and fully transparent areas are flattened, so the colour under alpha 0 is not kept (use `Lossless` to keep it). The one difference from libwebp's file is the size field of an odd-length `VP8 ` chunk, which libwebp writes one higher to count the pad byte. `Quality` 1 to 100, default 80. |

No encoder writes metadata unless it is given some (`Metadata` on each options record; see
"Writing metadata into a file" below): by default there is no EXIF, GPS, XMP or colour profile,
so nothing about where or with what a photo was taken carries over. A JPEG side over 65,535
pixels, or a WebP side over 16,383, is `LimitExceeded`; a format this library cannot write is
`Unsupported`. `Encode(pixels, format,
quality)` uses the defaults apart from quality, which PNG ignores, and writes lossy WebP. The
`byte[]` overloads allocate only the returned array; the stream overloads write as they go.

## One call: ImageRenderer

```csharp
RenderedImage result = ImageRenderer.Render(upload, new RenderOptions
{
    Resize = new ResizeOptions { Width = 1280, Height = 1280 },   // the box, as the viewer sees the image
    Format = ImageFormat.Jpeg,                                    // or Png, or WebP (lossy, alpha kept)
    Quality = 80,
    WebPHigherEffort = false,                                     // WebP only: true is slower and a little smaller
    Background = RgbColour.White,                                 // what transparency becomes in JPEG
    Decode = new ImageDecodeOptions { MaxPixels = 50_000_000 },
    Metadata = MetadataKinds.IccProfile,                          // what to carry over; None by default
});
// result.Bytes, result.Width, result.Height, result.Format
```

Reads the headers, decodes (a JPEG at 1/2, 1/4 or 1/8 when the result is that much smaller),
resizes, turns the image upright, flattens transparency when the format has none, and encodes. The
box applies to the upright image. Defaults: JPEG at quality 85, no resize when `Resize` is null.
It writes JPEG at 4:2:0, PNG at `Balanced` and WebP lossy only. It is a composition of the calls
above, which can be used directly for anything it does not cover (lossless WebP, a PNG
compression level, 4:4:4 JPEG, several sizes from one decode).

## Decoding at a smaller size

```csharp
var options = new ImageDecodeOptions { TargetSize = new ImageSize(400, 400) };
using PixelImage pixels = ImageDecoder.DecodePixels(photo, options);   // a 4032 x 3024 JPEG comes back 1008 x 756
```

`TargetSize` is the size, in stored pixels, the result will be scaled down to. JPEG then decodes at
1/2, 1/4 or 1/8 through smaller inverse DCTs, picking the largest reduction that keeps both sides
at least that big, which is much faster than decoding at full size and discarding most of it.
Other formats ignore it.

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

Set `ImageDecodeOptions.AllowEncoded = false` to decode every format instead, JPEG included.
`DecodePixels` always decodes.

## Formats

| Format | Supported | Not supported |
|---|---|---|
| JPEG | Baseline, extended sequential and progressive Huffman (SOF0, SOF1, SOF2); 8-bit; grey, YCbCr, RGB, CMYK and YCCK; any sampling factors 1 to 4 in whole ratios; restart intervals; reduced-size decoding at 1/2, 1/4, 1/8; JFIF density; EXIF. Samples identical to libjpeg-turbo's default decode (accurate integer IDCT, fancy upsampling). | Arithmetic coding, lossless, hierarchical, 12-bit, height in a DNL segment. Missing Huffman tables (Motion JPEG frames) and data ending before the end of image marker are corrupt. |
| PNG | Every colour type and bit depth; Adam7; all filters; `PLTE`, `tRNS`, `pHYs`, `eXIf`. | Unknown critical chunks. CRCs are not checked. |
| GIF | 87a and 89a; first frame; interlaced; global and local colour tables; transparency. Truncated data decodes with the rest filled. | Later frames. |
| TIFF | First page; classic and BigTIFF; both byte orders; strips and tiles; chunky and planar; none, LZW, Deflate, PackBits, CCITT modified Huffman, Group 3, Group 4; horizontal predictor; grey (both polarities), RGB, palette, CMYK, YCbCr without subsampling; 1 to 16 bits per sample; associated and unassociated alpha; fill order 2; EXIF. | JPEG compression, floating point and 32-bit samples, floating point predictor, subsampled YCbCr, 16-bit palettes, RGB or CMYK below 8 bits, CIELab. |
| WebP | Lossy (VP8, bit-exact with libwebp 1.6.0); lossless (VP8L); alpha; extended format; first frame of an animation; EXIF, including resolution. | Later frames. |
| BMP | Windows core, info and V2 to V5 headers; OS/2 1.x and 2.x headers; 1, 2, 4 and 8-bit palettes; 16, 24 and 32-bit, default or bit-field channel layouts, with alpha; RLE4, RLE8 and OS/2 RLE24; bottom-up and top-down. Truncated data decodes with the rest transparent. | Embedded JPEG and PNG (`BI_JPEG`, `BI_PNG`), OS/2 Huffman 1D, 64 bits per pixel, CMYK. Colour profiles are skipped. |
| ICO | The largest image, the deepest on a tie; PNG images and BMP images (1 to 32-bit) with their AND mask as transparency. | Cursors (`.cur`), other images in the file. |
| HEIC, AVIF | The container only: format, size and orientation (`Identify`), and EXIF, XMP and the colour profile (`ReadMetadata`), wherever the items lie (file offsets, several extents, the `idat` box). | Decoding the picture: `Decode`, `DecodePixels` and `Render` throw `Unsupported`. Image sequences, grids as tiles. |

Not read at all: JPEG XL, SVG and other formats not in the table. They are `Unsupported`
(`DetectFormat` gives `Unknown`), so a caller can store or pass them on untouched.

The table is about pictures. Metadata is its own subject: `ImageDecoder.ReadMetadata` reads EXIF,
XMP, colour profiles and IPTC from these formats whatever the decoder does with the picture; see
"Metadata" below.

A still lossless WebP whose last transform is colour indexing comes back `Indexed`. A 32-bit BMP
whose alpha bytes are all zero is opaque, and pixels an RLE BMP skips are transparent, as browsers
show them. In an icon, a 32-bit image's own alpha wins over its AND mask, as Windows draws it.

Orientation is read from JPEG and WebP EXIF, the PNG `eXIf` chunk, the TIFF Orientation tag and,
for HEIC and AVIF, the container's own turn and mirror properties. Decoding never applies it:
pixels come back as stored, and `PixelImage.Orient()` turns them.

## Errors and limits

Every failure is an `ImagingException` with a `Kind`: `Unsupported`, `Corrupt` or
`LimitExceeded`. No other exception escapes a decoder, `Identify`, `ReadMetadata`,
`DecodePixels`, `ImageRenderer.Render` or `MetadataRewriter`, whatever the input bytes (tested
with 300 mutations of every fixture on every build, and with a stress tool for much longer runs). Encoders throw it only for a side over the format's limit or a format they cannot
write, and `DecodedImage.ToPixels` when the working pixels would not fit in one buffer. Mistakes in
the calling code (a crop outside the image, quality outside 1 to 100, an undefined layout, using a
disposed image) are `ArgumentException`, `InvalidOperationException` or `ObjectDisposedException`.

`ImageDecodeOptions` (the defaults suit untrusted input):

| Option | Default | |
|---|---|---|
| `MaxPixels` | 100,000,000 | Checked from the header, before allocating. |
| `MaxDecodedBytes` | 1 GiB | Samples, alpha and working buffers together. `DecodePixels` also checks the working pixels against it. |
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

`DecodedImage.Exif`, and `ImageMetadata.Exif` from `ReadMetadata`, hold the entries of the EXIF
block by tag name (`Make`, `FNumber`, `GPSLatitude`): the primary, EXIF and GPS directories, then
the interoperability directory and the thumbnail's. `ExifData.Orientation` gives the orientation
(`TopLeft` when missing or invalid), `ExifData.TryGetGpsPosition` signed decimal degrees and
`ExifData.TryGetResolution` the declared resolution. `ExifReader.Read` reads a raw EXIF block.

```csharp
ExifData exif = ImageDecoder.ReadMetadata(upload).Exif!;

GpsData? place = exif.Gps;                    // Latitude, Longitude, Altitude, Timestamp (UTC), Speed (km/h), ...
DateTimeOffset? taken = exif.DateTimeOriginal;
ExifColourSpace space = exif.ColourSpace;     // Srgb, AdobeRgb, Uncalibrated, Unknown
ReadOnlyMemory<byte> thumbnail = exif.Thumbnail;   // a small JPEG, or empty

foreach (ExifEntry entry in exif)
    Console.WriteLine($"{entry.Directory} {entry.Name}: {entry.Description}");   // "Exif FNumber: f/2.8"
```

| `ExifEntry` | |
|---|---|
| `Text` | The value of an ASCII entry. |
| `Numbers` | Numeric values as doubles, rationals divided out. |
| `Rationals` | Rational values exactly, numerator and denominator. |
| `Bytes` | The value as stored, for undefined and byte entries such as `MakerNote` (up to 1 MiB). |
| `Description` | The value as a person reads it: `1/250 sec`, `Flash fired, auto`, `Rotate 90 CW`. |

The directories are `Primary`, `Exif`, `Gps`, `Interop` and `Thumbnail`. The thumbnail's entries
reuse the primary directory's names for a different image, so `Find(name)` passes over them; use
`Find(tag, ExifDirectory.Thumbnail)`. A date's offset from UTC comes from the file's OffsetTime
tag; most files have none, and the offset is then zero, meaning unknown, not UTC.

## Metadata

```csharp
ImageMetadata metadata = ImageDecoder.ReadMetadata(upload);     // no pixels decoded
if (metadata.Exif is { } exif && exif.TryGetGpsPosition(out double latitude, out double longitude)) { /* ... */ }

// Only what is asked for is read: here EXIF without its GPS directory.
var withoutPlace = ImageDecoder.ReadMetadata(upload, new MetadataReadOptions { Kinds = MetadataKinds.Exif });
```

`ReadMetadata` walks the container (JPEG, PNG, WebP, TIFF, GIF, HEIC, AVIF) and reads the blocks
it finds; a format that carries none gives `ImageMetadata.Empty`. The result holds its own copy
of everything, so the file's bytes need not be kept. A block too damaged to read, or larger than
`MetadataReadOptions.MaxBlockBytes` (16 MiB by default), is left out rather than failing the call;
only a container that cannot be walked throws. The kinds are `Exif`, `Gps`, `Xmp`, `IccProfile`
and `Iptc`.

| Kind | JPEG | PNG | WebP | TIFF | GIF | HEIC, AVIF |
|---|---|---|---|---|---|---|
| EXIF and GPS | yes | yes | yes | yes | | yes |
| XMP | yes | yes | yes | yes | yes | yes |
| ICC profile | yes | yes | yes | yes | | yes |
| IPTC | yes | yes | | yes | | |

The sections below say where each is found. Maker notes are carried as bytes, not decoded.

### Colour profiles

```csharp
IccProfile? profile = ImageDecoder.ReadMetadata(upload).IccProfile;
// profile.Description ("Display P3"), profile.ColourSpace (Rgb, Grey, Cmyk, ...), profile.Class,
// profile.Version, profile.RenderingIntent, profile.Tags, profile.Data (the bytes, to embed elsewhere)

if (profile?.WellKnown == IccWellKnownProfile.DisplayP3) { /* a wide-gamut image */ }
```

The profile is found in JPEG (APP2 segments, joined when it is split over several), PNG (`iCCP`,
inflated), WebP (`ICCP`) and TIFF (tag 34675). `IccProfile.TryParse` reads one from its own bytes.
`WellKnown` recognises sRGB, Display P3, Adobe RGB, ProPhoto RGB and Rec. 2020 from the profile's
colorants and tone curve, not from its name, so a renamed or unnamed profile is still recognised
and a linear-light profile with sRGB's primaries is not mistaken for sRGB. The library reads and
carries profiles; it does not convert pixels from one colour space to another.

### XMP

```csharp
XmpData? xmp = ImageDecoder.ReadMetadata(upload).Xmp;

string? title = xmp?.Title;                              // dc:title in the default language
string? german = xmp?.GetLocalisedText(XmpNamespaces.Dc, "title", "de");
IReadOnlyList<string> keywords = xmp?.Keywords ?? [];    // dc:subject
DateTimeOffset? created = xmp?.CreateDate;

foreach (XmpProperty property in xmp?.Properties ?? [])
    Console.WriteLine(property);                         // "dc:title (Alt, 3)", "xmp:Rating = 4"
```

The packet is found in JPEG (APP1, with Extended XMP joined to it), PNG (`iTXt`, compressed or
not), WebP (`XMP `), TIFF (tag 700) and GIF (the XMP application extension). `XmpData.Packet` is
the packet as stored; `XmpData.FromPacket` takes one from its own bytes. Nothing is parsed until
a property is asked for, so carrying a packet from one file to another costs no parsing.

`Properties` is the tree the packet describes, whichever of RDF's equivalent spellings it uses:
each `XmpProperty` has a `Namespace`, `Name`, `Kind` (`Simple`, `Struct`, `Bag`, `Seq`, `Alt`),
`Value` or `Children`, `Qualifiers` (such as `xml:lang`) and a `Path` in the usual notation
(`dc:title[1]`, `exif:Flash/exif:Fired`). `Find`, `GetText`, `GetLocalisedText` and `GetItems`
look properties up by namespace (`XmpNamespaces`) and name; `Title`, `Description`, `Creators`,
`Keywords`, `Rights`, `CreatorTool`, `Rating`, `CreateDate` and `ModifyDate` are the common ones.

The XML is read by the library's own reader, which accepts what a packet uses and refuses the
rest: a document type declaration (and so any entity definition), an undefined entity, nesting
past 64 levels, more than 100,000 properties, a property in no namespace, or a name with
characters other than letters, digits, `.`, `-` and `_` make the packet unreadable. `IsReadable`
is then false and there are no properties, but `Packet` still holds the bytes. Whatever does read
can be rebuilt and written again.

### IPTC

```csharp
IptcData? iptc = ImageDecoder.ReadMetadata(upload).Iptc;

string? title = iptc?.ObjectName ?? iptc?.Headline;
string? caption = iptc?.Caption;
IReadOnlyList<string> keywords = iptc?.Keywords ?? [];

foreach (IptcEntry entry in (IEnumerable<IptcEntry>?)iptc ?? [])
    Console.WriteLine(entry);                            // "Caption = Boats at their moorings"
```

The IPTC-IIM datasets are found in JPEG (the Photoshop image resources of APP13, joined when they
run over several segments), TIFF (tag 33723, or the image resources of tag 34377) and PNG (the
"Raw profile type iptc" text chunk that ImageMagick writes, plain or compressed). `IptcData.Read`
reads a block of datasets from its own bytes, and `Data` is the block to carry elsewhere. Each
`IptcEntry` has its `Record`, `DataSet`, `Name`, `Bytes` and `Text`; `ObjectName`, `Headline`,
`Caption`, `Keywords`, `Bylines`, `CopyrightNotice`, `Credit`, `City`, `Country` and `DateCreated`
are the common ones.

IIM text has no fixed character set: a block that declares UTF-8 is read as UTF-8; one that
declares nothing is read as UTF-8 when all its text is valid UTF-8, and as Latin-1 otherwise.

### HEIC and AVIF

Phones upload HEIC, and browsers AVIF. This library does not decode either picture, but it reads
their container, so an upload can be recognised, sized and stripped of or indexed by its metadata
without a native codec:

```csharp
ImageInfo info = ImageDecoder.Identify(upload);          // Format Heif or Avif, Width, Height, Orientation
ImageMetadata metadata = ImageDecoder.ReadMetadata(upload);   // Exif, Xmp, IccProfile
```

The orientation `Identify` reports is the container's own (its `irot` and `imir` properties), as
the format requires; a HEIF file's EXIF orientation is to be ignored, and phones write both, so
`metadata.Exif.Orientation` may say something else. `Decode`, `DecodePixels` and `Render` throw
`ImagingException` with `Unsupported` for these formats.

### Building and changing metadata

Each kind has a builder, which starts empty or from what a file carries, and gives back the same
type reading gives:

```csharp
ImageMetadata read = ImageDecoder.ReadMetadata(upload);

ExifData exif = ExifBuilder.From(read.Exif!)                 // or new ExifBuilder()
    .SetText(0x013B, ExifDirectory.Primary, "Ada Example")    // Artist
    .SetOrientation(ImageOrientation.TopLeft)
    .SetDateTimeOriginal(DateTimeOffset.Now)
    .SetGpsPosition(-33.857, 151.215, altitude: 12)
    .RemoveDirectory(ExifDirectory.Thumbnail)
    .Build();
byte[] block = exif.ToBlock();                                // TIFF-structured, no "Exif\0\0" prefix

XmpData xmp = new XmpBuilder()
    .SetLocalised(XmpNamespaces.Dc, "title", "Harbour at dusk")
    .SetLocalised(XmpNamespaces.Dc, "title", "Hafen bei Dämmerung", "de")
    .SetItems(XmpNamespaces.Dc, "subject", ["harbour", "dusk"])
    .SetDate(XmpNamespaces.Xmp, "CreateDate", DateTimeOffset.Now)
    .Build();                                                 // xmp.Packet is the packet

IptcData iptc = new IptcBuilder()
    .Set(2, 5, "Harbour")                                     // ObjectName
    .SetKeywords(["harbour", "dusk"])
    .Build();                                                 // iptc.Data is the datasets, UTF-8

ImageMetadata publishable = read.Without(MetadataKinds.Gps);  // the place gone from EXIF and XMP
```

- `ExifBuilder` sets entries by tag and directory (`SetText`, `SetShort`, `SetLong`, `SetRational`,
  `SetSignedRational`, `SetBytes`, `Set(entry)`), removes entries and directories, and has
  `SetOrientation`, `SetGpsPosition`, `SetDateTimeOriginal` and `SetThumbnail`. Entries this
  library has no name for, and the byte order, are kept when building from existing metadata. A
  maker note is written back at the offset it was read at whenever what precedes it has not
  grown, because makers address data inside it from the start of the block. EXIF text is Latin-1.
- `XmpBuilder` sets simple values, language alternatives, arrays and structures of simple
  fields by namespace and name, and copies whole properties (`Set(property)`) from another
  packet. It writes the canonical form of the specification. A packet that cannot be read cannot
  be edited; carry its `Packet` instead.
- `IptcBuilder` sets and adds datasets by record and number. The block it writes is UTF-8 and
  declares it; Latin-1 text read from a file is converted.
- `ImageMetadata.Without(kinds)` takes kinds out. `Gps` removes the EXIF GPS directory and the
  `exif:GPS...` properties XMP mirrors from it, and takes out XMP that cannot be read, since what
  it says cannot be checked.

### Writing metadata into a file

```csharp
// Encoding pixels: give the encoder the metadata.
ImageMetadata metadata = ImageDecoder.ReadMetadata(upload).Without(MetadataKinds.Gps);
byte[] jpeg = ImageEncoder.EncodeJpeg(pixels, new JpegEncodeOptions { Metadata = metadata });
byte[] png = ImageEncoder.EncodePng(pixels, new PngEncodeOptions { Metadata = metadata });
byte[] webp = ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Metadata = metadata });

// Rendering: say which kinds of the source's metadata to carry.
var rendition = ImageRenderer.Render(upload, new RenderOptions
{
    Resize = new ResizeOptions { Width = 1600, Height = 1600 },
    Metadata = MetadataKinds.IccProfile | MetadataKinds.Exif       // not Gps: the place stays behind
});
```

| | EXIF | XMP | ICC profile | IPTC |
|---|---|---|---|---|
| JPEG | APP1 | APP1, and Extended XMP when over 65,502 bytes | APP2, in parts when over 65,519 bytes | APP13 image resource |
| PNG | `eXIf` | `iTXt` | `iCCP` | "Raw profile type iptc" text chunk |
| WebP | `EXIF` | `XMP ` | `ICCP` | no place for it: left out |

With `Metadata` null, or with nothing in it a format can hold, a file is byte for byte what it is
without the option. Metadata does not touch the pixels: the same pixels decode with or without it.

An encoder writes metadata as it is given. `ImageRenderer` makes what it carries fit the result:
the orientation becomes upright, since the pixels were turned; recorded pixel sizes (EXIF, and
the `tiff:` and `exif:` properties XMP mirrors) become the result's; thumbnails, pictures of the
source, are dropped; a colour profile is dropped when it is not of the result's colour model (a
CMYK source rendered to RGB, a grey result with an RGB profile). The default is
`MetadataKinds.None`.

A JPEG segment holds 64 KiB, so what does not fit is split (XMP, profiles, IPTC) or, for EXIF,
written without its thumbnail. What still cannot fit (an EXIF block over a segment without a
thumbnail, an unreadable XMP packet over a segment) is an `ImagingException` with
`LimitExceeded`.

### Changing a file's metadata without re-encoding it

```csharp
byte[] clean = MetadataRewriter.Strip(upload);                        // all metadata gone
byte[] noPlace = MetadataRewriter.Strip(upload, MetadataKinds.Gps);   // only where it was taken

// Replace: the file gets exactly this metadata. To change one kind, start from what it has.
ImageMetadata current = ImageDecoder.ReadMetadata(upload);
XmpBuilder xmp = current.Xmp is { IsReadable: true } packet ? XmpBuilder.From(packet) : new XmpBuilder();
byte[] retitled = MetadataRewriter.Rewrite(upload, current with
{
    Xmp = xmp.SetLocalised(XmpNamespaces.Dc, "title", "Harbour at dusk").Build()
});
```

`MetadataRewriter` works on JPEG, PNG and WebP (anything else is `Unsupported`) and never touches
the picture: a JPEG from its first scan on, a PNG's image data chunks and a WebP's image chunks
are copied byte for byte, so nothing is decoded or recompressed and no quality is lost. There are
`Stream` overloads of both methods.

- `Strip(file, kinds)` removes those kinds and leaves every other byte alone. `Gps` without
  `Exif` rewrites the EXIF block without its GPS directory and the XMP packet without the
  `exif:GPS...` properties (dropping XMP that cannot be read); a file that records no place comes
  back unchanged.
- `Rewrite(file, metadata)` gives the file that metadata in place of its own: kinds it holds are
  written, kinds it does not hold are removed.
- In a JPEG, IPTC shares its segment with other Photoshop image resources. Those stay; only the
  datasets, and the digest Photoshop keeps of them, are removed or replaced.
- A WebP in the simple layout becomes an extended one when it is given metadata, and is copied
  unchanged when it is given none.
- The rewriter does not look at the picture, so it is for the caller to see that an orientation
  or a colour profile it writes suits the pixels.

## Performance

Measured against SkiaSharp 3.119 and SixLabors.ImageSharp 3.1.12 on real photographs and
generated images (Windows x64, .NET 10, December 2026). Time as a multiple of SkiaSharp's (below 1
is faster), unless the row names another library:

| Operation | TFM.Imaging |
|---|---|
| JPEG decode to samples, full size | 0.68x to 0.96x; ahead of ImageSharp too, apart from two progressive files (up to 1.13x its time) |
| PNG decode to samples, full size | 0.82x to 1.19x on real photographs, up to 1.4x on generated noise, 0.06x to 0.56x on diagrams and line art |
| Other formats | Faster than ImageSharp on every GIF, WebP and BMP file in the corpus; on noise-filled RGBA PNG and Deflate TIFF 1.2x to 1.26x its time (zlib inflate) |
| Pass-through decode (JPEG, `AllowEncoded`) | Microseconds: nothing is decompressed |
| Resize, large photo to 400 / to 1600 | 1.03x / 0.19x |
| Encode JPEG q85 | 0.28x to 0.31x |
| Encode PNG (Balanced) | 0.47x to 0.74x |
| Encode WebP lossless | 0.91x to 0.96x |
| Encode WebP lossy q80 | 1.35x to 1.48x, the one encode slower than SkiaSharp |
| Thumbnail through `ImageRenderer` | 0.14x to 0.89x; JPEG sources gain most from reduced-size decoding |
| Read a photograph's metadata | Against MetadataExtractor 2.9.3: 0.05x to 0.14x its time to read, 0.22x to 0.24x to read and describe every value, 0.02x for the GPS position alone |

The first operations in a fresh process run before the JIT has optimised them: a first thumbnail
takes 7 to 13 times a warm one. A host that serves its first images right after starting should render one image
at start-up, or publish with ReadyToRun. Figures, allocation and cold start in
[docs/benchmarks.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/benchmarks.md); harness and corpus in
[benchmarks/](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/benchmarks/README.md).

## Documentation

- [docs/benchmarks.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/benchmarks.md): decode, resize, encode and thumbnail results against SkiaSharp and ImageSharp, and metadata against MetadataExtractor
- [docs/conventions.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/conventions.md): layout, naming, project properties
- [docs/versioning.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/versioning.md): the `MAJOR.YY.DDD.N` schema
- [docs/publishing.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/docs/publishing.md): feeds, credentials, releases
- [AGENTS.md](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/AGENTS.md): architecture and rules for contributors

## Licence

MIT. See [LICENSE.txt](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/LICENSE.txt). The WebP decoder and encoders port parts of libwebp (BSD 3-Clause). The JPEG
decoder and encoder port algorithms from libjpeg as libjpeg-turbo distributes it: this software is based in
part on the work of the Independent JPEG Group. The resampler follows Pillow's (MIT-CMU). The
metadata code is written from the specifications and ports nothing. The
licences, and libwebp's patent grant, are in
[THIRD-PARTY-NOTICES.txt](https://github.com/twofatmonkeys/TFM.Imaging/blob/master/THIRD-PARTY-NOTICES.txt).

Made by [Two Fat Monkeys](https://twofatmonkeys.com).
