"""Shared SoundCard adapter details for the two independent sources."""

from __future__ import annotations

import logging
from typing import Any

import numpy as np
import soundcard as sc

from .base import AudioChunk, AudioDeviceInfo, AudioSource

logger = logging.getLogger(__name__)


class SoundCardSource(AudioSource):
    """Base implementation that keeps SoundCard details out of the interface."""

    include_loopback = False
    expected_loopback = False

    def __init__(
        self,
        device_id: str | None = None,
        sample_rate: int = 48_000,
        block_size: int = 2_048,
        channels: int | list[int] | None = None,
    ) -> None:
        if not isinstance(sample_rate, int) or isinstance(sample_rate, bool) or sample_rate <= 0:
            raise ValueError("sample_rate must be a positive integer.")
        if not isinstance(block_size, int) or isinstance(block_size, bool) or block_size <= 0:
            raise ValueError("block_size must be a positive integer.")
        if channels is not None:
            if isinstance(channels, int):
                valid_channels = not isinstance(channels, bool) and channels > 0
            else:
                valid_channels = bool(channels) and all(
                    isinstance(channel, int) and not isinstance(channel, bool) and channel >= 0
                    for channel in channels
                )
            if not valid_channels:
                raise ValueError("channels must contain positive channel counts or nonnegative indices.")
        self.device_id = device_id
        self.sample_rate = sample_rate
        self.block_size = block_size
        self.channels = channels
        self._device: Any | None = None
        self._recorder: Any | None = None

    @classmethod
    def _soundcard_devices(cls) -> list[Any]:
        return list(sc.all_microphones(include_loopback=cls.include_loopback))

    @classmethod
    def list_devices(cls) -> list[AudioDeviceInfo]:
        return [
            AudioDeviceInfo(
                id=str(device.id),
                name=str(device.name),
                channels=int(device.channels),
                is_loopback=bool(device.isloopback),
            )
            for device in cls._soundcard_devices()
            if bool(device.isloopback) is cls.expected_loopback
        ]

    def _select_device(self) -> Any:
        devices = [
            device
            for device in self._soundcard_devices()
            if bool(device.isloopback) is self.expected_loopback
        ]
        if not devices:
            raise RuntimeError("No compatible audio devices were found.")
        if self.device_id is None:
            return devices[0]
        for device in devices:
            if str(device.id) == self.device_id:
                return device
        raise ValueError(f"Audio device was not found: {self.device_id}")

    def start(self) -> None:
        if self._recorder is not None:
            return
        self._device = self._select_device()
        recorder = self._device.recorder(
            samplerate=self.sample_rate,
            channels=self.channels,
            blocksize=self.block_size,
        )
        try:
            self._recorder = recorder.__enter__()
        except Exception:
            self._device = None
            raise
        logger.info("Started %s capture from %s", type(self).__name__, self._device.name)

    def read(self, frame_count: int | None = None) -> AudioChunk:
        if frame_count is not None and (
            not isinstance(frame_count, int) or isinstance(frame_count, bool) or frame_count <= 0
        ):
            raise ValueError("frame_count must be a positive integer.")
        if self._recorder is None or self._device is None:
            raise RuntimeError("Audio source is not started.")
        requested_frames = self.block_size if frame_count is None else frame_count
        samples = np.asarray(self._recorder.record(numframes=requested_frames), dtype=np.float32)
        if samples.ndim == 1:
            samples = samples[:, np.newaxis]
        return AudioChunk(
            samples=samples,
            sample_rate=self.sample_rate,
            device_id=str(self._device.id),
        )

    def stop(self) -> None:
        recorder, device = self._recorder, self._device
        self._recorder = None
        self._device = None
        if recorder is not None:
            recorder.__exit__(None, None, None)
            logger.info("Stopped %s capture from %s", type(self).__name__, device.name if device else "unknown")