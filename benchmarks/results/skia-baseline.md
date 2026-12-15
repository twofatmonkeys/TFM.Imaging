# SkiaSharp baseline

SkiaSharp 3.119.2 rows, measured before TFM.Imaging decodes JPEG samples, resizes or encodes. They
are the "before" for those capabilities. Raw reports: `skia-baseline-*.csv`.

Machine: Intel Xeon Gold 6138 (20 cores, 20 threads), Windows 11, .NET 10.0.16, x64.
BenchmarkDotNet `--job short`, mean ms. This is not the machine behind the other files in this
folder, so compare only within this run.

## JPEG decode

`DecodeBenchmarks` with `CORPUS_FILTER=.jpg`. ImageSharp loads to RGBA32 and copies into RGB rows
and an alpha plane; Skia decodes to its native 32-bit layout.

| File | ImageSharp | Skia | Skia / ImageSharp |
|---|---:|---:|---:|
| M/photo_baseline.jpg (4:2:0) | 7.67 | 9.73 | 1.27 |
| M/photo_baseline_444.jpg | 11.04 | 13.89 | 1.26 |
| M/photo_progressive.jpg | 15.12 | 18.89 | 1.25 |
| M/photo_progressive_444.jpg | 24.10 | 28.05 | 1.16 |
| M/photo_grey.jpg | 5.06 | 4.79 | 0.95 |
| M/photo_cmyk.jpg | 15.31 | 17.60 | 1.15 |
| M/photo_exiffirst.jpg | 7.71 | 9.78 | 1.27 |
| L/photo_baseline.jpg (4:2:0) | 65.7 | 71.3 | 1.08 |
| L/photo_baseline_444.jpg | 89.4 | 104.7 | 1.17 |
| L/photo_progressive.jpg | 119.0 | 135.0 | 1.13 |
| L/photo_progressive_444.jpg | 208.2 | 211.7 | 1.02 |
| L/photo_grey.jpg | 40.3 | 35.2 | 0.87 |
| L/photo_cmyk.jpg | 129.2 | 130.4 | 1.01 |
| L/photo_exiffirst.jpg | 62.9 | 72.0 | 1.15 |
| Phone/phone_orient6.jpg (4032x3024) | 143.4 | 146.5 | 1.02 |

On this machine Skia decodes JPEG no faster than ImageSharp 3.1.12, so for the JPEG decoder,
"faster than ImageSharp" is the stricter of the two targets.

## Resize

`ResizeBenchmarks`: decoded pixels to fit a square box, linear filtering with linear mipmaps.

| Case | Skia |
|---|---:|
| L/photo_rgb.png to 1600 | 478.5 |
| L/photo_rgb.png to 400 | 39.8 |
| M/photo_rgb.png to 160 | 6.43 |

## Encode

`EncodeBenchmarks`: decoded photo to a file.

| File | JPEG q85 | PNG | WebP q80 | WebP lossless |
|---|---:|---:|---:|---:|
| M/photo_rgb.png | 23.6 | 267.7 | 165.4 | 103.3 |
| L/photo_rgb.png | 175.1 | 2,083.9 | 1,271.8 | 1,704.1 |

The L lossless WebP row varied by ±10% (StdDev 174 ms); the others within 2%.

## Thumbnail pipelines

`ThumbnailBenchmarks`: uploaded bytes to stored bytes.

| Case | Skia |
|---|---:|
| L/photo_baseline.jpg to 400 JPEG q85 | 115.0 |
| Phone/phone_orient6.jpg oriented to 600 JPEG q85 | 577.1 |
| L/photo_rgb.png to 1280 WebP q75 | 674.1 |
| M/photo_rgba.png flattened to JPEG q80 | 59.6 |

The phone case decodes 12 megapixels, rotates them at full size, then resizes: decoding (146 ms)
is the smaller part. Decoding at a reduced size and orienting after the resize is where TFM.Imaging
can be faster than this baseline.
