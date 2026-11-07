"""Render the StudySub SVG into a multi-resolution Windows ICO file."""

from __future__ import annotations

import struct
from pathlib import Path

from PySide6.QtCore import QByteArray, QBuffer, QIODevice, QSize, Qt
from PySide6.QtGui import QImage, QPainter
from PySide6.QtSvg import QSvgRenderer


SVG_PATH = Path(__file__).resolve().parent / "assets" / "studysub.svg"
ICO_PATH = Path(__file__).resolve().parent / "assets" / "studysub.ico"


def main() -> None:
    renderer = QSvgRenderer(str(SVG_PATH))
    if not renderer.isValid():
        raise RuntimeError(f"Invalid SVG icon: {SVG_PATH}")
    entries: list[tuple[int, bytes]] = []
    for size in (16, 24, 32, 48, 64, 128, 256):
        image = QImage(QSize(size, size), QImage.Format.Format_ARGB32)
        image.fill(Qt.GlobalColor.transparent)
        painter = QPainter(image)
        renderer.render(painter)
        painter.end()
        png = QByteArray()
        buffer = QBuffer(png)
        buffer.open(QIODevice.OpenModeFlag.WriteOnly)
        if not image.save(buffer, "PNG"):
            raise RuntimeError(f"Could not render {size}px icon")
        entries.append((size, bytes(png)))

    header_size = 6 + 16 * len(entries)
    offset = header_size
    directory = bytearray(struct.pack("<HHH", 0, 1, len(entries)))
    image_data = bytearray()
    for size, png in entries:
        dimension = 0 if size == 256 else size
        directory.extend(struct.pack("<BBBBHHII", dimension, dimension, 0, 0, 1, 32, len(png), offset))
        image_data.extend(png)
        offset += len(png)
    ICO_PATH.parent.mkdir(parents=True, exist_ok=True)
    ICO_PATH.write_bytes(directory + image_data)
    print(f"Created {ICO_PATH}")


if __name__ == "__main__":
    main()
