# AGENTS.md

Repo level notes for anyone, human or agent, working in this repo.

## What this repo is

`TFM.Imaging`: fast, pure managed image decoding and processing for JPEG, PNG, GIF, TIFF, WebP and
BMP, with a metadata codec (EXIF, GPS, XMP, ICC profiles, IPTC: read, built, written, rewritten),
built for PDF output, server-side image pipelines and Blazor WebAssembly. Its first
consumer is TFM.Scryber.Core, which replaces SixLabors.ImageSharp with it. The widened scope
replaces SkiaSharp in the TFM server projects so they need no native image library and no
fontconfig or freetype in their containers.

## Scope

Everything a consumer needs to turn an uploaded image into a stored or served one lives in this one
package. Do not split processing into a separate package.

| Capability | Status |
|---|---|
| Decode to native layout (`ImageDecoder`, `DecodedImage`), ICO included | Shipped |
| Header probe without decoding (`ImageDecoder.Identify`, `ImageInfo`) | Shipped |
| EXIF reading (`ExifReader`, `ExifData`) | Shipped |
| Metadata reading without decoding (`ImageDecoder.ReadMetadata`, `ImageMetadata`): EXIF and GPS | Shipped |
| EXIF model: exact rationals, raw bytes, interoperability and thumbnail directories, `GpsData`, dates, colour space, value descriptions | Shipped |
| ICC colour profiles: read from JPEG, PNG, WebP and TIFF, described, recognised (`IccProfile`); no pixel conversion | Shipped |
| XMP: read from JPEG (with Extended XMP), PNG, WebP, TIFF and GIF into a property tree (`XmpData`), by its own XML reader | Shipped |
| IPTC-IIM: read from JPEG (APP13 image resources), TIFF and PNG raw profiles (`IptcData`) | Shipped |
| HEIC and AVIF containers: recognised, identified (size, orientation) and read for EXIF, XMP and the colour profile; pictures not decoded | Shipped |
| Metadata builders and block writers: `ExifBuilder`, `ExifData.ToBlock`, `XmpBuilder`, `IptcBuilder`, `ImageMetadata.Without` | Shipped |
| Metadata written on encode (`Metadata` on each encode options record) and carried by `ImageRenderer` (`RenderOptions.Metadata`) | Shipped |
| `MetadataRewriter`: strip or replace the metadata of a JPEG, PNG or WebP, the compressed picture copied byte for byte | Shipped |
| JPEG sample decoding (baseline and progressive), with reduced-size DCT decoding (`TargetSize`) | Shipped |
| Conversion to working Grey8/RGB8/RGBA8 (`PixelImage`, `DecodePixels`), flattening alpha onto a background | Shipped |
| EXIF orientation: read the tag and apply all eight orientations to pixels | Shipped |
| Crop | Shipped |
| Resize (quality downscaling, not plain bilinear) and fit to a box: `Exact`, `Max`, `Crop`, `Pad` | Shipped |
| Encode JPEG and PNG (`ImageEncoder`) | Shipped |
| One-call decode, resize, orient, flatten, encode (`ImageRenderer`) | Shipped |
| Encode WebP lossless (`ImageEncoder.EncodeWebP`, `Lossless = true`) | Shipped |
| Encode WebP lossy, with lossless alpha | Shipped |
| WebP at SkiaSharp's effort by default, libwebp's default behind `HigherEffort` | Shipped |

Update the status column, the architecture notes below, `README.md` and the csproj description in
the same commit that ships a capability. Until then the README describes only what is shipped.

Created from the TFM NuGet package scaffold. The layout, the MSBuild property split, the version
schema and the workflows are the shared TFM standard and are documented in `docs/`.

One deliberate difference from the scaffold: this repo targets `net8.0;net9.0;net10.0;net11.0`
(the TFM default is `net8.0;net10.0`) so an app on each runtime gets its own build, chiefly so
.NET 9 apps reach the `NET9_0_OR_GREATER` PNG path and .NET 11 apps a build compiled for their
runtime (December 2026). `global.json` pins SDK 11 to build net11.0. Tests run on all four.

## Architecture

Decoding, conversion, orientation, resizing and encoding (see Scope). No package dependencies, no
native code, no `unsafe`, so it runs in Blazor WebAssembly; processing code keeps the same rules.

- `ImageDecoder` (static): `DetectFormat` by signature, `Decode(ReadOnlyMemory<byte>, options)`
  dispatching to one internal decoder per format folder (`Jpeg/`, `Png/`, `Gif/`, `Tiff/`, `WebP/`,
  `Bmp/`, `Ico/`). Each decoder is an `internal static class` (`JpegReader`, `PngDecoder`, `GifDecoder`,
  `TiffDecoder`, `WebPDecoder`, `BmpDecoder`, `IcoDecoder`) with `DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)`
  (`Read` for JPEG, which only reads headers) and `Identify(data)` returning width, height and EXIF
  from the same header code `Decode` uses, so the two cannot disagree. `ImageDecoder.Identify`
  turns that into `ImageInfo`; it applies no limit.
- `IcoDecoder` picks the largest image (deepest on a tie) and hands it to `PngDecoder` or to
  `BmpDecoder`'s internal overload with `icon: true` (header from `BmpHeader.ReadIconDib`, AND mask
  as alpha unless 32-bit alpha is present). The result is relabelled `Source = Ico`.
- Orientation is reported, never applied by a decoder: `ExifData.Orientation` (TIFF tag 274 sits
  in IFD0, which `ExifReader` reads as the primary directory), `ImageInfo.Orientation`,
  `PixelImage.Orientation`. `PixelImage.Orient()` applies it (`Transform/Orienter.cs`: one remap
  loop per pixel size, start and steps chosen per orientation).
- `PixelImage` (`Pixels/`) is the working form for processing: 8 bits per sample, packed, `Grey8`,
  `Rgb8` or straight-alpha `Rgba8`, pooled. `Pixels/PixelConverter.cs` expands a `DecodedImage`
  (one branch per image, row loops) and converts between layouts. Every `PixelImage` operation
  returns a new image. `ImageDecoder.DecodePixels` decodes with `AllowEncoded` off and converts,
  counting the working pixels against `MaxDecodedBytes`.
- `PixelImage.Resize` (`Transform/Resampler.cs`, options in `Transform/ResizeOptions.cs`): the fit
  geometry (sizes rounded with `Math.Round`, ties to even, at least 1; `Crop` resamples a centred
  fractional source rectangle; `Pad` places the result on a background canvas), then Pillow's
  Resample.c algorithm: filter support widened by the reduction, 22-bit fixed-point weights,
  horizontal pass over only the rows needed, vertical pass accumulating whole rows, alpha
  premultiplied as Pillow does. Keep the arithmetic as it is unless the fixtures are regenerated:
  the tests compare with Pillow within 1 (2 with alpha). `AllowUpscale` affects `Max` only.
  Both passes and the premultiply have vector forms that give the scalar forms' bytes: the sums are
  the same integers in another order. The horizontal pass runs a row at a time in a method per
  pixel size, and its vector steps run on into a kernel's trailing zeros, which `Coefficients`
  must keep writing up to the kernel size.
  `Resampler.ResampledSize` is the one place a fit's size is worked out; `ImageRenderer` uses it too.
- `ImageEncoder` (static, `ImageEncoder.cs` with the option records) dispatches to
  `Jpeg/JpegEncoder.cs` (+ `JpegFdct.cs`), `Png/PngEncoder.cs` and `WebP/WebPEncoder.cs`. The JPEG encoder follows
  libjpeg-turbo's compression path exactly (colour tables, h2v2 downsampling bias, edge expansion,
  dummy blocks with the previous block's DC, islow FDCT, reciprocal quantiser with 16-bit
  elements, standard Huffman tables, marker order), so its files equal libjpeg-turbo's byte for
  byte; any change must keep `EncodeTests.Jpeg_IsByteForByteWhatLibjpegTurboWrites` passing.
  `JpegFdct` keeps a block in its own layout (rows as they are, columns 0, 4, 2, 6, 1, 3, 5, 7: the
  order its vector row pass leaves, so no transpose is needed); the quantiser table from
  `JpegFdct.Divisors` and the Huffman coder's index tables (`ZigzagToLayout`, `LayoutToZigzag`)
  are the only things that know it. The `byte[]` overloads encode into `Internal/PooledStream`,
  so the returned array is the only array they allocate. PNG
  filters each row with Sub, Up and Paeth and keeps the smallest sum of absolute values (None and
  Average were measured to almost never win and cost a pass each, December 2026); the
  encode direction lives in `PngFilter.Filter` beside the decoder's. `PngEncoder.OpenDeflate`
  maps `PngCompression` to deflate settings. Under `#if NET9_0_OR_GREATER` (only there does the
  BCL take a zlib level; .NET 9 to 11 all ship zlib-ng) Fastest is level 2, because zlib-ng's
  level 1 on .NET 10 wrote files 71% larger than Balanced (up to 662%) against 8.8% (at most 23.5%) for level 2 (December 2026).
  Measured and rejected: run-length-only for Fastest (up to 114% larger on flat graphics) and
  level 9 Filtered for Smallest (larger than Balanced on some files). Sizes are not guaranteed to
  be ordered by level, so no test asserts that. No encoder writes metadata unless its options
  carry some (see "Writing metadata into files" below).
- Lossless WebP: `WebP/WebPEncoder.cs` writes RIFF + one `VP8L` chunk (no VP8X unless there is
  metadata to carry; sides up to 16,383); `WebP/Lossless/Vp8LEncoder.cs` and its helpers (`Vp8LBackwardRefs*`,
  `Vp8LHistogram*`, `Vp8LPredictorEncoder`, `Vp8LEntropy`, `Vp8LHuffmanEncoder`, `Vp8LBitWriter`)
  port libwebp 1.6.0's lossless encoder at methods 0 to 4 with `exact` on. From method 1: entropy
  analysis picks palette or subtract green, predictor and cross-colour; hash-chain LZ77 (standard
  and RLE, plus the box search for palettes of up to 16 colours) refined by cost-model path
  finding; colour cache; clustered entropy image; the method sets the histogram and transform tile
  sizes. Method 0 is libwebp's `low_effort`: no analysis (palette when there is one, else subtract
  green and the select predictor on every tile), no cross-colour, the hash chain without its
  above and left heuristics, standard LZ77 alone with no cache or path finding, histograms merged
  by literal-cost bin without costing. The method is a value passed down (`method`, `lowEffort`),
  with the branches where libwebp has them; do not fork the code per method. Costs are libwebp's
  integers (bits scaled by 2^23), so the output equals libwebp's byte for byte
  (`WebPEncodeTests.HigherEffort_IsByteForByteWhatLibwebpWritesAtMethod4`,
  `Default_IsByteForByteWhatLibwebpWritesAtMethod0`, `EveryMethodUsed_IsByteForByteWhatLibwebpWrites`);
  keep it that way, and regenerate the references if the arithmetic must change. The branches
  only methods 5 and 6 use (the no-cache candidate, several predictor tile sizes, palette plus
  predictor) are left out. `Vp8LEncoder.EncodeAlphaStream` codes an alpha plane as the headerless
  stream of an `ALPH` chunk (alpha in green) for the lossy encoder, at the lossy method and quality
  8 times it, as libwebp does: 3 and 24, or 4 and 32. `Quality` is libwebp's lossless effort.
- WebP effort: `WebPEncodeOptions.HigherEffort` (and `RenderOptions.WebPHigherEffort`, which passes
  it on) is the one switch, mapped to libwebp methods in `WebPEncoder`: off (the default) is what
  Skia sets in `SkWebpEncoderImpl.cpp`, method 3 for lossy and method 0 for lossless; on is method
  4 for both, libwebp's default. `ImageEncoder.Encode(image, format, quality)` stays at the default.
- Lossy WebP (the default of `EncodeWebP`, and `Encode(..., WebP, ...)`): `WebP/Lossy/Vp8Encoder*.cs`
  and `Vp8BitWriter.cs` port libwebp 1.6.0's VP8 encoder at methods 3 and 4 (RGB to YUV import,
  segment analysis, intra 16/4/chroma mode decision with basic RD, filter level, token
  probabilities; no trellis, no multi-pass, no sharp YUV), reusing the decoder's tables. The two
  methods run the same token loop and differ in one place, `SetupMatrices`: the texture distortion
  lambda is scaled by the SNS strength at method 4 and is the minimum, 1, at method 3, so both
  cost the same time. Its 4x4 kernels
  (`Vp8EncoderDsp`: forward and inverse DCT, quantiser, texture distortion, squared error,
  flatness; and `Vp8EncoderProba.LastNonZero`) have vector forms; the inverse DCT is the decoder's arithmetic, kept equal
  by a paired test. `Vp8Encoder.Encode` returns the frame in a pooled buffer.
  Its frames equal libwebp's byte for byte on every case tried, but one step
  (`VP8SetSegmentParams`) uses `Math.Pow`, so `Vp8EncoderTests` hold it to libwebp's size (+15%)
  and PSNR (-0.5 dB) rather than to a hash, at each method. `WebPEncoder` writes an opaque image
  in the simple format (`VP8 `) and one with transparency as VP8X + `ALPH` + `VP8 `, as libwebp
  does for Pillow with `exact` off and its default alpha settings. The frame:
  `Vp8EncoderYuv.Convert` averages chroma weighted by alpha wherever a 2x2 block is partly
  transparent, then `CleanupTransparentArea` works on the YUV planes (libwebp's order for a
  picture handed over as ARGB: convert, then clean up), flattening fully transparent 8x8 blocks
  and giving the hidden pixels of partly transparent ones the mean luma of the rest. So lossy
  encoding does not keep the colour under alpha 0. The plane: `WebPAlpha.Encode` follows
  `alpha_filtering` 1 (`ChooseFilter`: no filter up to 16 levels, else `EstimateBestFilter`'s;
  the unfiltered plane is coded as well from method 4, or above 192 levels, and the smaller
  kept), each VP8L-compressed by `EncodeAlphaStream` or stored raw when that came out larger.
  Frames and `ALPH` chunks equalled libwebp's on every case tried (994 files with transparency
  at each method, December 2026). `Vp8EncoderTests.WithAlpha_IsWhatLibwebpWrites` asserts the
  `ALPH` chunk's hash (integer arithmetic throughout), holds the frame to size and PSNR as
  above, and asserts the whole file wherever the frame is libwebp's. One difference is left on
  purpose: libwebp counts the pad byte of an odd frame in the `VP8 ` chunk size, where this
  writes the unpadded size and then the pad; compare files with that field normalised.
- `ImageRenderer.Render`: `Identify`, box turned into stored axes when the orientation swaps them,
  `TargetSize` from `ResampledSize` so JPEG decodes reduced, Max and Exact sized from the full-size
  header (so a reduced decode cannot shift the size by a pixel), resize, `Orient` on the small
  image, encode (JPEG flattens onto `Background`).
- `DecodedImage` is the domain model, and its layout is the PDF image stream layout on purpose:
  packed rows at the image's **native** colour model (`Grey`, `Rgb`, `Cmyk`, `Indexed`) and bit
  depth (1, 2, 4, 8; 16-bit sources reduced to 8 by taking the high byte), alpha as a separate
  8-bit plane, a palette for `Indexed`, or a `ColourKey` for single-colour transparency. Never
  expand grey or palette images to RGB, never emit an alpha plane that is all 255.
- `EncodedImage`: data handed back still encoded when a PDF can embed it as is (whole JPEG files,
  PNG IDAT zlib streams with PNG predictors, CCITT fax data). `AllowEncoded` (default `true`) is
  the one switch for every format: `false` decodes JPEG too. Passing JPEG through undecoded must
  stay the default so the PDF path does not pay for a decode it discards; `JpegReader.Read` walks
  the headers and hands over to `JpegDecoder` only when `AllowEncoded` is off.
- JPEG samples (`Jpeg/`): `JpegDecoder` parses tables and scans (sequential scans decode straight
  to component planes; progressive keeps coefficients, counted in `MaxDecodedBytes`),
  `JpegHuffman.cs` holds the tables and the bit reader, `JpegIdct.cs` the 8x8, 4x4, 2x2 and 1x1
  IDCTs, `JpegOutput.cs` upsampling and colour conversion. The 8x8, 4x4 and 2x2 IDCTs have
  256-bit forms in 32-bit lanes, which take a block only when every coefficient they use is
  within `VectorLimit` (so no sum leaves 32 bits) and otherwise leave it to the 64-bit scalar
  code; the YCbCr conversion and the fancy upsamplers have vector forms too. The bit reader
  refills eight bytes at a time when none is 0xFF and must go on consuming exactly the bytes the
  byte loop would, since a restart looks for its marker from where the reader stopped. These follow libjpeg as libjpeg-turbo
  ships it (accurate integer IDCT, fancy upsampling, its colour tables, its IDCT size choice for
  scaled decoding and its colour space defaults) so output is identical to libjpeg-turbo's; do not
  "improve" the arithmetic without regenerating and re-verifying the fixtures. Damaged files
  differ on purpose: a missing Huffman table, a code not in its table, a wrong restart marker and
  data ending before EOI are `Corrupt`; data stopping at a marker is zero-filled and the rest of
  the restart interval left without coefficients, as libjpeg does. `ImageDecodeOptions.TargetSize`
  picks 1/2, 1/4 or 1/8.
- `ImagingException` with `ImagingErrorKind` (`Unsupported`, `Corrupt`, `LimitExceeded`) is the
  only exception a decoder may let escape for any input. `ImageDecodeOptions` limits are checked
  from the header, before allocating.
- `ExifReader` / `ExifData`: lenient EXIF reading over the shared `Tiff/IfdReader`. Tag names and
  "is a list" definitions are in the generated `Exif/ExifTagNames.cs` and must stay as they are:
  consumers key metadata by these names. Directories: Primary, Exif, Gps, then Interop (its own
  five names, in `ExifReader.TryName`) and Thumbnail (IFD1, for an EXIF block only: in a TIFF file
  the next directory is the next page, hence `tiffFile`). Thumbnail entries reuse the primary
  names, so `Find(name)` passes over them; new entries are appended after the old three
  directories so existing lookups keep their results. An `ExifEntry` owns a copy of its value
  bytes (up to `MaxKeptBytes`, 1 MiB; beyond that only the text or the first 1,024 numbers) and
  decodes `Text`, `Numbers`, `Rationals` and `Description` from them on first use, so nothing
  refers to the source block. `Exif/ExifDescriptions.cs` holds the meanings (one switch per
  directory, from the EXIF 3.0 and TIFF 6.0 tables); a tag with nothing to interpret gives its
  value. Dates carry offset zero when the file has no OffsetTime tag, which means unknown.
- Container walks live once per format and are shared: `Jpeg/JpegSegments` (segments up to the
  first scan) and `Png/PngChunks` are ref struct walkers used by the header readers and by the
  metadata code; WebP's `Chunk`, `ReadFirstChunk` and `TryReadChunk` in `WebPDecoder` serve both
  too. Never write a second walk of a container: a reader and a rewriter that disagree about where
  a segment is corrupt files. `JpegSegments.MoveNext` is inlined with its throws out of line;
  without that the JPEG header walk ran 14% slower than the loop it replaced (1.16 against 1.02
  microseconds on a phone JPEG, December 2026).
- `ImageDecoder.ReadMetadata` (`Metadata/ImageMetadata.cs`): each format's `<Format>Metadata.Locate`
  returns `MetadataBlocks`, slices of the file found by the shared walk; `ImageMetadata.From`
  then parses them, so the result never refers to the caller's memory. `MetadataKinds` chooses
  what is looked for and parsed (`Gps` is the GPS directory of the EXIF block; `ExifReader` walks
  the EXIF directory even when it is not wanted, since it can hold the GPS pointer). Lenient like
  `ExifReader`: a damaged or oversized (`MetadataReadOptions.MaxBlockBytes`) block is left out; only
  a container that cannot be walked throws. `TiffMetadata.Locate` asks only for a readable header
  and first directory, so a TIFF this library cannot decode still gives its tags. `Identify` and
  `Decode` keep reading EXIF alone, through the same walk. A block that lies in the file in one
  piece is a slice (`MetadataBlocks.Icc`); one that had to be joined or inflated is a new array
  (`IccOwned`), which its parser takes over without a second copy.
- `IccProfile` (`Icc/`): header, tag table and the text tags (`IccText`: 'desc', 'text', 'mluc'),
  parsed on demand from its own copy of the bytes; a tag pointing outside the profile is dropped,
  not fatal. `IccColorants.Recognise` identifies the common RGB spaces by computing each space's
  D50-adapted colorants from its published chromaticities (primaries matrix, linear Bradford) and
  comparing within 0.004, and requires a tone curve that is not linear. Do not replace that with
  a table of colorants or a match on description strings. No pixel conversion: that is out of
  scope. Where the profile is: JPEG APP2 `ICC_PROFILE` parts (must be exactly 1 to N of N, any
  order), PNG `iCCP` (through `Internal/Zlib`, which stops inflating at `MaxBlockBytes`), WebP `ICCP`,
  TIFF tag 34675. `Zlib.TryInflate` catches `IOException` as well as `InvalidDataException`, as
  the TIFF decoder does: .NET's zlib reports some damage (a stream asking for a preset dictionary,
  for one) as `ZLibException`, an `IOException`. Catching only the first let about one mutated
  PNG in 150,000 escape as a stray exception; the fuzz tests then seeded themselves per process,
  so they met it once in many runs (December 2026). Any new use of `ZLibStream` on file data needs
  both.
- XMP (`Xmp/`): `XmpData` keeps the packet's bytes and parses on first use, so carrying a packet
  costs nothing and an unreadable one is still carried (`IsReadable` false, no properties).
  `XmlTokeniser` is the library's own XML reader, on purpose smaller than XML: no document type
  declaration (so no entity definitions and no expansion attacks), only the five predefined
  entities and numeric references, nesting limited to 64, failure by return value, never by
  exception. Do not swap it for `System.Xml` (payload in WebAssembly, and its limits are not
  ours to set). An empty element is reported as a start then an end. `XmpReader` implements the
  RDF/XML subset of XMP Part 1 section 7.9 in every spelling (property attributes, nested
  `rdf:Description`, `parseType="Resource"`, attributes of an empty element, `rdf:resource`,
  `rdf:value` with qualifiers, typed nodes) and passes over what XMP forbids (other parse types, a
  second value node) with the element that uses it; 100,000 nodes at most. Whatever reads must
  be writable again: the tokeniser holds names to the rule the writer does (`XmlTokeniser.IsName`)
  and the reader refuses a property with no namespace, so `XmpBuilder.From` cannot throw on a
  readable packet. Before that held, a damaged packet could read and then throw
  `ArgumentException` out of `MetadataRewriter` or `ImageRenderer` when it was rebuilt (found by
  a 150,000-mutation stress run, December 2026); `XmpTests.EveryReadablePacket_CanBeRebuilt`
  pins it. Properties keep a
  parent so `Path` is built on demand. JPEG Extended XMP: `JpegMetadata` joins each GUID's parts
  (all packets together within `MaxBlockBytes`), and `XmpData` merges the one the main packet's
  `xmpNote:HasExtendedXMP` names, dropping the note; when that packet is missing the note stays,
  as the sign that properties are missing. Elsewhere: PNG `iTXt` `XML:com.adobe.xmp` (plain or
  zlib), WebP `XMP `, TIFF tag 700, GIF's "XMP DataXMP" application extension (`GifMetadata`,
  which walks every block to the trailer and, unlike the decoder, ends quietly on a short file).
- IPTC (`Iptc/`): `IptcData.Read` walks IIM datasets (0x1C, record, dataset, a two byte length or
  an extended one) and stops at the first that does not fit, keeping what came before; trailing
  padding is not part of `Data`. Character set: UTF-8 when 1:90 declares it, else UTF-8 if every
  text value is valid UTF-8, else Latin-1. `PhotoshopResources` is the one walker of image
  resource blocks (JPEG APP13 after "Photoshop 3.0", TIFF tag 34377); a rewriter must use it too.
  `MetadataBlocks.Iptc` always holds bare datasets: each `Locate` unwraps them (JPEG joins its
  APP13 segments first; TIFF takes tag 33723 as Undefined, Byte or Long, since many writers store
  it as 32-bit numbers; PNG decodes ImageMagick's hexadecimal "Raw profile type iptc" text chunk,
  which may hold an APP13 payload, bare resources or bare datasets). The legacy raw profiles for
  EXIF and XMP are not read: `Identify` and `Decode` would then disagree with `ReadMetadata`.
- HEIC and AVIF (`Heif/HeifReader.cs`): the container only, never the picture. `DetectFormat`
  falls through to `HeifReader.DetectFormat` last: an `ftyp` box whose major or compatible brands
  include an AVIF brand (Avif) or a HEIF brand (Heif); MP4 and MOV share the box format and stay
  Unknown. `Read` finds `meta`, then the primary item (`pitm`), its properties in association
  order (`ipma` into `ipco`: `ispe` size, `colr` prof/rICC profile, `irot`, `imir`), and the
  "Exif" and XMP ("mime", application/rdf+xml) items through `iinf` and `iloc` (versions 0 to 2,
  construction methods 0 and 1, several extents joined, a zero length meaning to the end). The
  orientation is the container's: `irot` and `imir` are composed in order as 2 by 2 matrices and
  the result named, and the EXIF item's orientation is not consulted, as HEIF requires
  (`ImageDecoder.Identify` takes this path before its usual switch). `imir` axis 0 exchanges
  top and bottom, 1 left and right (the 2022 edition's wording, which libheif follows). Fields
  are read through `Cursor`, which goes past the end by setting `Failed`, never by throwing.
  `Decode` reaches its default arm and throws `Unsupported`.
- Writing metadata. Each kind has a builder that gives back the type reading gives, so there is
  one model: `ExifBuilder` to `ExifData`, `XmpBuilder` to `XmpData`, `IptcBuilder` to `IptcData`.
  - EXIF: `ExifData` keeps no block, so `ToBlock` always lays one out (`Exif/ExifWriter.cs`):
    IFD0, EXIF, interoperability, GPS, IFD1 and the thumbnail, each directory followed by its
    values in tag order at even offsets. Pointer entries (`ExifReader.IsPointer`) are never
    copied or settable: the writer works them out. Entries without a name are kept by the reader
    in `ExifData.Unnamed` only so that a rewrite does not lose them. An entry copied from a
    block of the other byte order has its numbers reversed element by element; undefined data is
    left alone, which is why `From` keeps the source's byte order. The maker note is padded back
    to the offset it was read at (`ExifEntry.ValueOffset`) when what precedes it has not grown.
    A TIFF file's own directory, written as a block, leaves its image structure tags behind
    (`IsImageStructure`). The thumbnail's directory is written only with a thumbnail.
  - XMP: `XmpWriter` writes the canonical form (one `rdf:Description`, every property an element,
    structures as `parseType="Resource"`, qualifiers other than `xml:lang` as `rdf:value` with
    siblings), UTF-8, no padding. `XmpBuilder` owns a deep copy of every property and a prefix
    table, inventing `ns1`, `ns2` for namespaces with no usable prefix. Building from a packet
    and building again gives the same bytes.
  - IPTC: always UTF-8 with 1:90 saying so and both record versions; those three datasets are
    the builder's. Latin-1 text is converted for named datasets; an unnamed one keeps its bytes.
  - `ImageMetadata.Without`: `Gps` also removes XMP's `exif:GPS*` and drops unreadable XMP.
  - `MetadataWriteTests` round trip everything and, with `TFM_IMAGING_METADATA_DUMP` set, write
    what they produce for `tests/fixtures/verify_metadata.py`, which checks it with Pillow,
    Python's XML parser and its own walk of the IIM datasets. Run it before committing a change
    to any writer.
- Writing metadata into files. `Metadata` (an `ImageMetadata`) on `JpegEncodeOptions`,
  `PngEncodeOptions` and `WebPEncodeOptions`; null or empty takes the code path there always
  was, so every byte-for-byte pin holds, and `MetadataEncodeTests` asserts the bytes are equal.
  Each format's `<Format>Metadata.Write` (WebP: `WebPEncoder.WriteExtended`) is the one place its
  metadata is laid out, for the encoder and for the rewriter. JPEG: after JFIF's APP0, APP1 EXIF
  (without its thumbnail if that is what makes it too big), APP1 XMP, APP2 profile parts of
  65,519 bytes, APP13 IPTC as an image resource. XMP over 65,502 bytes, or read from a JPEG that
  had split it, goes through `XmpBuilder.BuildForJpeg`: the largest properties move to an
  Extended XMP packet named by its MD5 (`Internal/Md5.cs`: the platform's MD5 does not exist in a
  browser) until the main packet fits. PNG: iCCP, eXIf, iTXt and a zTXt raw profile for IPTC,
  between IHDR and IDAT. WebP: metadata forces the extended layout (VP8X flags 0x20 profile, 0x10
  alpha, 0x08 EXIF, 0x04 XMP; order ICCP, ALPH, image, EXIF, XMP); it has no place for IPTC.
  Encoders write what they are given; `ImageRenderer.MetadataFor` is where metadata is made to
  fit a result (orientation upright, sizes updated, thumbnails dropped, a profile of another
  colour model dropped). `RenderOptions.Metadata` defaults to `None`: keep it so.
- `MetadataRewriter` (`Metadata/MetadataRewriter.cs`): `Rewrite` (the file gets exactly this
  metadata) and `Strip` (these kinds go, every other byte stays) are both one internal copy with
  two arguments, the kinds to drop and the metadata to insert, done by each format's
  `<Format>Metadata.Rewrite` over the shared walk. `Strip` of half the EXIF block (`Gps` or
  `Exif` alone) cannot drop a segment: it reads the block, takes the half out with
  `ImageMetadata.Without` and inserts the rest, and does the same for XMP's GPS properties;
  when there is nothing of that half, nothing is dropped and the bytes are the source's. JPEG:
  everything from the first scan is copied in one write; inserts go after the leading APP0
  segments; APP13 image resources are gathered, rebuilt without 0x0404 and its digest 0x0425 and
  with the new datasets, and written back, so other resources survive. PNG: chunks copied whole
  with their CRCs, inserts after IHDR. WebP: a simple file is copied unchanged when there is
  nothing to add and otherwise wrapped in VP8X (size from the bitstream header, the alpha flag
  from VP8L's); an extended file keeps every chunk it does not drop, in order, with VP8X's three
  metadata flags recomputed. Anything else is `Unsupported`. `MetadataRewriteTests` compare the
  picture's bytes, not its decoded pixels, and `RobustnessTests` run `Strip` and `Rewrite` over
  every mutated fixture.
- `Internal/MetadataDates.Create` is the one place a clock time and a UTC offset from a file
  become a `DateTimeOffset`: both can parse and still not make a date the type holds (an offset
  past 14 hours, an instant before year 1). EXIF, XMP and IPTC dates all go through it; building
  one directly threw on fuzzed input (December 2026).
- `Internal/PooledBuffer`: every pixel, alpha and intermediate buffer is rented from
  `ArrayPool<byte>.Shared` and returned when the `DecodedImage` is disposed.

## Performance rules

Performance is a primary requirement, measured against ImageSharp, SkiaSharp and, for metadata,
MetadataExtractor (see `benchmarks/`).

- Work on spans over rented buffers. No per-pixel virtual calls, delegates, LINQ, boxing or
  allocation. Branch on format, colour model and bit depth once per row or per image, not per
  pixel.
- Prefer handing back encoded data a PDF can embed over decoding it.
- SIMD (`System.Runtime.Intrinsics.Vector128/256`) only with a scalar fallback, and only where a
  benchmark shows the gain. Record before and after numbers in the commit message.
- Every vector path sits behind a `vectorised` switch (a parameter or an internal overload) that
  production code sets from `Vector128.IsHardwareAccelerated` (from `Vector256.IsHardwareAccelerated`
  where the path has only a 256-bit form, as the JPEG IDCTs do), so a test can run the vector and
  the scalar form on the same input and both stay covered: `PngFilterTests`, `Vp8LoopFilterTests`,
  `Vp8YuvTests`, `Vp8LVectorTests`, `Vp8LPredictorEncoderTests`, `Vp8EncoderDspTests`, `BmpRowsTests`,
  `JpegFdctTests`,
  `JpegEncoderRowsTests`, `JpegIdctTests`, `JpegOutputTests`, `JpegDecodeTests` (the non-zero map), `ResamplerTests`. Test
  every length around a vector's width, since each path ends in a scalar tail.
- A loop that runs for a whole image inside one call (a resampling pass, a scan) is compiled in
  full only after about thirty calls; until then it runs code compiled partway through a call.
  Give its row or block body a method of its own, which is compiled in full within the first image.
- A helper that takes or returns vectors and is called from a method holding many of them must be
  inlined (`MethodImplOptions.AggressiveInlining`) if the JIT leaves it as a call: each call spills
  every live vector. The JPEG DCT's 256-bit column pass ran 12% to 19% slower than its 128-bit
  form until its quantise helper was inlined.
- Write a `Vector128.Shuffle` mask inline at the call. .NET 8 turns the shuffle into one
  instruction only when it sees the constant there; a mask held in a local runs slower than the
  scalar loop it replaces.
- Mark a method `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` only when it holds a hot
  loop, is called too few times per image to be optimised early in a process (per image, per row,
  per edge), and a cold-start measurement (first decodes in a fresh process) improves while steady
  state does not get worse: the attribute also switches off profile guided optimisation, which
  the branchy parsers and reconstruction loops need.
  *Exception (decided December 2026):* a straight-line vector kernel called per block (the JPEG
  encoder's DCT row and column passes) may carry it too, under the same cold-start and steady-state
  test, and only when output bytes stay identical. Reason: per-block kernels stay unoptimised for
  the first few images of a process (JPEG encodes 2 to 6 of an M photo ran at about 57 ms against
  17.5 ms with the attribute), and a kernel with no branches gains nothing from profile guided
  optimisation.
- BenchmarkDotNet's ShortRun can drift by tens of percent between runs on a laptop as it warms
  up. Compare a change against the `ImageSharp` row of the same run, or alternate the two builds
  in one process, before believing a small difference.

## Tests and fixtures

- `tests/fixtures/<format>/` holds committed fixtures and a `manifest.json` describing what each
  must decode to. `tests/fixtures/generate_<format>.py` (Pillow, encoders) produces them; run with
  `python generate_<format>.py` from `tests/fixtures`. Expected pixels for lossless formats are
  computed from the known source pixels, not from another decoder's output.
- `Canonical.ToRgba` turns any `DecodedImage` into RGBA8 for comparison through the production
  `ToPixels` and `ConvertTo`, so every fixture hash also tests the conversion; compare SHA-256
  hashes. The expected hashes come from the generators, never from this code.
- `RobustnessTests` mutates every fixture of every format and fails on any exception other than
  `ImagingException`, once through `Decode` and once through `Fuzz.Exercise`: `TryIdentify`,
  `Decode`, `TryReadMetadata` and everything metadata works out on first use, `MetadataRewriter`,
  and by turns `DecodePixels` with `Orient` and `ImageRenderer.Render` with and without metadata.
  A new format's fixtures are covered automatically. Mutations are seeded with
  `Fixtures.Seed` (a hash of the fixture's name and a per-test number), so every run is the
  same and a failure can be run again; never seed a test from `HashCode.Combine` or
  `GetHashCode`, which differ from process to process. The price is that these tests no longer
  explore, so there is `tests/TFM.Imaging.Stress` for that.
- `tests/TFM.Imaging.Stress` is a console program, run by hand and not in the solution, that
  does what the second robustness test does for as long as it is told to, with a seed of its
  choosing. What a mutation is and which entry points it is put through live once, in
  `tests/TFM.Imaging.Tests/Fuzz.cs`, which the program compiles in: add a new entry point that
  reads untrusted bytes to `Fuzz.Exercise` and both get it. Run it when a parser or a container
  walk changes, on the oldest and newest target frameworks, since the two metadata defects of
  December 2026 each showed about once in 150,000 mutations and one only on some runtimes:

  ```powershell
  dotnet run -c Release -f net8.0  --project tests/TFM.Imaging.Stress -- --mutations 150000 --seed 2 metadata/
  dotnet run -c Release -f net11.0 --project tests/TFM.Imaging.Stress -- --mutations 150000 --seed 2 metadata/
  ```

  It exits 1 and lists each distinct stray exception with the fixture, a count and the first
  mutation that caused it; the same seed and filter reproduce it. All 709 fixtures at 2,000
  mutations take under three minutes; the few large fixtures take minutes each at 150,000.
- `IdentifyTests` checks `Identify` against every manifest entry that decodes, so a new format's
  fixtures need `width` and `height` in the manifest.
- `tests/fixtures/orientation/` stores one image in all eight orientations as PNG `eXIf`, WebP
  `EXIF`, TIFF tag 274 and JPEG. The expected upright pixels are Pillow's transposes of the known
  source, cross-checked against Pillow's decode. Pillow 13 applies TIFF orientation when it loads,
  so the generator compares TIFF directly and PNG and WebP through `ImageOps.exif_transpose`.
- `tests/fixtures/metadata/` (`generate_metadata.py`): one image with a rich EXIF block in JPEG,
  PNG and WebP, in both byte orders. The block is laid out by a small TIFF writer in the
  generator, not by Pillow, so it has an interoperability directory, a thumbnail directory and
  its JPEG, and signed and undefined values; the expected values, descriptions included, are the
  generator's inputs. Pillow only carries the block into each container and must read it back.
  `icc_profiles.py` writes the ICC profiles by hand (the five RGB working spaces in version 2 and
  4 forms, a linear one, grey, CMYK, and one too large for a single JPEG segment), with colorants
  from its own implementation of the chromaticity maths, asserted against published values; the
  `.icc` files have outcome "profile", and images that carry one name it under "icc".
  `xmp_packets.py` holds one model of XMP properties and writes it in each RDF spelling
  (canonical elements, compact attributes, UTF-16 with and without a byte order mark); the
  expected properties are the model flattened (node, qualifiers, children), so every spelling
  must read as the same tree. The generator splices by hand what Pillow does not write: the GIF
  application extension, a compressed `iTXt`, and Extended XMP in three out-of-order segments
  beside a stale packet's part. IPTC: blocks of datasets laid out by hand (`.iim`, outcome
  "iptc": declared UTF-8, undeclared UTF-8, Latin-1, and one with a 70,000 byte caption for the
  extended length and for two APP13 segments), spliced into JPEG among other image resources,
  into TIFF under each tag (one retyped by hand as Long, which libtiff will not write) and into
  PNG raw profile chunks. `.icc`, `.xmp` and `.iim` are binary in `.gitattributes`: the tests
  compare them byte for byte with what the images hold. HEIF: `heif_boxes.py` writes HEIC and
  AVIF containers box by box with dummy bytes for the picture (outcome "container": 16-bit and
  32-bit item numbers, every `iloc` version, items in `idat` and in several extents, wide
  property indices, a 64-bit box size, a box before `meta`); the expected orientation is found
  by applying the same turns and mirrors to a small picture with Pillow and seeing which EXIF
  orientation matches. `avif_pillow.avif` is a real file from libavif, the one fixture in the
  folder its own writers did not lay out.
- `tests/fixtures/jpeg-decode/` (`generate_jpeg_decode.py`): JPEG samples are compared exactly with
  libjpeg-turbo's (Pillow's decoder, version recorded per entry), at full size and through
  `draft()` at 1/2, 1/4 and 1/8. Pillow writes the ordinary files; a small baseline writer in the
  generator writes what Pillow cannot (4:4:0, 4:1:1, one scan per component, YCCK, CMYK without an
  Adobe marker, RGB by Adobe transform or component IDs), each checked against its source. Pillow
  inverts every CMYK JPEG; the generator undoes that for files without an Adobe marker. Expected
  samples are stored gzipped so a failing test reports the size of the difference.
- `tests/fixtures/resize/` (`generate_resize.py`): sources and Pillow's `resize(..., reducing_gap=None)`
  output for each filter at ratios 0.9, 0.5, 2.0 (64 x 48) and 0.1, 0.013 (240 x 160), grey, RGB
  and RGBA, all PNG. `ResizeTests` allows 1 per sample, 2 with alpha.
- `tests/fixtures/jpeg-encode/` (`generate_encode_refs.py`): PNG sources and Pillow's JPEGs of
  them at qualities 30, 60, 85, 95, at 4:2:0, 4:4:4 and grey, `optimize=False`, including odd sizes
  and 1 x 1. The encoder's output must equal these files byte for byte. PNG encoding is tested by
  lossless round trip over every lossless fixture.
- `tests/fixtures/webp-lossless/` (`generate_webp_lossless_refs.py`): PNG sources (photo, odd
  sizes, grey, diagrams, gradients, RGBA alpha ramp, palettes of 2, 16 and 256, 1 x 1, a chart
  with enough histogram tiles for method 0 to merge them by bin, an alpha plane in green) with the
  size and SHA-256 of Pillow's `lossless=True, method=4, quality=80, exact=True` WebP (what
  `HigherEffort` must write) and, under `pillowEfforts`, of method 0 at quality 80 (the default)
  and of methods 3 and 4 at qualities 24 and 32 (how an alpha plane is coded). The encoder
  must match every hash and, at method 4, stay within 1.15 times the size, and `WebPEncodeTests`
  round trips every lossless fixture of every folder at both efforts. Never regenerate the method
  4 values to make a change pass: they pin `HigherEffort`.
- `tests/fixtures/webp-lossy-encode/` (`generate_webp_lossy_encode_refs.py`): photo sources with
  the size, PSNR and SHA-256 of libwebp's VP8 frame at qualities 50, 75 and 90, at method 4
  (`references`) and method 3 (`defaultReferences`). Sources marked `alpha` carry an alpha plane
  (ramp, disc, cutout, columns, noise: between them libwebp keeps every filter, compressed and
  raw) and are encoded as Pillow does by default, `exact` off; their references add the size and
  hash of libwebp's `ALPH` chunk, its filter and compression, and the whole file's size and
  hash, and their PSNR is over the pixels that are not fully transparent. Before committing an encoder change, set
  `TFM_IMAGING_ENCODE_DUMP` to an empty folder, run `EncodeTests`, and run
  `python tests/fixtures/verify_encoded.py <folder>`: Pillow must read every file to the pixels
  encoded.
- Exceptions to "expected from the source": lossy WebP is compared exactly with libwebp's output
  (Pillow's decoder), because the VP8 decoder is a port of libwebp; `tests/fixtures/webp-lossy/`
  holds bare VP8 payloads (`.vp8`) with libwebp's RGB beside them, and `vp8_syntax.py` rewrites
  Pillow's frames into variants Pillow cannot produce. PngSuite expectations come from an
  independent pure Python reference decoder in `generate_png.py`.

## Third-party code

`WebP/` ports parts of libwebp (BSD-3-Clause). `Jpeg/` ports algorithms from the Independent JPEG
Group's libjpeg as libjpeg-turbo distributes it (IJG licence: the documentation must say the
software is based in part on the work of the Independent JPEG Group, and IJG authors' names may
not be used in publicity). `Transform/Resampler.cs` follows Pillow's Resample.c (MIT-CMU). The
licences are in `THIRD-PARTY-NOTICES.txt`, which is packed into
the NuGet package; keep it there and name the source files in the header of any file ported from
them. `README.ijg` at the root is libjpeg-turbo 3.2.0's copy, unchanged (the IJG licence asks for
it with distributed source); `.gitattributes` marks it `-text` so its bytes never change. Do not
edit it; replace it whole if the port moves to a newer libjpeg-turbo. Every licence text in the
notices was checked word for word against its source in December 2026; keep them verbatim.

The metadata codec (`Exif/`, `Xmp/`, `Icc/`, `Iptc/`, `Heif/`, `Metadata/`, the `<Format>Metadata`
files, `Internal/Md5.cs`) ports nothing: it is written from the specifications (TIFF 6.0, EXIF
3.0, XMP Parts 1 and 3, ICC.1, IPTC IIM 4.2, the Photoshop resource format, ISO/IEC 14496-12 and
23008-12, RFC 1321), so it adds no notice. Keep it so: do not copy code or tables from
MetadataExtractor, the XMP Toolkit, ExifTool, libheif or Little CMS. They may be used to check
output, as the benchmarks and `verify_metadata.py` do with MetadataExtractor and Pillow.

## Build and test

```powershell
dotnet build --configuration Release
dotnet test  --configuration Release --no-build
```

Restore needs `FORGEJO_USER` and `FORGEJO_TOKEN` in the environment because `nuget.config` reads
the Forgejo package registry credential (`git.twofatmonkeys.com`) from them. See
`docs/publishing.md`.

## Hosting

The repo lives on Forgejo (`git.twofatmonkeys.com`), where CI runs and releases are cut.
Forgejo requires sign-in for everything, but the package is public on nuget.org, so Forgejo
push-mirrors every branch and tag to the public `github.com/twofatmonkeys/TFM.Imaging`.
`RepositoryUrl`, the README links and SourceLink all point at GitHub so outsiders can reach the
source. Stable releases also push to nuget.org with the organisation's `NUGET_ORG_API_KEY`
secret.

Warnings become errors only when `ContinuousIntegrationBuild=true`. To reproduce what CI enforces:

```powershell
dotnet build --configuration Release -p:ContinuousIntegrationBuild=true
```

## Rules

- **Do not move a shared property into a csproj.** The three level props split (repo, `src`,
  `tests`) is the standard. A csproj carries package identity, description, tags, dependencies
  and nothing else.
- **Do not hardcode a version anywhere.** `VersionMajor` in `Directory.Build.props` is the only
  version value in the repo. CI supplies the rest. See `docs/versioning.md`.
- **Keep the workflow files free of configuration.** They are byte identical in every TFM package
  repo and read what they need from `Directory.Build.props` at run time.
- **Push to Forgejo only, never to GitHub.** The GitHub repo is a mirror: each sync overwrites its
  branches and tags with Forgejo's, so a commit pushed straight to GitHub is lost. Its Actions are
  off, so nothing there builds or publishes.
- **Cover the failure paths in tests**, not only the happy one: truncated and corrupt files,
  limits, unsupported features.
- **Update this file and `docs/` in the same commit** as any change to the layout or the public
  surface.
