"""Score CLI ANSI output against source frames. Requires FFmpeg, NumPy and macOS Swift."""
import argparse
import json
from pathlib import Path
import re
import subprocess
import tempfile

import numpy as np


def cells(text):
    fg, bg = [255] * 3, [0] * 3
    for sgr, char in re.findall(r"\033\[([\d;]+)m|([⠀-⣿▀▄█ ])", text):
        if char:
            yield char, fg, bg
            continue
        codes = list(map(int, sgr.split(";")))
        while codes:
            code = codes.pop(0)
            if code == 0:
                fg, bg = [255] * 3, [0] * 3
            elif code in (38, 48) and codes.pop(0) == 2:
                if code == 38:
                    fg = codes[:3]
                else:
                    bg = codes[:3]
                codes = codes[3:]
            else:
                raise ValueError("Expected 24-bit ANSI output")


def score(source, frames, font):
    fg, bg, coverage = [], [], []
    blocks = {"▀": [1] * 4 + [0] * 4, "▄": [0] * 4 + [1] * 4, "█": [1] * 8, " ": [0] * 8}
    for char, front, back in frames:
        fg.append(front)
        bg.append(back)
        coverage.append(blocks[char] if char in blocks else font[ord(char) - 0x2800])
    a = np.array(coverage)[:, :, None]
    painted = np.sqrt(a * np.square(np.array(fg, float)[:, None, :]) +
                      (1 - a) * np.square(np.array(bg, float)[:, None, :]))
    y = (painted * [0.299, 0.587, 0.114]).sum(2)
    residual = source - source.mean(1, keepdims=True)
    tone = np.sqrt(np.mean((source.mean(1) - y.mean(1)) ** 2))
    # Project onto reference detail so unrelated dithering noise earns no credit.
    energy = np.sum(residual ** 2)
    detail = 100 * np.sum(y * residual) / energy if energy else np.nan
    return y.mean(), tone, detail, np.sqrt(np.mean((source - y) ** 2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("video", type=Path)
    parser.add_argument("--frames", type=int, default=14)
    args = parser.parse_args()
    fonts = json.loads(subprocess.check_output(["swift", Path(__file__).with_name("measure-glyphs.swift")]))
    print("Full glyph ink", {k: round(float(np.mean(v[255])), 3) for k, v in fonts.items()})
    with tempfile.TemporaryDirectory() as tmp:
        subprocess.run(["ffmpeg", "-v", "error", "-i", args.video, "-vf", "fps=10,scale=160:88:flags=lanczos",
                        "-frames:v", str(args.frames), "-pix_fmt", "rgb24", f"{tmp}/%05d.png"], check=True)
        files = sorted(Path(tmp).glob("*.png"))
        raw = subprocess.check_output(["ffmpeg", "-v", "error", "-i", f"{tmp}/%05d.png",
                                       "-pix_fmt", "rgb24", "-f", "rawvideo", "-"])
        rgb = np.frombuffer(raw, "u1").reshape(-1, 22, 4, 80, 2, 3).transpose(0, 1, 3, 2, 4, 5)
        source = (rgb.reshape(-1, 8, 3) * [0.299, 0.587, 0.114]).sum(2)
        print(f"{len(files)} frames, source mean {source.mean():.2f}")
        print("Mode        Mean    Tone RMSE   Detail %   Pixel RMSE")
        for mode in ["--blocks", "--braille", "--dual"]:
            frames = []
            for path in files:
                output = subprocess.check_output([args.cli.resolve(), path, mode, "--gamma", "1",
                                                  "-w", "80", "--height", "22", "--char-aspect", "0.5"],
                                                 text=True)
                frames.extend(cells(output))
            if len(frames) != len(source):
                raise ValueError(f"{mode} did not return 80x22 cells per frame")
            scores = [score(source, frames, font) for font in fonts.values()]
            print(f"{mode:10}", " ".join(f"{x:9.2f}" for x in np.mean(scores, axis=0)))


if __name__ == "__main__":
    main()
