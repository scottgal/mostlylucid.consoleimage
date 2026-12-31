"""Smoke-test the installed CLI and its generated manual. Requires FFmpeg and ffprobe."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("cli", type=Path)
cli = parser.parse_args().cli.resolve(strict=True)
repo = Path(__file__).resolve().parents[1]


def run(*args):
    result = subprocess.run([cli, *args], cwd=root, stdin=subprocess.DEVNULL, timeout=30,
                            capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError(f"{args}: {result.stderr[-600:]}")
    return result.stdout


def probe(path):
    return json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-show_entries", "stream=width,height,nb_frames", "-of", "json", path
    ], cwd=root))["streams"][0]


with tempfile.TemporaryDirectory() as folder:
    root = Path(folder)
    shutil.copy(repo / "samples/mountain.jpg", root / "photo.jpg")
    shutil.copy(repo / "samples/moviebill-logo.gif", root / "animation.gif")
    version = run("--version").strip().split("+")[0]
    assert version and version in run() and version in run("--help")
    assert version in run("man") and version in run("man", "--roff")
    assert len(run().splitlines()) <= 4
    assert len(run("--help").splitlines()) <= 15
    manual = run("man")
    assert "--dual-strategy" in manual and "transcribe" in manual
    assert ".SH OPTIONS" in run("man", "--roff")
    for command in ("tools", "transcribe", "config", "plex"):
        assert "Usage:" in run(command, "--help")

    # A manual slideshow waits for a key. Capture the first frame, including
    # its cursor position, then stop the child without requiring a terminal.
    for flag in ([], ["--hide-info"], ["--no-header"]):
        with subprocess.Popen([cli, "*.jpg", "--slide-delay", "0", "-w", "32", *flag],
                              cwd=root, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE) as slide:
            try:
                slide.communicate(timeout=2)
                raise AssertionError("Manual slideshow exited before receiving input")
            except subprocess.TimeoutExpired:
                slide.kill()
                frame, errors = slide.communicate()
        assert (b"[1/1]" in frame) == (not flag), (flag, frame[:120], errors[:120])
        row = b"1" if flag else b"2"
        assert b"\x1b[?25l\x1b[" + row + b";1H" in frame, (flag, frame[:120], errors[:120])

    # Test each documented spelling independently through the real parser.
    # --save-template exits before playback, network, or device operations.
    tested = set()
    source = (repo / "ConsoleImage/CliOptions.cs").read_text()
    types = {key: kind for key, kind in re.findall(r'(\w+) = new Option<([^>]+)>', source)}
    names = dict(re.findall(r'(\w+) = new Option<[^>]+>\("([^"]+)"', source))
    args = {"--mode": "ascii", "--template": "input.json", "--frame-step": "2",
            "--start": "0", "--duration": "1", "--end": "1", "--start-minutes": "0",
            "--end-minutes": "1", "--duration-minutes": "1"}
    (root / "input.json").write_text("{}")
    for key, spelling in list(names.items()) + re.findall(r'(\w+).Aliases.Add\("([^"]+)"', source):
        if spelling == "--save-template":
            continue
        value = [] if types[key] == "bool" else [args.get(names[key], "1")]
        output = root / "options.json"
        output.unlink(missing_ok=True)
        run(spelling, *value, "--save-template", "options.json")
        assert output.exists(), spelling
        tested.add(spelling)
    print(f"Parser accepted {len(tested) + 1} option spellings including --save-template")

    def render(*flags):
        return run("photo.jpg", "-w", "40", "-h", "12", *flags)

    normal = render()
    assert len(re.findall("[⠀-⣿]", normal)) == 480
    assert "48;2;" in normal and "48;2;" in render("--dual")
    assert normal == render("-B") == render("--mode", "braille")
    assert normal != render("--dual") != render("--dual", "--dual-strategy", "complement")
    assert normal != render("--no-dither") and normal != render("--no-invert")
    assert render("--gamma", "1") != render("--gamma", "0.65")
    assert "38;5;" in render("--color-depth", "256")
    assert "▀" in render("-b") and "\033[" not in render("--mono")
    assert render("-a", "--preset", "simple") != render("-a", "--preset", "block")
    assert "800x533" in run("photo.jpg", "--info")
    assert "Frames:" in run("animation.gif", "--info")
    run("photo.jpg", "--json", "-w", "32")
    assert json.loads((root / "photo.json").read_text())["Settings"]["Width"] == 32
    run("animation.gif", "--no-animate", "-o", "first.gif")
    assert int(probe("first.gif")["nb_frames"]) == 1
    run("photo.jpg", "-M", "--gif-fps", "6", "--gif-length", "1", "-o", "rain.gif")
    assert int(probe("rain.gif")["nb_frames"]) == 6
    subprocess.run(["ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=160x88:r=10:d=2",
                    "-c:v", "mpeg4", "clip.mp4"], cwd=root, check=True)
    for width, count in [(32, 3), (64, 5)]:
        path = f"{width}.gif"
        run("clip.mp4", "-sf", "4", "-ef", "9", "--gif-width", str(width),
            "--gif-fps", "10", "--gif-frames", str(count), "-o", path)
        info = probe(path)
        assert int(info["nb_frames"]) == count, info
    assert probe("32.gif")["width"] * 2 == probe("64.gif")["width"]
    run("clip.mp4", "-sf", "2", "-df", "3", "-o", "range.gif")
    assert int(probe("range.gif")["nb_frames"]) == 3
    run("clip.mp4", "--raw", "--raw-width", "64", "-o", "still.png")
    assert probe("still.png")["width"] == 64
    print("Help, modes, stills, animation, video ranges and raw exports passed")
