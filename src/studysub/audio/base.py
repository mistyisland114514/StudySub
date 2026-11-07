"""Small public contract shared by the M1 audio sources."""

from __future__ import annotations

from abc import ABC, abstractmethod
from dataclasses import dataclass

import numpy as np


@dataclass(frozen=True, slots=True)
class AudioDeviceInfo:
    """Stable information shown to the user when selecting a device."""

    id: str
    name: str
    channels: int
    is_loopback: bool


@dataclass(frozen=True, slots=True)
class AudioChunk:
    """A block of normalized floating-point audio samples."""

    samples: np.ndarray
    sample_rate: int
    device_id: str

    @property
    def frame_count(self) -> int:
        return int(self.samples.shape[0])


class AudioSource(ABC):
    """Minimal lifecycle and read contract for a capture source."""

    @classmethod
    @abstractmethod
    def list_devices(cls) -> list[AudioDeviceInfo]:
        """Return devices supported by this source implementation."""

    @abstractmethod
    def start(self) -> None:
        """Open the selected device and begin capture."""

    @abstractmethod
    def read(self, frame_count: int | None = None) -> AudioChunk:
        """Read a block of audio, blocking until data is available."""

    @abstractmethod
    def stop(self) -> None:
        """Stop capture and release all device resources."""

    def __enter__(self) -> "AudioSource":
        self.start()
        return self

    def __exit__(self, exc_type, exc_value, traceback) -> None:
        self.stop()