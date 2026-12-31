"""Run with python3 scripts/check-media.py PATH_TO_CLI [VIDEO ...]. Requires FFmpeg and ffprobe."""

import argparse
import json
import subprocess
import tempfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

SAMPLES = Path(__file__).resolve().parents[1] / "samples"
MODES = ("ascii", "blocks", "braille", "dual", "matrix")


def run(*args):
    result = subprocess.run(args, capture_output=True, timeout=45)
    if result.returncode:
        raise RuntimeError(f"{args} failed: {result.stderr[-600:]!r}")
    return result.stdout


def play(cli, path):
    output = run(cli, path, "--dual", "-w", "44", "--speed", "8", "--loop", "1")
    if len(output) < 80:
        raise RuntimeError(f"No rendered content for {path}")


def export(cli, video, mode, target):
    run(cli, video, "--" + mode, "-w", "44", "--duration", "1", "--fps", "4", "-o", target)
    count = run("ffprobe", "-v", "error", "-count_frames", "-select_streams", "v:0",
                "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", target)
    if int(count) < 2:
        raise RuntimeError(f"Expected animated output for {video} in {mode} mode")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("videos", type=Path, nargs="*")
    args = parser.parse_args()
    cli = args.cli.resolve()
    samples = [p for p in SAMPLES.rglob("*") if p.suffix.lower() in {".gif", ".json", ".cidz"}]
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        landscape, portrait = root / "earth.webm", root / "portrait.mkv"
        run("ffmpeg", "-v", "error", "-i", SAMPLES / "earth_blocks.gif", "-t", "3",
            "-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-speed", "6", landscape)
        run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=360x640:rate=15",
            "-t", "2", "-c:v", "ffv1", portrait)
        videos = [landscape, portrait, *args.videos]
        with ThreadPoolExecutor(max_workers=3) as pool:
            jobs = [pool.submit(export, cli, video, mode, root / f"{i}-{mode}.gif")
                    for i, video in enumerate(videos) for mode in MODES]
            jobs.extend(pool.submit(play, cli, path) for path in samples)
            for job in jobs:
                job.result()

        # An ASCII fallback can produce a valid GIF. Check the selected renderer too.
        document = root / "rain.json"
        run(cli, portrait, "--matrix", "--matrix-alphabet", "XYZ", "--duration", "1",
            "--fps", "4", "-w", "44", "-o", document)
        header, *records = map(json.loads, document.read_text(encoding="utf-8-sig").splitlines())
        frames = [r["Content"] for r in records if r["@type"] == "Frame"]
        if header["RenderMode"] != "Matrix" or not any("X" in frame for frame in frames):
            raise RuntimeError("Matrix export ignored the selected mode or alphabet")
        print(f"Passed {len(samples)} samples, {len(videos) * len(MODES)} GIF exports and Matrix JSON")


if __name__ == "__main__":
    main()
