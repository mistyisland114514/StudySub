"""Install the reviewed public Argos en->zh model into this project only."""

from __future__ import annotations

import hashlib
from pathlib import Path
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
NAME = "translate-en_zh-1_9"
URL = f"https://data.argosopentech.com/argospm/v1/{NAME}.argosmodel"
SHA256 = "433e7c4f034d87fbe2353161e05f18646d7999452f801a4e1f0378522b9850ab"
FILES = ("metadata.json", "README.md", "sentencepiece.model", "model/config.json",
         "model/model.bin", "model/shared_vocabulary.json")


def main() -> None:
    archive = ROOT / "models" / f"{NAME}.argosmodel"
    archive.parent.mkdir(parents=True, exist_ok=True)
    if not archive.exists():
        # Only the public model is downloaded. No user text/audio is transmitted.
        data = bytearray()
        with urllib.request.urlopen(URL, timeout=60) as response:
            while block := response.read(1024 * 1024):
                data.extend(block)
                if len(data) > 100 * 1024 * 1024:
                    raise ValueError("Translation model archive exceeds expected size.")
        if hashlib.sha256(data).hexdigest() != SHA256:
            raise ValueError("Downloaded translation model checksum mismatch.")
        archive.write_bytes(data)
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SHA256:
        raise ValueError("Existing translation archive checksum mismatch; preserved untouched.")
    target = ROOT / "models" / NAME
    with zipfile.ZipFile(archive) as package:
        for relative in FILES:
            data = package.read(f"{NAME}/{relative}")
            path = target / relative
            if path.exists() and path.read_bytes() != data:
                raise FileExistsError(f"Refusing to overwrite a changed model file: {path}")
        for relative in FILES:
            path = target / relative
            if not path.exists():
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(package.read(f"{NAME}/{relative}"))
    print(f"Installed local English-Chinese model: {target}")


if __name__ == "__main__":
    main()
