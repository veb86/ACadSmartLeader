"""Translate CAD namespace references in disposable copies, including the pinned submodule."""
from pathlib import Path
import sys

output = Path(sys.argv[1])
output.mkdir(parents=True, exist_ok=True)
for source in map(Path, sys.argv[2:]):
    code = source.read_text(encoding="utf-8-sig")
    for old, new in (
        ("ApplicationServices.Core.Application", "HostMgd.ApplicationServices.Application"),
        ("ApplicationServices", "HostMgd.ApplicationServices"),
        ("EditorInput", "HostMgd.EditorInput"),
        ("DatabaseServices", "Teigha.DatabaseServices"),
        ("Geometry", "Teigha.Geometry"),
        ("Runtime", "Teigha.Runtime"),
    ):
        code = code.replace("Autodesk.AutoCAD." + old, new)
    (output / source.name).write_text(code, encoding="utf-8")
