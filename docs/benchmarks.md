# Benchmarks

TFM.Imaging against SixLabors.ImageSharp 3.1.12, the version TFM.Scryber.Core 1.x shipped, against
SkiaSharp, and for metadata against MetadataExtractor.

Machine: Intel Core Ultra 7 165H (16 cores, 22 threads), Windows 11, .NET 10.0.16, x64. Raw results
are in [benchmarks/results](../benchmarks/results); the harness is described in
[benchmarks/README.md](../benchmarks/README.md).

## Decode

BenchmarkDotNet, `--job short`, mean ms, steady state. The corpus is generated: photo, diagram and
line art content at 1024x768 (M) and 3000x2000 (L).

The `photo` files are a noise texture, not photographs, and a real photograph can behave
differently (PNG in particular). Runs from December 2026 on also include real photographs, the
`real_` rows; every table on this page predates them apart from
[Real photographs](#real-photographs). See
[benchmarks/README.md](../benchmarks/README.md#corpus).

- **ImageSharp**: `Image.Load<Rgba32>`, then the copy into RGB rows and an alpha plane that a PDF
  image stream needs.
- **Samples**: `ImageDecoder.Decode` with `AllowEncoded = false`, decoding every image.
  "Before" is the first complete build, before the performance pass; for BMP, added later, the
  first BMP build, before its 24 and 32-bit rows were vectorised. BMP results are in
  `decode-bmp.csv`.
- **Default**: `ImageDecoder.Decode` with default options. JPEG, plain PNG and single-strip CCITT
  are returned undecoded.

| File | ImageSharp | TFM.Imaging samples, before | TFM.Imaging samples | TFM.Imaging default | Samples vs ImageSharp |
|---|---:|---:|---:|---:|---:|
| L/lineart_1bit.bmp | 15.3 | 18.8 Ã‚Âµs | 21.9 Ã‚Âµs | 21.2 Ã‚Âµs | 698x faster |
| L/photo_palette256.bmp | 17.1 | 0.23 | 0.26 | 0.26 | 65.2x faster |
| L/photo_rgb24.bmp | 7.02 | 4.01 | 1.69 | 1.65 | 4.2x faster |
| L/photo_rgba32.bmp | 7.00 | 7.98 | 2.77 | 2.73 | 2.5x faster |
| L/diagram_palette16.gif | 26.0 | 20.4 | 2.22 | 2.27 | 11.7x faster |
| L/photo_palette256.gif | 53.1 | 32.0 | 10.7 | 10.2 | 5.0x faster |
| L/photo_baseline.jpg | 31.8 | - | - | 0.1 Ã‚Âµs | pass-through only |
| L/photo_exiffirst.jpg | 25.1 | - | - | 0.5 Ã‚Âµs | pass-through only |
| L/photo_progressive.jpg | 64.7 | - | - | 0.1 Ã‚Âµs | pass-through only |
| L/diagram_palette16.png | 23.6 | 3.98 | 1.23 | 0.1 Ã‚Âµs | 19.2x faster |
| L/diagram_rgb.png | 23.5 | 52.8 | 3.76 | 4.6 Ã‚Âµs | 6.3x faster |
| L/lineart_1bit.png | 11.0 | 0.77 | 0.34 | 0.1 Ã‚Âµs | 32.7x faster |
| L/photo_grey.png | 58.9 | 85.7 | 30.2 | 0.08 | 2.0x faster |
| L/photo_palette256.png | 36.2 | 20.9 | 20.6 | 0.10 | 1.8x faster |
| L/photo_rgb.png | 184.0 | 219.2 | 75.0 | 0.39 | 2.5x faster |
| L/photo_rgba.png | 87.5 | 253.1 | 77.6 | 82.2 | 1.1x faster |
| L/diagram_rgb_packbits.tif | 7.47 | 2.59 | 1.72 | 1.75 | 4.4x faster |
| L/lineart_g4.tif | 15.8 | 1.30 | 0.93 | 0.93 | 17.0x faster |
| L/photo_cmyk_lzw.tif | 319.3 | 139.0 | 47.1 | 47.4 | 6.8x faster |
| L/photo_rgb_deflate.tif | 63.7 | 51.7 | 53.1 | 53.7 | 1.2x faster |
| L/photo_rgb_lzw.tif | 256.0 | 88.1 | 42.9 | 44.8 | 6.0x faster |
| L/photo_rgb_raw.tif | 14.0 | 0.64 | 0.73 | 0.68 | 19.3x faster |
| L/diagram_lossless.webp | 19.8 | 27.2 | 8.68 | 8.61 | 2.3x faster |
| L/photo_lossless.webp | 168.5 | 130.2 | 83.4 | 83.6 | 2.0x faster |
| L/photo_lossless_alpha.webp | 170.1 | 155.3 | 84.9 | 85.7 | 2.0x faster |
| L/photo_lossy_alpha_q80.webp | 84.3 | 133.0 | 53.6 | 54.3 | 1.6x faster |
| L/photo_lossy_q80.webp | 65.6 | 139.4 | 49.4 | 49.4 | 1.3x faster |
| M/lineart_1bit.bmp | 1.95 | 4.4 Ã‚Âµs | 4.6 Ã‚Âµs | 5.2 Ã‚Âµs | 420x faster |
| M/photo_palette256.bmp | 2.16 | 17.8 Ã‚Âµs | 16.8 Ã‚Âµs | 19.9 Ã‚Âµs | 128x faster |
| M/photo_rgb24.bmp | 0.62 | 0.52 | 0.10 | 0.10 | 6.4x faster |
| M/photo_rgba32.bmp | 0.65 | 1.00 | 0.21 | 0.22 | 3.0x faster |
| M/diagram_palette16.gif | 3.87 | 1.40 | 0.54 | 0.54 | 7.2x faster |
| M/photo_palette256.gif | 8.24 | 4.10 | 1.35 | 1.45 | 6.1x faster |
| M/photo_baseline.jpg | 3.42 | - | - | 0.1 Ã‚Âµs | pass-through only |
| M/photo_exiffirst.jpg | 3.52 | - | - | 0.6 Ã‚Âµs | pass-through only |
| M/photo_progressive.jpg | 6.91 | - | - | 0.1 Ã‚Âµs | pass-through only |
| M/diagram_palette16.png | 3.57 | 0.69 | 0.49 | 0.1 Ã‚Âµs | 7.2x faster |
| M/diagram_rgb.png | 4.46 | 3.52 | 1.34 | 3.4 Ã‚Âµs | 3.3x faster |
| M/lineart_1bit.png | 1.47 | 0.08 | 0.05 | 0.1 Ã‚Âµs | 29.1x faster |
| M/photo_grey.png | 8.38 | 7.97 | 4.08 | 6.0 Ã‚Âµs | 2.1x faster |
| M/photo_palette256.png | 5.17 | 2.38 | 2.45 | 7.5 Ã‚Âµs | 2.1x faster |
| M/photo_rgb.png | 23.8 | 29.9 | 9.37 | 0.03 | 2.5x faster |
| M/photo_rgba.png | 10.9 | 34.8 | 10.2 | 12.2 | 1.1x faster |
| M/diagram_rgb_packbits.tif | 0.91 | 0.23 | 0.23 | 0.24 | 4.0x faster |
| M/lineart_g4.tif | 2.51 | 0.20 | 0.19 | 0.19 | 13.3x faster |
| M/photo_cmyk_lzw.tif | 45.9 | 13.5 | 6.68 | 6.40 | 6.9x faster |
| M/photo_rgb_deflate.tif | 7.32 | 6.46 | 6.67 | 6.64 | 1.1x faster |
| M/photo_rgb_lzw.tif | 31.5 | 11.7 | 5.64 | 5.57 | 5.6x faster |
| M/photo_rgb_raw.tif | 0.92 | 0.09 | 0.09 | 0.10 | 10.0x faster |
| M/diagram_lossless.webp | 2.06 | 2.31 | 1.31 | 1.26 | 1.6x faster |
| M/photo_lossless.webp | 20.9 | 17.8 | 12.3 | 11.8 | 1.7x faster |
| M/photo_lossless_alpha.webp | 21.5 | 16.9 | 13.2 | 13.0 | 1.6x faster |
| M/photo_lossy_alpha_q80.webp | 9.26 | 17.3 | 7.65 | 7.66 | 1.2x faster |
| M/photo_lossy_q80.webp | 8.49 | 16.5 | 6.78 | 6.78 | 1.3x faster |

Managed allocation per decode is under 10 KB, except Deflate TIFF (13 KB M, 77 KB L, one zlib
stream per strip): sample buffers come from `ArrayPool<byte>.Shared`. ImageSharp allocates from its
own pool, which BenchmarkDotNet does not see, so its allocation is not compared.

## Cold start

First decodes in a fresh process, which steady state hides: the JIT has not optimised the decoder
yet. `AggressiveOptimization` on the per-row and per-image methods that earn it brought these down.
Samples mode, ms, median of 5 processes; before and after that change.

| File | First, before | First, after | 12 decodes, before | 12 decodes, after | Median of 3-12, before | Median of 3-12, after |
|---|---:|---:|---:|---:|---:|---:|
| M/photo_lossy_q80.webp | 104.0 | 98.7 | 427 | 271 | 31.3 | 14.8 |
| M/photo_lossy_alpha_q80.webp | 153.8 | 130.4 | 526 | 322 | 22.4 | 16.1 |
| L/photo_lossy_q80.webp | 280.5 | 211.3 | 1018 | 866 | 54.6 | 54.5 |
| M/photo_lossless.webp | 58.9 | 57.9 | 242 | 187 | 16.8 | 11.3 |
| L/photo_lossless.webp | 184.3 | 134.2 | 1216 | 1108 | 89.2 | 88.4 |
| M/photo_rgba.png | 37.6 | 33.5 | 234 | 149 | 18.2 | 10.4 |
| M/photo_rgb.png | 33.2 | 30.4 | 204 | 138 | 15.4 | 9.4 |
| M/photo_grey.png | 29.2 | 23.0 | 146 | 72 | 10.6 | 4.3 |
| L/diagram_rgb.png | 36.2 | 32.6 | 180 | 93 | 13.4 | 5.3 |
| M/diagram_palette16.gif | 19.2 | 19.6 | 92 | 28 | 6.5 | 0.7 |
| L/diagram_palette16.gif | 33.8 | 22.6 | 206 | 55 | 2.6 | 2.9 |
| M/photo_rgb_lzw.tif | 32.0 | 30.5 | 105 | 102 | 6.3 | 6.3 |

Full tables, including default mode and net8.0: `cold-start-*.txt` in the results folder. The
first decode of a large lossy WebP is still mostly JIT time.

## End to end (TFM.Scryber.Core)

One A4 document per corpus image, image width 100%. Median of 10 renders after 2 warm-up renders,
each render with its own copy of the image (Scryber caches decoded images by path). The two builds
ran image by image in fresh processes, alternating which went first.

- **ImageSharp**: TFM.Scryber.Core 1.26.349.2.
- **TFM.Imaging**: TFM.Scryber.Core 1.26.349.3.

The BMP files were added to the corpus after this run, so they are not in this table.

| Image | ImageSharp ms | TFM.Imaging ms | Speed | ImageSharp PDF KB | TFM.Imaging PDF KB | Size |
|---|---:|---:|---:|---:|---:|---:|
| L/diagram_palette16.gif | 170.6 | 55.7 | 3.1x | 146 | 62 | 43% |
| L/photo_palette256.gif | 1071.0 | 387.8 | 2.8x | 3,364 | 2,668 | 79% |
| L/photo_baseline.jpg | 2.2 | 1.7 | 1.3x | 807 | 807 | 100% |
| L/photo_exiffirst.jpg | 30.5 | 1.6 | 19.1x | 807 | 807 | 100% |
| L/photo_progressive.jpg | 107.7 | 1.7 | 63.4x | 752 | 752 | 100% |
| L/diagram_palette16.png | 151.8 | 0.8 | 189.8x | 140 | 61 | 43% |
| L/diagram_rgb.png | 147.9 | 1.0 | 147.9x | 249 | 250 | 100% |
| L/lineart_1bit.png | 160.5 | 0.7 | 229.3x | 155 | 34 | 22% |
| L/photo_grey.png | 1043.3 | 3.6 | 289.8x | 4,017 | 2,212 | 55% |
| L/photo_palette256.png | 1059.7 | 4.9 | 216.3x | 3,358 | 2,723 | 81% |
| L/photo_rgb.png | 611.7 | 12.2 | 50.1x | 12,937 | 7,899 | 61% |
| L/photo_rgba.png | 568.9 | 531.5 | 1.1x | 12,972 | 12,972 | 100% |
| L/diagram_rgb_packbits.tif | 135.2 | 134.5 | 1.0x | 249 | 249 | 100% |
| L/lineart_g4.tif | 153.6 | 32.4 | 4.7x | 149 | 32 | 21% |
| L/photo_cmyk_lzw.tif | 790.9 | 934.2 | 0.8x | 12,937 | 15,607 | 121% |
| L/photo_rgb_deflate.tif | 498.2 | 492.5 | 1.0x | 12,937 | 12,937 | 100% |
| L/photo_rgb_lzw.tif | 732.2 | 501.8 | 1.5x | 12,937 | 12,937 | 100% |
| L/photo_rgb_raw.tif | 483.0 | 458.7 | 1.1x | 12,937 | 12,937 | 100% |
| L/diagram_lossless.webp | 169.8 | 126.3 | 1.3x | 255 | 249 | 98% |
| L/photo_lossless.webp | 655.9 | 552.9 | 1.2x | 12,943 | 12,937 | 100% |
| L/photo_lossless_alpha.webp | 676.4 | 566.9 | 1.2x | 12,925 | 12,925 | 100% |
| L/photo_lossy_alpha_q80.webp | 600.9 | 554.0 | 1.1x | 10,940 | 10,940 | 100% |
| L/photo_lossy_q80.webp | 565.6 | 517.7 | 1.1x | 10,923 | 10,918 | 100% |
| M/diagram_palette16.gif | 41.2 | 14.3 | 2.9x | 60 | 29 | 48% |
| M/photo_palette256.gif | 137.1 | 53.1 | 2.6x | 451 | 360 | 80% |
| M/photo_baseline.jpg | 0.9 | 0.9 | 1.0x | 107 | 107 | 100% |
| M/photo_exiffirst.jpg | 13.5 | 1.1 | 12.3x | 107 | 107 | 100% |
| M/photo_progressive.jpg | 42.4 | 0.7 | 60.6x | 100 | 100 | 100% |
| M/diagram_palette16.png | 53.7 | 0.7 | 76.7x | 59 | 38 | 64% |
| M/diagram_rgb.png | 59.2 | 1.0 | 59.2x | 122 | 166 | 136% |
| M/lineart_1bit.png | 43.4 | 0.6 | 72.3x | 28 | 11 | 39% |
| M/photo_grey.png | 157.3 | 1.4 | 112.4x | 528 | 293 | 55% |
| M/photo_palette256.png | 129.1 | 1.5 | 86.1x | 450 | 371 | 83% |
| M/photo_rgb.png | 88.9 | 2.4 | 37.0x | 1,708 | 1,038 | 61% |
| M/photo_rgba.png | 81.8 | 70.9 | 1.2x | 1,712 | 1,712 | 100% |
| M/diagram_rgb_packbits.tif | 40.7 | 28.5 | 1.4x | 122 | 122 | 100% |
| M/lineart_g4.tif | 35.2 | 8.2 | 4.3x | 27 | 9 | 35% |
| M/photo_cmyk_lzw.tif | 127.5 | 125.7 | 1.0x | 1,708 | 2,033 | 119% |
| M/photo_rgb_deflate.tif | 65.6 | 62.9 | 1.0x | 1,708 | 1,708 | 100% |
| M/photo_rgb_lzw.tif | 97.3 | 61.9 | 1.6x | 1,708 | 1,708 | 100% |
| M/photo_rgb_raw.tif | 59.3 | 61.5 | 1.0x | 1,708 | 1,708 | 100% |
| M/diagram_lossless.webp | 36.9 | 32.2 | 1.1x | 123 | 122 | 99% |
| M/photo_lossless.webp | 93.7 | 84.3 | 1.1x | 1,709 | 1,708 | 100% |
| M/photo_lossless_alpha.webp | 81.0 | 74.8 | 1.1x | 1,708 | 1,708 | 100% |
| M/photo_lossy_alpha_q80.webp | 101.0 | 84.7 | 1.2x | 1,418 | 1,418 | 100% |
| M/photo_lossy_q80.webp | 100.1 | 95.7 | 1.0x | 1,408 | 1,407 | 100% |
| **All 46** | **12,274** | **6,744** | **1.82x** | **154.9 MB** | **148.3 MB** | **96%** |

- JPEG, plain PNG and single-strip CCITT TIFF are embedded undecoded.
- Grey, palette and 1-bit images keep their colour model and bit depth, hence the smaller PDFs.
- CMYK TIFF is written as CMYK, 4 bytes per pixel, where ImageSharp converted it to RGB: larger
  and slower, and the colours are the image's own.
- A PNG embedded undecoded keeps its own compression, which can be weaker than Scryber's
  (`M/diagram_rgb.png`).
- Large decoded images spend most of their time in Scryber compressing the samples.

## SkiaSharp baseline (processing)

TFM.Imaging is widening to replace SkiaSharp 3.119.2 in server-side image pipelines: JPEG sample
decoding, resizing and encoding. The SkiaSharp rows for that work were measured before any of it
exists in TFM.Imaging, on a different machine from the figures above:
[benchmarks/results/skia-baseline.md](../benchmarks/results/skia-baseline.md). TFM.Imaging rows are
added to the same benchmark classes as each capability ships.

## JPEG sample decoding (first cut, untuned)

`DecodeBenchmarks` with `CORPUS_FILTER=.jpg`, same machine and run as each other, mean ms. The
decoder is scalar and untuned; this is the baseline its tuning is measured from.
Raw: [benchmarks/results/decode-jpeg-first-cut.csv](../benchmarks/results/decode-jpeg-first-cut.csv).

| File | ImageSharp | SkiaSharp | TFM.Imaging samples | vs ImageSharp | vs SkiaSharp |
|---|---:|---:|---:|---:|---:|
| M/photo_baseline.jpg (4:2:0) | 7.6 | 9.9 | 25.1 | 3.28x | 2.54x |
| M/photo_baseline_444.jpg | 11.2 | 14.2 | 36.1 | 3.22x | 2.55x |
| M/photo_progressive.jpg | 15.0 | 18.0 | 34.9 | 2.33x | 1.94x |
| M/photo_grey.jpg | 5.0 | 4.9 | 10.7 | 2.16x | 2.19x |
| M/photo_cmyk.jpg | 15.1 | 17.5 | 42.9 | 2.85x | 2.45x |
| L/photo_baseline.jpg (4:2:0) | 63.3 | 72.4 | 196.0 | 3.10x | 2.71x |
| L/photo_baseline_444.jpg | 92.3 | 105.1 | 284.1 | 3.08x | 2.70x |
| L/photo_progressive.jpg | 138.6 | 138.8 | 308.8 | 2.23x | 2.23x |
| L/photo_progressive_444.jpg | 203.8 | 213.1 | 413.6 | 2.03x | 1.94x |
| L/photo_grey.jpg | 45.7 | 35.7 | 84.8 | 1.86x | 2.38x |
| L/photo_cmyk.jpg | 134.1 | 131.0 | 347.4 | 2.59x | 2.65x |
| Phone/phone_orient6.jpg (4032 x 3024) | 142.7 | 145.2 | 412.5 | 2.89x | 2.84x |

Default decoding (`AllowEncoded = true`) still hands JPEG back undecoded in about 0.3 µs.

## Resize (first cut, untuned)

`ResizeBenchmarks`, decoded RGB to fit a square box, mean ms. SkiaSharp: linear filtering with
linear mipmaps. TFM.Imaging: the default filter (bicubic, widened with the reduction, so every
source pixel is averaged). Raw: [benchmarks/results/resize-first-cut.csv](../benchmarks/results/resize-first-cut.csv).

| Case | SkiaSharp | TFM.Imaging | vs SkiaSharp |
|---|---:|---:|---:|
| L/photo_rgb.png to 1600 | 470.4 | 164.6 | 0.35x |
| L/photo_rgb.png to 400 | 38.0 | 132.7 | 3.50x |
| M/photo_rgb.png to 160 | 6.2 | 12.8 | 2.07x |

The large reduction is where the filters differ most in cost: Skia reads a precomputed mipmap
level, TFM.Imaging convolves about 31 source pixels per output pixel on each axis.

## Encode and thumbnail pipelines (first cut, untuned)

`EncodeBenchmarks` (decoded photo to a file) and `ThumbnailBenchmarks` (bytes to bytes through
`ImageRenderer.Render`), mean ms against SkiaSharp 3.119.2 in the same run. Lossy WebP encoding comes
in a later phase. Raw: [encode-first-cut.csv](../benchmarks/results/encode-first-cut.csv),
[thumbnail-first-cut.csv](../benchmarks/results/thumbnail-first-cut.csv).

| Case | SkiaSharp | TFM.Imaging | vs SkiaSharp |
|---|---:|---:|---:|
| M/photo_rgb.png to JPEG q85 | 23.5 | 35.8 | 1.52x |
| L/photo_rgb.png to JPEG q85 | 177.7 | 277.4 | 1.56x |
| M/photo_rgb.png to PNG | 270.6 | 241.6 | 0.89x |
| L/photo_rgb.png to PNG | 2,054.0 | 1,621.4 | 0.79x |
| L/photo_baseline.jpg to 400 JPEG q85 | 114.1 | 80.6 | 0.71x |
| Phone/phone_orient6.jpg upright to 600 JPEG q85 | 591.3 | 175.3 | 0.30x |
| M/photo_rgba.png flattened to JPEG q80 | 56.0 | 73.2 | 1.31x |

The thumbnail cases are faster than SkiaSharp's because a JPEG is decoded at 1/2, 1/4 or 1/8 of
its size when the result is that much smaller, and orientation is applied after the resize, to
the small image. The JPEG TFM.Imaging writes is byte for byte the file libjpeg-turbo writes at the
same quality. The byte array encode methods allocated more than the returned array (the
`MemoryStream` growing, then its copy); phase 6 replaced it with a pooled stream.

Lossless WebP, quality 75 on both sides (the run that added it; raw:
[encode-webp-lossless.csv](../benchmarks/results/encode-webp-lossless.csv)):

| Case | SkiaSharp | TFM.Imaging | vs SkiaSharp |
|---|---:|---:|---:|
| M/photo_rgb.png to WebP lossless | 101.9 | 735.9 | 7.22x |
| L/photo_rgb.png to WebP lossless | 1,514.8 | 7,274.4 | 4.80x |

TFM.Imaging writes what libwebp writes at method 4, byte for byte. Timed against libwebp itself
through Pillow at method 4 on the same machine (outside BenchmarkDotNet), it takes about 1.2 to
1.35 times libwebp's time (M: 0.87 s against 0.64 to 0.78 s; L: 8.6 s against 6.6 to 7.1 s, at
quality 80). SkiaSharp is far faster than either, so it is not running libwebp at method 4; the
encoder is untuned and has no lower effort setting yet.

## Performance pass against SkiaSharp (phase 6)

Two full `--job short` runs of every benchmark class on the same machine (Xeon Gold 6138 at
2.0 GHz, Windows 11, .NET 10): before tuning (`cbbd88b`) and after it (`5a1f101`). Each ratio is
TFM.Imaging's mean time over SkiaSharp 3.119.2's mean in the same run, so below 1 is faster than
Skia. Raw: [phase6-before](../benchmarks/results/phase6-before/),
[phase6-after](../benchmarks/results/phase6-after/).

Every change in this pass kept output identical: encoded files byte for byte (the JPEG files still
equal libjpeg-turbo's and the WebP files libwebp's at method 4), decoded and resized pixels byte for
byte, on net8.0 and net10.0. Each kept change was timed against the build before it in one process
and had to gain at least 3%; the commit messages carry those figures.

Marks: **target** and **acceptable** are the bars set before the work; **outside** is a finding
below.

### JPEG sample decoding

Target 1.5x Skia; acceptable 2.5x and faster than ImageSharp 3.1.12. Mean ms.

| File | Before | Skia | Ratio | After | Skia | Ratio | ImageSharp | Mark |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| M/photo_baseline.jpg (4:2:0) | 25.45 | 9.78 | 2.60 | 6.88 | 9.57 | 0.72 | 7.60 | target |
| M/photo_baseline_444.jpg | 35.08 | 14.04 | 2.50 | 10.44 | 13.83 | 0.75 | 11.23 | target |
| M/photo_progressive.jpg | 34.27 | 17.90 | 1.92 | 15.27 | 17.92 | 0.85 | 14.91 | target vs Skia; 2% behind ImageSharp |
| M/photo_progressive_444.jpg | 52.01 | 27.62 | 1.88 | 23.22 | 27.01 | 0.86 | 21.81 | target vs Skia; 6% behind ImageSharp |
| M/photo_grey.jpg | 10.98 | 4.81 | 2.28 | 3.56 | 4.88 | 0.73 | 5.01 | target |
| M/photo_cmyk.jpg | 43.82 | 17.57 | 2.49 | 12.88 | 17.31 | 0.74 | 15.22 | target |
| L/photo_baseline.jpg (4:2:0) | 201.66 | 71.83 | 2.81 | 54.41 | 73.31 | 0.74 | 63.88 | target |
| L/photo_baseline_444.jpg | 277.30 | 105.07 | 2.64 | 82.57 | 107.51 | 0.77 | 89.35 | target |
| L/photo_progressive.jpg | 295.54 | 137.10 | 2.16 | 121.88 | 136.22 | 0.89 | 153.23 | target |
| L/photo_progressive_444.jpg | 447.41 | 213.53 | 2.10 | 200.55 | 217.61 | 0.92 | 194.11 | target vs Skia; 3% behind ImageSharp |
| L/photo_grey.jpg | 86.62 | 35.94 | 2.41 | 27.31 | 34.87 | 0.78 | 38.78 | target |
| L/photo_cmyk.jpg | 350.55 | 132.07 | 2.65 | 109.37 | 134.42 | 0.81 | 130.46 | target |
| Phone/phone_orient6.jpg (4032 x 3024) | 392.85 | 145.63 | 2.70 | 106.77 | 144.15 | 0.74 | 144.47 | target |

The vector inverse DCTs need 256-bit vectors (AVX2): on ARM64 and older x64 the scalar IDCT runs
and decoding is slower than these figures.

### Resize

Decoded RGB to fit a square box. Target 1.5x Skia; acceptable 3x.

| Case | Before | Skia | Ratio | After | Skia | Ratio | Mark |
|---|---:|---:|---:|---:|---:|---:|---|
| L/photo_rgb.png to 1600 | 142.50 | 467.98 | 0.30 | 77.97 | 468.89 | 0.17 | target |
| L/photo_rgb.png to 400 | 133.01 | 36.78 | 3.62 | 34.75 | 36.71 | 0.95 | target |
| M/photo_rgb.png to 160 | 11.52 | 6.16 | 1.87 | 5.05 | 6.14 | 0.82 | target |

### Encode

Decoded photo to a file. Targets (acceptable): JPEG 2x (3x), PNG 1.2x (1.5x), lossy WebP 2.5x
(4x); none was set for lossless WebP.

| Case | Before | Skia | Ratio | After | Skia | Ratio | Mark |
|---|---:|---:|---:|---:|---:|---:|---|
| M/photo_rgb.png JPEG q85 | 34.31 | 23.01 | 1.49 | 6.44 | 23.36 | 0.28 | target |
| L/photo_rgb.png JPEG q85 | 265.34 | 175.54 | 1.51 | 48.66 | 173.81 | 0.28 | target |
| M/photo_rgb.png PNG | 226.59 | 267.73 | 0.85 | 136.47 | 267.51 | 0.51 | target |
| L/photo_rgb.png PNG | 1,584.91 | 2,045.11 | 0.77 | 985.62 | 2,038.42 | 0.48 | target |
| M/photo_rgb.png WebP q80 | 518.01 | 169.82 | 3.05 | 230.26 | 164.14 | 1.40 | target |
| L/photo_rgb.png WebP q80 | 4,047.22 | 1,286.26 | 3.15 | 1,778.65 | 1,263.37 | 1.41 | target |
| M/photo_rgb.png WebP lossless | 760.06 | 102.40 | 7.42 | 530.18 | 103.21 | 5.14 | outside (no bar set) |
| L/photo_rgb.png WebP lossless | 7,239.33 | 1,510.63 | 4.79 | 5,663.37 | 1,517.50 | 3.73 | outside (no bar set) |

PNG time is now almost all the runtime's zlib: on net8.0 the same encode takes about twice as long.

### Thumbnail pipelines

Bytes to bytes through `ImageRenderer.Render`. Target 1.0x Skia; acceptable 2x.

| Case | Before | Skia | Ratio | After | Skia | Ratio | Mark |
|---|---:|---:|---:|---:|---:|---:|---|
| L/photo_baseline.jpg to 400 JPEG q85 | 82.24 | 114.63 | 0.72 | 38.98 | 111.68 | 0.35 | target |
| Phone/phone_orient6.jpg upright to 600 JPEG q85 | 169.77 | 596.57 | 0.28 | 81.37 | 582.57 | 0.14 | target |
| L/photo_rgb.png to 1280 WebP q75 | 1,118.18 | 670.91 | 1.67 | 613.68 | 672.79 | 0.91 | target |
| M/photo_rgba.png flattened to JPEG q80 | 70.39 | 55.47 | 1.27 | 44.11 | 55.77 | 0.79 | target |

### Allocation

The byte array encoders now write into a pooled stream, so apart from the returned array an encode
allocates about 300 B (JPEG), 440 B (PNG), 8 to 16 KB (lossless WebP) and 9 KB (lossy WebP; 13 KB
with alpha). Before, the `MemoryStream` and its copy cost 2.5 MB for an L JPEG and 30 MB for an L PNG.
JPEG sample decoding allocates 4 to 10 KB beside the pooled pixels, and 19 KB for progressive files.

### Cold start

The first operations in a fresh process run before the JIT has optimised the hot loops, which is
what a worker or low-traffic site pays after each start. Five fresh processes each (three for the
rendition), net10.0, ms, median; "runs 3 to 12" is the steady figure. Raw:
[cold-start.txt](../benchmarks/results/phase6-after/cold-start.txt).

| Operation | First | First 3 (sum) | Runs 3 to 12 (median) | First, ReadyToRun |
|---|---:|---:|---:|---:|
| Decode M/photo_baseline.jpg (samples) | 170 | 378 | 7.5 | 108 |
| Decode L/photo_baseline.jpg (samples) | 586 | 695 | 54 | - |
| Decode Phone/phone_orient6.jpg (samples) | 658 | 880 | 110 | 653 |
| Thumbnail L/photo_baseline.jpg to 400 JPEG | 505 | 702 | 40 | - |
| Thumbnail Phone/phone_orient6.jpg to 400 JPEG | 474 | 673 | 62 | 306 |
| Thumbnail M/photo_rgba.png to 400 JPEG | 319 | 514 | 47 | 219 |
| Rendition L/photo_rgb.png to 1280 WebP q75 | 2,271 | 3,563 | 611 | 1,744 |

Publishing the host with `PublishReadyToRun` cuts the first operation by about a third where the
work is short, but the methods that use 256-bit vectors are still compiled at run time, so the
largest images gain little.

JPEG encoding marks its per-block DCT passes and colour rows `AggressiveOptimization` (see
`AGENTS.md`): in a fresh process, encodes 2 to 5 of an M photo take about 17 ms against 57 ms
without it, but encodes 6 to 9 take about 18 ms against 7 ms until the rest of the encoder is
optimised; the first ten take 245 ms against 359 ms in total.

### Findings outside the bars

- **Lossless WebP was 3.7 to 5.1 times SkiaSharp's time.** TFM.Imaging wrote what libwebp writes
  at method 4, SkiaSharp encodes at method 0. Closed since by encoding at SkiaSharp's effort by
  default (next section).
- **Progressive JPEG decoding is 2 to 6% behind ImageSharp** on three of the four progressive rows,
  while 8 to 15% ahead of SkiaSharp. Baseline, grey and CMYK files are ahead of both.
- **Progressive JPEG decoding allocates 19 KB** beside the pooled buffers, above the 10 KB goal.
- **Lossy WebP's first encode in a fresh process got slower**: about 1.39 s against 1.18 s before
  tuning (M photo), while every later encode is about 2.2 times faster.
- **Cold start is large next to steady state** (table above): a first thumbnail costs 7 to 13
  times a warm one. A host that serves its first images after each start should warm up with one
  render at start-up, or publish ReadyToRun.

## WebP at SkiaSharp's effort

SkiaSharp 3.119 encodes lossy WebP at libwebp's method 3 and lossless at method 0 (read from
Skia's `SkWebpEncoderImpl.cpp`). TFM.Imaging now does the same by default, byte for byte what
libwebp writes at those methods (lossy frames, of opaque images at that commit and of images
with transparency since; every lossless file), with
method 4 behind `WebPEncodeOptions.HigherEffort` and `RenderOptions.WebPHigherEffort`. Same
`--job short` run, encode and thumbnail classes only, at `bbcf346`, ms. Raw:
[webp-effort](../benchmarks/results/webp-effort/).

| Case | TFM.Imaging | Skia | Ratio | Phase 6 ratio (method 4) |
|---|---:|---:|---:|---:|
| M/photo_rgb.png WebP lossless | 88.63 | 98.32 | 0.90 | 5.14 |
| L/photo_rgb.png WebP lossless | 1,296.41 | 1,462.55 | 0.89 | 3.73 |
| M/photo_rgb.png WebP q80 | 231.14 | 163.55 | 1.41 | 1.40 |
| L/photo_rgb.png WebP q80 | 1,727.62 | 1,249.61 | 1.38 | 1.41 |
| L/photo_rgb.png to 1280 WebP q75 | 596.26 | 668.46 | 0.89 | 0.91 |

- Lossless at method 0 writes files about 21% larger than method 4 on the corpus photos, and up to
  76% larger on grey photos and diagrams.
- Lossy gains no time: libwebp's methods 3 and 4 run the same loop and differ only in how texture
  is weighed, so the files are within a percent of each other. The remaining 1.4x is tuning.
- An alpha plane can take longer at method 3 than at method 4 (M/photo_rgba.png lossy q80, 347 ms
  against 287 ms, measured by alternation outside this run), for a smaller ALPH chunk.

### Lossy WebP with transparency as libwebp writes it

Since then a lossy file of an image with transparency is made as libwebp makes it by default:
chroma averaged weighted by alpha, transparent areas flattened, and the alpha plane filtered when
libwebp's estimate says so (two codings of the plane at method 4, or above 192 alpha levels).
Before and after, lossy quality 80, the two builds alternated in one process on .NET 10, median
ms and bytes. PSNR is over the opaque pixels within 2 pixels of any transparency, against the
source, in dB.

| Case | Method | Before ms | After ms | Before B | After B | Edge PSNR before | after |
|---|---:|---:|---:|---:|---:|---:|---:|
| M/photo_rgba.png 1024x768 | 3 | 368.6 | 354.3 | 42,516 | 42,914 | 38.33 | 38.44 |
| M/photo_rgba.png 1024x768 | 4 | 277.6 | 267.2 | 43,214 | 43,548 | 38.36 | 38.51 |
| source_alpha_disc_97x61.png | 3 | 4.07 | 3.77 | 2,100 | 1,832 | 34.15 | 34.90 |
| source_alpha_disc_97x61.png | 4 | 4.80 | 6.45 | 2,006 | 1,666 | 34.38 | 34.90 |
| source_alpha_cutout_120x88.png | 3 | 4.84 | 4.39 | 1,460 | 1,558 | 24.26 | 25.62 |
| source_alpha_cutout_120x88.png | 4 | 4.81 | 4.42 | 1,470 | 1,560 | 24.27 | 25.62 |
| source_rgba_alpha_ramp_96x64.png | 3 | 3.46 | 2.66 | 1,012 | 942 | 20.13 | 20.35 |
| source_rgba_alpha_ramp_96x64.png | 4 | 3.91 | 4.33 | 1,016 | 950 | 20.17 | 20.41 |

The last three are test fixtures (`tests/fixtures/webp-lossy-encode`, `webp-lossless`).

- Time is within a few percent either way on the photograph. A second coding of the plane at
  method 4 shows on small images with many alpha levels (the 97 x 61 disc, 34% longer).
- Size moves both ways, by up to a sixth on the small images and under 1% on the photograph: a
  filtered plane and flattened transparent areas save bytes, while weighted chroma keeps edges
  that the plain average blurred into the hidden colour, which costs some.
- Edges next to transparency are better in every case here. Over partly transparent pixels
  alone, counted without regard to how transparent they are, the 97 x 61 disc lost 0.25 dB
  while its file shrank by 13% to 17%; the other cases gained.

## Real photographs

The generated `photo_` files are noise, which a camera's picture is not. Four CC0
photographs ([PHOTO-SOURCES.md](../benchmarks/corpus/PHOTO-SOURCES.md)) were added to every class.
Full `--job short` run of all 436 rows at `ad3a00d` (62 minutes), ms, TFM.Imaging against the Skia
row of the same run. JPEG decode is the sample decode (`TfmImagingSamples`). Raw:
[real-photos](../benchmarks/results/real-photos/).

| Case | TFM.Imaging | Skia | Ratio | Same case on `photo_` |
|---|---:|---:|---:|---:|
| Decode M/real_lake.jpg | 6.88 | 9.94 | 0.69 | |
| Decode L/real_lake.jpg | 52.96 | 71.64 | 0.74 | |
| Decode L/real_foliage.jpg | 71.84 | 92.70 | 0.77 | |
| Decode L/real_foliage_progressive.jpg | 197.69 | 205.29 | 0.96 | |
| Decode M/real_lake_progressive.jpg | 15.50 | 18.26 | 0.85 | |
| Decode Phone/real_lake_orient6.jpg | 103.77 | 139.70 | 0.74 | |
| Decode L/real_foliage.png | 163.71 | 152.83 | 1.07 | |
| Decode L/real_lake.png | 143.18 | 119.91 | 1.19 | |
| Resize L/real_bridge.png to 1600 | 86.96 | 466.71 | 0.19 | 0.17 |
| Resize L/real_foliage.png to 400 | 37.18 | 36.03 | 1.03 | 1.03 |
| Encode L/real_lake.png JPEG q85 | 48.25 | 169.61 | 0.28 | 0.29 |
| Encode L/real_foliage.png JPEG q85 | 67.86 | 221.66 | 0.31 | 0.29 |
| Encode L/real_lake.png PNG | 1,173.97 | 2,173.36 | 0.54 | 0.47 |
| Encode L/real_foliage.png PNG | 1,087.42 | 1,461.44 | 0.74 | 0.47 |
| Encode L/real_lake.png WebP lossless | 2,514.21 | 2,766.50 | 0.91 | 0.95 |
| Encode L/real_foliage.png WebP lossless | 1,043.66 | 1,089.57 | 0.96 | 0.95 |
| Encode L/real_lake.png WebP q80 | 1,698.67 | 1,254.72 | 1.35 | 1.38 |
| Encode L/real_foliage.png WebP q80 | 2,670.62 | 1,798.60 | 1.48 | 1.38 |
| Thumbnail L/real_bridge.jpg to 400 JPEG | 47.67 | 116.96 | 0.41 | 0.35 |
| Thumbnail Phone/real_lake_orient6.jpg to 600 JPEG | 89.80 | 557.19 | 0.16 | 0.14 |
| Thumbnail L/real_room.png to 1280 WebP q75 | 544.42 | 634.30 | 0.86 | 0.89 |

- The `photo_` results hold on real photographs: every ratio is within a few points of the
  generated case except PNG encode, still faster than Skia but less so (0.54x and 0.74x against
  0.47x): Skia's own time varies more between the two photographs than ours.
- Lossy WebP stays the one encode slower than Skia, 1.35x to 1.48x; the foliage, with the most fine
  detail, is the slowest.
- Full-size PNG decode is 0.82x to 1.19x Skia on the photographs (M/real_foliage.png 19.67 against
  23.84 ms, M/real_lake.png 20.09 against 18.90), better than the 1.20x to 1.40x on the `photo_`
  files of this run.
- The generated rows of this run agree with the `webp-effort` run within ShortRun noise (largest
  difference: L lossless WebP 6% slower, a path no commit since touched).

## PNG Fastest at zlib level 2

On .NET 10 the BCL deflates with zlib-ng, whose level 1 (`CompressionLevel.Fastest`) wrote PNGs
32% to 63% larger than Balanced here. The net10.0 build now uses level 2 for Fastest (and the net9.0
and net11.0 builds added since, whose zlib behaves the same); the net8.0 build, Balanced and
Smallest are unchanged. `PngCompressionBenchmarks`, `--job short`, .NET 10,
run before (`9dffe15`) and after (`9171267`) one after the other. Size is the allocation per
encode, which is the returned file within about 0.2%. Raw:
[png-fastest](../benchmarks/results/png-fastest/).

| Fastest, L | Before ms | After ms | Before MB | After MB | Against Balanced, before | after | Ratio to Skia level 1, before | after |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| diagram_rgb.png | 44.08 | 46.29 | 0.41 | 0.26 | +63% | +2.2% | 0.17 | 0.19 |
| photo_rgb.png | 451.30 | 572.78 | 12.97 | 8.34 | +60% | +3.1% | 0.68 | 0.86 |
| real_lake.png | 378.13 | 488.65 | 10.34 | 7.18 | +58% | +9.7% | 0.62 | 0.81 |
| real_foliage.png | 507.22 | 808.50 | 16.65 | 12.80 | +32% | +1.1% | 0.55 | 0.88 |

- Balanced and Smallest, unchanged code, agree between the two runs within about 3%, so the
  Fastest differences are the change and not drift.
- Fastest takes 0.42x to 0.75x Balanced's time for the whole encode (filtering costs the same at
  every level), and stays faster than Skia's level 1 everywhere. On detailed photographs such as
  the foliage it saves only about a quarter of Balanced's time.
- Smallest is 2.7x Skia's level 9 time on the generated noise photo (5.4 s against 2.0 s) but
  0.71x to 0.79x on the real photographs; unrelated to this change.
- Measured and not taken: run-length-only (as fast as level 1 but up to 114% larger than
  Balanced on flat graphics) and level 9 Filtered for Smallest (larger than Balanced on some files).

## Metadata against MetadataExtractor

`MetadataBenchmarks`, against MetadataExtractor 2.9.3, the library a media catalogue would
otherwise read metadata with. The input is a corpus photograph (1024x768) given what a camera and
an editor leave in one, written by this library's own `MetadataRewriter`: an EXIF block of about
50 entries with a GPS directory, an 8 KiB maker note and a thumbnail, an XMP packet of 24
properties, an ICC profile and 17 IPTC datasets. MetadataExtractor reads every directory from
these files (EXIF, GPS, the thumbnail's, XMP, ICC, the Photoshop resources and IPTC) and throws
nothing inside, so both sides do the same work.

This run was on a different machine from the tables above: Intel Xeon Gold 6138 (20 cores),
Windows 11, .NET 10.0.16, x64, 6 warm-up and 12 measured iterations (December 2026). Mean
microseconds; raw results in `benchmarks/results/metadata/`.

| Work | File | MetadataExtractor | TFM.Imaging | Time | Allocated |
|---|---|---:|---:|---:|---:|
| Read | JPEG | 313 | 18.5 | 0.06x | 28.9 KB against 168 KB |
| Read | PNG | 325 | 44.8 | 0.14x | 30.3 KB against 167 KB |
| Read | WebP | 278 | 14.1 | 0.05x | 24.8 KB against 191 KB |
| Read and describe every value | JPEG | 489 | 107 | 0.22x | 66.9 KB against 193 KB |
| Read and describe every value | PNG | 692 | 158 | 0.23x | 68.3 KB against 192 KB |
| Read and describe every value | WebP | 425 | 103 | 0.24x | 62.8 KB against 214 KB |
| GPS position only | JPEG | 315 | 5.5 | 0.02x | 3.3 KB against 169 KB |
| GPS position only | PNG | 337 | 5.9 | 0.02x | 3.3 KB against 168 KB |
| GPS position only | WebP | 286 | 5.3 | 0.02x | 3.3 KB against 192 KB |

- **Read** is each library's call that finds and parses the metadata. MetadataExtractor parses
  everything then; TFM.Imaging parses EXIF and leaves the XMP packet until a property is asked
  for, which is most of the difference. The PNG is slower than the others because its profile has
  to be inflated.
- **Read and describe** is the catalogue's whole job: every EXIF value as text, every XMP
  property, the profile's name, every IPTC dataset. Both sides have then parsed and formatted
  everything, so this is the like-for-like row: 4.1 to 4.6 times faster.
- **GPS position only** asks one question. `MetadataReadOptions.Kinds = Gps` reads the GPS
  directory and nothing else; MetadataExtractor has no way to read less than everything.
- MetadataExtractor's own timings varied by 6% to 25% from iteration to iteration (TFM.Imaging's
  by 1% to 4%), so read its figures as about 0.3 ms rather than to the microsecond.

Writing has no counterpart, since MetadataExtractor only reads. Removing all metadata without
re-encoding (`MetadataRewriter.Strip`) took 8 microseconds for the 42 KB WebP, 146 for the 119 KB
JPEG and 486 for the 1 MB PNG: the time is the copy of the file. Removing only the GPS position
took 112, 301 and 886, since the EXIF block and the XMP packet are read and the EXIF block is
written again.

## Reproduce

```powershell
python benchmarks/corpus/generate_corpus.py
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short

# The metadata table alone, as it was measured
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*MetadataBenchmarks*' --warmupCount 6 --iterationCount 12 --launchCount 1
```

Cold start and end to end: see [benchmarks/README.md](../benchmarks/README.md).

