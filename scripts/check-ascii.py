"""Measure plain ASCII using native glyphs on macOS. Requires NumPy, Swift and FFmpeg."""
import argparse
import json
from pathlib import Path
import subprocess

import numpy as np


def correlation(a, b):
    return np.corrcoef(a.ravel(), b.ravel())[0, 1]


def score(target, ink):
    # Normalize by the darkest printable glyph of this font.
    reference = target.mean(axis=1, keepdims=True)
    fill = ink.mean(axis=1, keepdims=True)
    return (correlation(reference, fill),
            correlation(target - reference, ink - fill),
            np.sqrt(np.mean((reference - fill) ** 2)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("images", type=Path, nargs="*")
    args = parser.parse_args()
    samples = Path(__file__).resolve().parents[1] / "samples"
    atlas = json.loads(subprocess.check_output([
        "swift", Path(__file__).with_name("measure-glyphs.swift"), "--ascii"
    ]))
    fonts = [np.array(v) for v in atlas.values()]
    print("Image                  Fill correlation   Detail correlation   Fill RMSE")
    for image in args.images or [samples / "mountain.jpg", samples / "portrait.jpg"]:
        text = subprocess.check_output([args.cli.resolve(), image, "-a", "--no-color", "-w", "80",
                                        "--max-height", "80", "--gamma", "1"], text=True)
        lines = text.splitlines()
        w, h = len(lines[0]), len(lines)
        codes = np.array([ord(c) - 32 for line in lines for c in line])
        if len(codes) != w * h or np.any((codes < 0) | (codes > 94)):
            raise ValueError("Expected a rectangular printable ASCII frame")
        raw = subprocess.check_output(["ffmpeg", "-v", "error", "-i", image, "-frames:v", "1",
                                       "-vf", f"scale={w*2}:{h*3}:flags=area",
                                       "-pix_fmt", "gray", "-f", "rawvideo", "-"])
        target = np.frombuffer(raw, "u1").reshape(h, 3, w, 2).transpose(0, 2, 1, 3).reshape(-1, 6) / 255
        results = [score(target, font[codes] / font.mean(1).max()) for font in fonts]
        print(f"{image.name:22}", " ".join(f"{x:16.3f}" for x in np.mean(results, axis=0)))


if __name__ == "__main__":
    main()
