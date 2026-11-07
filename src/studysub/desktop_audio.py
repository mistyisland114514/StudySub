"""Small pure helpers for feeding captured device audio to the ASR adapter."""

from __future__ import annotations

import numpy as np


def pcm16_mono(samples: np.ndarray) -> bytes:
    """Downmix float audio and encode one mono signed 16-bit little-endian block."""
    values = np.asarray(samples, dtype=np.float32)
    if values.ndim == 2:
        if values.shape[1] == 0:
            raise ValueError("Audio must contain at least one channel.")
        values = np.mean(values, axis=1, dtype=np.float32)
    if values.ndim != 1 or values.size == 0 or not np.all(np.isfinite(values)):
        raise ValueError("Audio must contain finite, non-empty mono or multi-channel samples.")
    np.clip(values, -1.0, 1.0, out=values)
    scaled = np.where(values < 0, values * 32768.0, values * 32767.0)
    return scaled.astype("<i2").tobytes()
