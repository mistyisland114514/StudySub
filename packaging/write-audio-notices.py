"""Preserve installed dependency notices alongside the portable audio helper."""
from importlib.metadata import distribution
from pathlib import Path
import sys

destination = Path(sys.argv[1]) / "licenses"
destination.mkdir(parents=True, exist_ok=True)
index = ["Audio relay dependencies; VB-CABLE driver is NOT included.\n"]
for name in ("proc-tap", "SoundCard", "numpy", "scipy", "cffi", "pycparser", "pyinstaller"):
    package = distribution(name)
    index.append(f"{name} {package.version}: see licenses/{name}/ and {name}-metadata.txt")
    (destination / f"{name}-metadata.txt").write_text(package.read_text("METADATA") or "", encoding="utf-8")
    for member in package.files or []:
        if any(part.lower().startswith(("license", "copying", "notice")) for part in member.parts):
            source = Path(package.locate_file(member))
            if source.is_file():
                relative = Path(*member.parts)
                if ".." in relative.parts: continue
                target = destination / name / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(source.read_bytes())
python_license = Path(sys.base_prefix) / "LICENSE.txt"
if python_license.is_file(): (destination / "PYTHON-LICENSE.txt").write_bytes(python_license.read_bytes())
(destination.parent / "THIRD-PARTY-NOTICES.txt").write_text("\n".join(index), encoding="utf-8")
