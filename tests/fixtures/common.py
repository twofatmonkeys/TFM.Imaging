"""Shared helpers for the fixture generators.

Each format has a generate_<format>.py beside this file. It writes its fixtures into the folder
named after the format and a manifest.json describing what each fixture must decode to. The
fixtures are committed; the generators are kept so they can be reproduced and extended.

Run from this folder with:  python generate_<format>.py
Needs Pillow (encoders only, except where a manifest says it used Pillow's decoder).
"""
import hashlib
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))


def lcg(seed):
    """A small deterministic pseudo random byte stream, so fixtures are identical on every run."""
    state = seed & 0xFFFFFFFF
    while True:
        state = (1664525 * state + 1013904223) & 0xFFFFFFFF
        yield (state >> 24) & 0xFF


def photo_rgb(width, height, seed=1):
    """Photo-like RGB content: smooth gradients with mild noise and a few hard edges, so it
    compresses like a photograph rather than like flat colour or pure noise."""
    noise = lcg(seed)
    out = bytearray(width * height * 3)
    i = 0
    for y in range(height):
        for x in range(width):
            n = next(noise) >> 4
            edge = 64 if (x // max(1, width // 5) + y // max(1, height // 4)) % 2 else 0
            out[i] = (x * 255 // max(1, width - 1) + n) & 0xFF
            out[i + 1] = (y * 255 // max(1, height - 1) + edge) & 0xFF
            out[i + 2] = ((x + y) * 128 // max(1, width + height) + 64 + (n >> 1)) & 0xFF
            i += 3
    return bytes(out)


def alpha_ramp(width, height):
    """An alpha plane that ramps across the image and has a fully transparent and a fully opaque band."""
    out = bytearray(width * height)
    for y in range(height):
        for x in range(width):
            a = x * 255 // max(1, width - 1)
            if y < height // 8:
                a = 0
            elif y >= height - height // 8:
                a = 255
            out[y * width + x] = a
    return bytes(out)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def rgba_from_rgb(rgb, alpha=None):
    n = len(rgb) // 3
    out = bytearray(n * 4)
    for p in range(n):
        out[4 * p:4 * p + 3] = rgb[3 * p:3 * p + 3]
        out[4 * p + 3] = 255 if alpha is None else alpha[p]
    return bytes(out)


def write_manifest(folder, entries):
    """entries: list of dicts. Written sorted by file so diffs stay readable."""
    path = os.path.join(HERE, folder, "manifest.json")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(sorted(entries, key=lambda e: e["file"]), f, indent=2)
        f.write("\n")


def write_bytes(folder, name, data):
    path = os.path.join(HERE, folder, name)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)
