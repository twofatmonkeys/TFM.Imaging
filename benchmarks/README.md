# Benchmarks

Measures TFM.Imaging against SixLabors.ImageSharp 3.1.12 (the version TFM.Scryber.Core ships) on
a generated corpus. The results and their reading are in `docs/benchmarks.md`.

## Run

```powershell
# 1. Generate the corpus once (about 30 seconds, about 230 MB, gitignored)
python benchmarks/corpus/generate_corpus.py

# 2. Run everything (long: allow an hour on a quiet machine)
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*'

# One file, or one size, with CORPUS_FILTER (a substring of "SIZE/name.ext")
$env:CORPUS_FILTER = 'L/photo_rgb.png'
dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*'
```

Results land in `BenchmarkDotNet.Artifacts/results/`. Measure on a machine doing nothing else:
parallel builds or tests make the numbers meaningless.

## What each method measures

| Method | Work |
|---|---|
| `ImageSharp` | `Image.Load<Rgba32>`, then the copy into RGB24 rows and an alpha plane that TFM.Scryber.Core's ImageSharp classes do before writing a PDF image stream. The baseline. |
| `ImageSharpIdentify` | `Image.Identify`: header only. The fair comparison for JPEG, whose samples TFM.Imaging never decodes. |
| `TfmImaging` | `ImageDecoder.Decode` with default options: PDF-ready samples, or the data still encoded where a PDF can embed it as is (JPEG, most PNGs, single-strip CCITT). |
| `TfmImagingSamples` | The same with `AllowEncoded = false`, forcing a full decode, to show the decoders themselves. JPEG reports an error here by design. |

ImageSharp allocates pixel memory from its own pool outside the managed heap, so BenchmarkDotNet's
"Allocated" column understates it; compare allocation only between TFM.Imaging runs.

The project is not in the solution on purpose: ImageSharp 3.1.12 carries NuGet vulnerability
advisories, which CI treats as errors, and the benchmarks are run by hand, not in CI.
