"""Exercise Whisper and cache replay using a short local video with English speech.

Run python3 scripts/check-transcription.py PATH_TO_CLI VIDEO. Requires FFmpeg.
The first run may download the tiny.en model and CPU runtime. YouTube tests use
a local stand-in for yt-dlp so repeated requests can be counted without a network.
"""

import argparse
import os
from pathlib import Path
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("video", type=Path)
    args = parser.parse_args()
    cli, video = args.cli.resolve(), args.video.resolve(strict=True)

    with tempfile.TemporaryDirectory(prefix="consoleimage smoke ") as temp:
        root = Path(temp)
        env = dict(os.environ, CONSOLEIMAGE_MEDIA_CACHE=temp, SAMPLE_VIDEO=str(video))

        def run(source, *options):
            result = subprocess.run([cli, source, *options], cwd=root, env=env,
                                    capture_output=True, timeout=240)
            if result.returncode:
                raise RuntimeError(result.stderr[-1200:])
            return result.stderr

        speech = ["--transcript", "--subs", "whisper", "-wm", "tiny"]
        run(video, *speech, "-o", "first.vtt")
        first = (root / "first.vtt").read_bytes()
        if b"-->" not in first:
            raise RuntimeError("No speech found in the sample")
        replay = run(video, *speech, "-o", "again.vtt")
        if b"Using cached transcription" not in replay or first != (root / "again.vtt").read_bytes():
            raise RuntimeError("Transcript replay changed the file or ran Whisper twice")
        clip = run(video, *speech, "-ss", "1", "-t", "2", "-o", "clip.srt")
        if b"Using cached transcription" not in clip:
            raise RuntimeError("A full transcript should serve a clip")

        if os.name == "nt":
            print("Passed Whisper replay and range checks. The yt-dlp fixture requires POSIX.")
            return

        fake = root / "fake yt-dlp"
        fake.write_text('''#!/bin/sh
set -eu
echo run >> calls
mode=video
while [ "$#" -gt 0 ]; do
  case "$1" in
    --write-subs) mode=captions ;;
    -o) shift; destination="$1" ;;
    --) break ;;
  esac
  shift
done
if [ "$mode" = captions ]; then
  printf 'WEBVTT\\n\\n00:00:00.100 --> 00:00:05.318\\nSample caption\\n' > "${destination%.*}.en.vtt"
else
  cp "$SAMPLE_VIDEO" "$destination"
fi
''')
        fake.chmod(0o700)
        short = "https://youtu.be/abcdefghijk"
        long = "https://www.youtube.com/watch?v=abcdefghijk"
        provider = ["--ytdlp-path", fake]
        run(short, *provider, "--cache", *speech, "-o", "yt.vtt")
        run(short, *provider, "--transcript", "--subs", "yt", "-t", "1", "-o", "short.vtt")
        replay = run(long, *provider, "--subs", "whisper", "-wm", "tiny", "-t", "1",
                     "--fps", "3", "-w", "36", "-o", "replay.gif")
        if b"Using cached video" not in replay or b"Using cached transcription" not in replay:
            raise RuntimeError("Video or transcript was not reused")
        run(long, *provider, "--transcript", "--subs", "yt", "-o", "full.vtt")
        if b"05.318" not in (root / "full.vtt").read_bytes():
            raise RuntimeError("A range request truncated the cached captions")
        if (root / "calls").read_text().splitlines() != ["run", "run"]:
            raise RuntimeError("Expected one video download and one caption download")
        print("Passed Whisper, range, YouTube video, caption and transcription cache checks")


if __name__ == "__main__":
    main()
