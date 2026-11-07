"""Locate external local assets beside source or packaged executables."""

from __future__ import annotations

import sys
from pathlib import Path

MODEL_DIRECTORY_NAME = "sherpa-onnx-streaming-zipformer-en-2023-06-26"
TRANSLATION_DIRECTORY_NAME = "translate-en_zh-1_9"


def _model_directory(name: str) -> Path:
    if not getattr(sys, "frozen", False):
        root = Path(__file__).resolve().parents[2]
        return root / "models" / name

    executable_directory = Path(sys.executable).resolve().parent
    for candidate in (executable_directory, *executable_directory.parents):
        model_dir = candidate / "models" / name
        if model_dir.is_dir():
            return model_dir
    return executable_directory / "models" / name


def model_directory() -> Path:
    return _model_directory(MODEL_DIRECTORY_NAME)


def translation_model_directory() -> Path:
    return _model_directory(TRANSLATION_DIRECTORY_NAME)
