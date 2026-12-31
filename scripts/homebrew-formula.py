"""Generate the scottgal/tap formula from the exact release archives uploaded by CI."""

import argparse
import hashlib
from pathlib import Path
import re
import tarfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("version")
parser.add_argument("artifacts", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", args.version):
    parser.error("Expected a release version such as 6.1.1")

template = Path(__file__).resolve().parents[1] / "packaging/homebrew/consoleimage.rb.in"
formula = template.read_text().replace("@VERSION@", args.version)
for rid in ("osx-arm64", "linux-arm64", "linux-x64"):
    name = f"consoleimage-{rid}-whisper.tar.gz"
    archive, = args.artifacts.rglob(name)
    native = "macos-arm64/libwhisper.dylib" if rid == "osx-arm64" else f"{rid}/libwhisper.so"
    required = {"consoleimage", "consoleimage.1", "calibration.json", f"runtimes/{native}"}
    if rid == "linux-x64":
        required.add(f"runtimes/noavx/{native}")
    with tarfile.open(archive) as tar:
        missing = required - {str(Path(member.name)) for member in tar if member.isfile()}
        if missing:
            parser.error(f"{name} missing {sorted(missing)}")
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    formula = formula.replace(f"@{rid.upper().replace('-', '_')}@", digest)
args.output.parent.mkdir(parents=True, exist_ok=True)
args.output.write_text(formula)
