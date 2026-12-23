"""Verify the standalone nanoCAD ZIP against the tested binary and installation files."""
from pathlib import Path
import sys
import zipfile

root = Path(__file__).resolve().parents[2]
files = {
    "INSTALL.md": "installer/NANOCAD.md",
    "THIRD-PARTY-NOTICES.txt": "THIRD-PARTY-NOTICES.txt",
    "ACadSmartLeader.dll": "src/ACadSmartLeader/bin/Release/net6.0-windows/ACadSmartLeader.dll",
}
for name in ("demo-schema.json", "label-rules.json", "settings.json"):
    files[name] = "examples/" + name

with zipfile.ZipFile(sys.argv[1]) as archive:
    assert sorted(archive.namelist()) == sorted(files)
    for name, source in files.items():
        assert archive.read(name) == (root / source).read_bytes(), name
