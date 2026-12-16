"""Compares cold-start time of two TFM.Imaging builds, in fresh processes.

    python coldstart.py <reps> <default|samples|thumbnail|rendition> <build A dll> <build B dll> <corpus file>...

Each build is a built TFM.Imaging.ColdStart.dll (build the tool once per TFM.Imaging version to
compare). Corpus files are paths relative to benchmarks/corpus/out, for example M/photo_rgb.png.
default and samples decode; thumbnail renders to a 400 JPEG and rendition to a 1280 WebP.
For each file, the builds run alternately <reps> times; each run does the operation 12 times in a
fresh process. Printed per build: first run, first 3, all 12, and the median of runs 3 to 12,
each the median over the processes with the minimum in brackets.
"""
import os
import statistics
import subprocess
import sys

DECODES = 12
CORPUS = os.path.join(os.path.dirname(os.path.abspath(__file__)), "corpus", "out")


def run(dll, path, mode):
    out = subprocess.run(["dotnet", dll, path, mode, str(DECODES)], capture_output=True, text=True, check=True)
    return [float(t) for t in out.stdout.split()]


def summary(runs, pick):
    values = [pick(r) for r in runs]
    return f"{statistics.median(values):8.2f} [{min(values):7.2f}]"


def main():
    reps, mode, builds, files = int(sys.argv[1]), sys.argv[2], sys.argv[3:5], sys.argv[5:]
    print(f"{'file':32s} {'build':5s} {'first':>18s} {'first 3':>18s} {'all 12':>18s} {'median 3-12':>18s}")
    for f in files:
        results = [[] for _ in builds]
        for _ in range(reps):
            for i, b in enumerate(builds):
                results[i].append(run(b, os.path.join(CORPUS, f), mode))
        for label, r in zip("AB", results):
            print(f"{f:32s} {label:5s} {summary(r, lambda t: t[0])} {summary(r, lambda t: sum(t[:3]))} "
                  f"{summary(r, sum)} {summary(r, lambda t: statistics.median(t[2:]))}", flush=True)


if __name__ == "__main__":
    main()
