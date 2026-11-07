from __future__ import annotations

import numpy as np
import pytest

from studysub.desktop_audio import pcm16_mono


def test_pcm16_mono_preserves_mono_samples_and_clips() -> None:
    samples = np.array([-1.2, -0.5, 0.0, 0.5, 1.2], dtype=np.float32)
    result = np.frombuffer(pcm16_mono(samples), dtype="<i2")
    assert result.tolist() == [-32768, -16384, 0, 16383, 32767]


def test_pcm16_mono_downmixes_channels() -> None:
    samples = np.array([[0.5, -0.5], [0.25, 0.75]], dtype=np.float32)
    result = np.frombuffer(pcm16_mono(samples), dtype="<i2")
    assert result.tolist() == [0, 16383]


@pytest.mark.parametrize(
    "samples",
    [
        np.array([], dtype=np.float32),
        np.array([[[1.0, 2.0]]], dtype=np.float32),
        np.array([np.nan]),
    ],
)
def test_pcm16_mono_rejects_empty_nonfinite_or_invalid_channels(samples: np.ndarray) -> None:
    with pytest.raises(ValueError):
        pcm16_mono(samples)
