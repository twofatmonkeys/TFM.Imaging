# Benchmarks

Measures TFM.Imaging against SixLabors.ImageSharp 3.1.12 (the version TFM.Scryber.Core shipped) and
SkiaSharp 3.119.2 (the version server-side image pipelines use) on a generated corpus. Results:
[docs/benchmarks.md](../docs/benchmarks.md) and `results/`.

## Run

```powershell
# 1. Generate the corpus once (about 30 seconds, about 200 MB, gitignored)
python benchmarks/corpus/generate_corpus.py

# 2. Run everything (about 25 minutes on a quiet machine; the committed results use this job)
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short

# One file, or one size, with CORPUS_FILTER (a substring of "SIZE/name.ext")
$env:CORPUS_FILTER = 'L/photo_rgb.png'
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short
```

Results land in `BenchmarkDotNet.Artifacts/results/`. Measure on a machine doing nothing else, and
read a change against the `ImageSharp` row of the same run: a laptop drifts between runs.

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
| `results/skia-baseline.md` | SkiaSharp rows before any TFM.Imaging processing exists: JPEG decode, resize, encode, thumbnail pipelines |

## What each method measures

`DecodeBenchmarks` runs every corpus file:

| Method | Work |
|---|---|
| `ImageSharp` | `Image.Load<Rgba32>`, then the copy into RGB24 rows and an alpha plane that TFM.Scryber.Core's ImageSharp classes do before writing a PDF image stream. The baseline. |
| `ImageSharpIdentify` | `Image.Identify`: header only. The fair comparison for JPEG, whose samples TFM.Imaging never decodes. |
| `Skia` | `SKCodec.Create` and `SKBitmap.Decode`, to SkiaSharp's native 32-bit layout. -1 (a few microseconds) for TIFF, which SkiaSharp has no codec for. |
| `TfmImaging` | `ImageDecoder.Decode` with default options: PDF-ready samples, or the data still encoded where a PDF can embed it as is (JPEG, most PNGs, single-strip CCITT). |
| `TfmImagingSamples` | The same with `AllowEncoded = false`, forcing a full decode, to show the decoders themselves. JPEG reports an error here by design. |

The processing classes have a `Skia` baseline row doing what server-side pipelines do with
SkiaSharp today (`SkiaBaseline.cs`: linear filtering with linear mipmaps, fit inside a box without
enlarging). TFM.Imaging rows are added as each capability ships.

| Class | Cases |
|---|---|
| `ResizeBenchmarks` | Decoded pixels to fit 1600, 400 and 160 pixel boxes |
| `EncodeBenchmarks` | Decoded M and L photos to JPEG q85, PNG, WebP q80, lossless WebP |
| `ThumbnailBenchmarks` | Bytes to bytes: JPEG to a 400 JPEG thumbnail; the 12 megapixel phone photo rotated upright to a 600 JPEG; PNG to a 1280 WebP rendition; PNG with alpha flattened onto white as JPEG |

The corpus `Phone/phone_orient6.jpg` is 4032x3024 with EXIF orientation 6, as phones store a
portrait photo.

ImageSharp allocates pixel memory from its own pool outside the managed heap, so BenchmarkDotNet's
"Allocated" column understates it; compare allocation only between TFM.Imaging runs.

Neither project is in the solution: they run by hand, not in CI, and `TFM.Imaging.Benchmarks`
references ImageSharp 3.1.12, whose NuGet vulnerability advisories CI treats as errors. For the same
reason, build it without `ContinuousIntegrationBuild=true`; the advisories are its only warnings.
