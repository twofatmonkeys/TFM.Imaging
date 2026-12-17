# Benchmarks

Measures TFM.Imaging against SixLabors.ImageSharp 3.1.12 (the version TFM.Scryber.Core shipped),
SkiaSharp 3.119.2 (the version server-side image pipelines use) and MetadataExtractor 2.9.3 (for
reading metadata) on a generated corpus that also holds four real photographs. Results: [docs/benchmarks.md](../docs/benchmarks.md) and `results/`.

## Run

```powershell
# 1. Generate the corpus once (about a minute, about 250 MB, gitignored). The first run downloads
#    the real photographs (25 MB) into benchmarks/corpus/cache, gitignored too.
python benchmarks/corpus/generate_corpus.py

# 2. Run everything (about an hour on a quiet machine; 436 rows before MetadataBenchmarks added 24; the committed results use this job)
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short

# One file, or one size, with CORPUS_FILTER (a substring of "SIZE/name.ext")
$env:CORPUS_FILTER = 'L/photo_rgb.png'
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short
```

Results land in `BenchmarkDotNet.Artifacts/results/`. Measure on a machine doing nothing else, and
read a change against the `ImageSharp` row of the same run: a laptop drifts between runs.

## Corpus

`generate_corpus.py` (Python with Pillow) writes `corpus/out/<size>/<name>.<ext>` at M (1024x768)
and L (3000x2000), plus `Phone/` at 4032x3024. Four kinds of content:

| Prefix | Content |
|---|---|
| `photo_` | Generated: blurred noise at several scales with fine grain. It stands in for a photograph in every format and colour model, and the tables up to December 2026 use only it. |
| `diagram_` | Generated: flat colour regions, thin lines and text, like charts and screenshots. |
| `lineart_` | Generated: black and white, like scanned or faxed pages. |
| `real_` | Real photographs. Noise does not behave like a camera's picture (PNG filtering and deflate in particular), so results on `photo_` files do not stand for uploads. |

### Real photographs

Four photographs from Wikimedia Commons, each dedicated to the public domain by its photographer
under [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) (own work, no attribution
required). They are not in the repository. The generator downloads them on first use into
`benchmarks/corpus/cache` (gitignored) and uses a file only when its SHA-256 equals the one pinned
in the script. The source pages, authors, licence statements and hashes are listed in
[corpus/PHOTO-SOURCES.md](corpus/PHOTO-SOURCES.md).

| Name | Scene | Source size |
|---|---|---|
| `lake` | Lake and hills under a deep blue sky: smooth gradients. Taken on a phone. | 4032x3024 |
| `foliage` | Trees and dry grass: fine detail everywhere. | 5568x3712 |
| `room` | An empty lecture room by window light, taken on a phone. | 4080x3072 |
| `bridge` | A steel truss, rivets and deck grating against cloud: hard edges. | 4032x3024 |

Each is cut to the target's aspect ratio about its centre, reduced with Lanczos, and written
without the source's EXIF or colour profile:

- `M/` and `L/`: `real_<name>.png` (RGB), `real_<name>.jpg` (baseline, q88, 4:2:0) and
  `real_<name>_progressive.jpg`.
- `Phone/real_lake_orient6.jpg`: the lake at its own 4032x3024 pixels, not resampled, with EXIF
  orientation 6, stored the way `phone_orient6.jpg` is.

Without a network the generator says which photographs it skipped, writes the rest of the corpus
and exits 0; run it again later for the `real_` files. The benchmark cases that name a missing
`real_` file fail with a message saying so, and the others run. A file whose hash differs (a new
upload over the original on Commons, or a damaged cache file) is refused with both hashes printed,
the rest of the corpus is still written, and the script exits 1. To clear a damaged cache file,
delete it and run again.

## Cold start

`TFM.Imaging.ColdStart` runs one operation on one file 12 times in a fresh process: `default` or
`samples` decode, `thumbnail` renders to fit 400x400 as JPEG q85, `rendition` to fit 1280x1280 as
WebP q75. `coldstart.py` runs two builds of it alternately and reports the first run, the first 3,
all 12 and the median of runs 3 to 12. Build the tool once per TFM.Imaging version being compared,
then:

```powershell
python benchmarks/coldstart.py 5 samples <build A>\TFM.Imaging.ColdStart.dll <build B>\TFM.Imaging.ColdStart.dll M/photo_lossy_q80.webp L/photo_rgba.png
python benchmarks/coldstart.py 5 thumbnail <build A>\TFM.Imaging.ColdStart.dll <build B>\TFM.Imaging.ColdStart.dll Phone/phone_orient6.jpg L/photo_baseline.jpg
```

Passing the same build twice gives a single build's figures, as the final report's cold-start table does.

## End to end

`Scryber.ImageBenchmarks` in the TFM.Scryber.Core fork renders one A4 document per corpus image and
reports render time and PDF size. The committed end-to-end results ran the old and new builds image
by image in fresh processes, alternating which went first. Run both builds from a folder Windows
Defender excludes: a build run from `%TEMP%` paid about 6 ms more per document, which swamps the
pass-through formats.

## Committed results

| File | Content |
|---|---|
| `results/decode-before-optimisation.csv` | Decode, before the optimisation pass |
| `results/decode-after-optimisation.csv` | Decode, after it |
| `results/decode-bmp.csv` | Decode, BMP, after its rows were vectorised (added later) |
| `results/cold-start-*.txt` | First decodes in a fresh process, before and after `AggressiveOptimization` (samples, default, net8.0) |
| `results/scryber-end-to-end-*.md` | Render time and PDF size, ImageSharp and TFM.Imaging builds |
| `results/decode-jpeg-first-cut.csv` | JPEG decode with the first, untuned sample decoder, against ImageSharp and SkiaSharp |
| `results/encode-first-cut.csv` | JPEG and PNG encoding with the first, untuned encoders, against SkiaSharp |
| `results/thumbnail-first-cut.csv` | Whole thumbnail pipelines through `ImageRenderer.Render`, against SkiaSharp |
| `results/resize-first-cut.csv` | Resize with the first, untuned resampler, against SkiaSharp |
| `results/phase6-before/` | Every class, full `--job short` run before the phase 6 performance pass (`cbbd88b`) |
| `results/phase6-after/` | The same run after it (`5a1f101`), plus `cold-start.txt` (JIT and ReadyToRun) |
| `results/webp-effort/` | Encode and thumbnail classes after WebP moved to SkiaSharp's effort by default (`bbcf346`) |
| `results/png-fastest/` | `PngCompressionBenchmarks` before (`9dffe15`) and after (`9171267`) PNG Fastest moved to zlib level 2 on .NET 10 |
| `results/real-photos/` | Every class, full `--job short` run with the real photographs, after lossy WebP with transparency matched libwebp (`ad3a00d`) |
| `results/metadata/` | `MetadataBenchmarks` against MetadataExtractor 2.9.3, 12 iterations, after the metadata codec was complete |
| `results/skia-baseline.md` | SkiaSharp rows before any TFM.Imaging processing exists: JPEG decode, resize, encode, thumbnail pipelines |

## What each method measures

`DecodeBenchmarks` runs every generated corpus file and the `real_lake` and `real_foliage` files
(the smoothest and the most detailed of the four; all four would add 60 rows):

| Method | Work |
|---|---|
| `ImageSharp` | `Image.Load<Rgba32>`, then the copy into RGB24 rows and an alpha plane that TFM.Scryber.Core's ImageSharp classes do before writing a PDF image stream. The baseline. |
| `ImageSharpIdentify` | `Image.Identify`: header only. The fair comparison for JPEG against `TfmImaging`, which passes JPEG through undecoded by default. |
| `Skia` | `SKCodec.Create` and `SKBitmap.Decode`, to SkiaSharp's native 32-bit layout. -1 (a few microseconds) for TIFF, which SkiaSharp has no codec for. |
| `TfmImaging` | `ImageDecoder.Decode` with default options: PDF-ready samples, or the data still encoded where a PDF can embed it as is (JPEG, most PNGs, single-strip CCITT). |
| `TfmImagingSamples` | The same with `AllowEncoded = false`, forcing a full decode, to show the decoders themselves. For JPEG this is the sample decode (phase 2 onwards). |

The processing classes have a `Skia` baseline row doing what server-side pipelines do with
SkiaSharp today (`SkiaBaseline.cs`: linear filtering with linear mipmaps, fit inside a box without
enlarging). TFM.Imaging rows are added as each capability ships.

| Class | Cases |
|---|---|
| `ResizeBenchmarks` | Decoded pixels to fit 1600, 400 and 160 pixel boxes; `L/real_bridge.png` to 1600 and `L/real_foliage.png` to 400 |
| `EncodeBenchmarks` | Decoded M and L photos, and `L/real_lake.png` and `L/real_foliage.png`, to JPEG q85, PNG, WebP q80, lossless WebP |
| `PngCompressionBenchmarks` | L generated photo, `real_lake`, `real_foliage` and `diagram_rgb` to PNG at Fastest, Balanced and Smallest, against SkiaSharp at zlib level 1, 6 and 9. Allocated is about the file size |
| `ThumbnailBenchmarks` | Bytes to bytes: JPEG to a 400 JPEG thumbnail; the 12 megapixel phone photo rotated upright to a 600 JPEG; PNG to a 1280 WebP rendition; PNG with alpha flattened onto white as JPEG. The first three again on real photographs: `L/real_bridge.jpg`, `Phone/real_lake_orient6.jpg`, `L/real_room.png` |

| `MetadataBenchmarks` | `M/real_lake.jpg`, `M/real_lake.png` and `M/photo_lossy_q80.webp`, each given an EXIF block (GPS, maker note, thumbnail), an XMP packet, an ICC profile and IPTC by `MetadataRewriter` in set-up (the profile comes from `tests/fixtures/metadata`). Against MetadataExtractor: read; read and describe every value; the GPS position alone. TFM.Imaging only: strip everything, strip the position. Set-up fails if the two libraries do not find the same metadata |

The real-photo cases sit beside the generated ones and replace none of them, so earlier results
stay comparable.

The corpus `Phone/phone_orient6.jpg` and `Phone/real_lake_orient6.jpg` are 4032x3024 with EXIF
orientation 6, as phones store a portrait photo.

ImageSharp allocates pixel memory from its own pool outside the managed heap, so BenchmarkDotNet's
"Allocated" column understates it; compare allocation only between TFM.Imaging runs.

Neither project is in the solution: they run by hand, not in CI, and `TFM.Imaging.Benchmarks`
references ImageSharp 3.1.12, whose NuGet vulnerability advisories CI treats as errors. For the same
reason, build it without `ContinuousIntegrationBuild=true`; the advisories are its only warnings.
