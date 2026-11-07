from __future__ import annotations

from typing import Any

import numpy as np
import pytest

from studysub.audio import MicrophoneSource, WasapiLoopbackSource
from studysub.audio import soundcard_source


class FakeRecorder:
    def __init__(self, samples: np.ndarray | None = None, enter_error: Exception | None = None) -> None:
        self.samples = samples if samples is not None else np.zeros((4, 1), dtype=np.float32)
        self.enter_error = enter_error
        self.entered = False
        self.exited = False
        self.frame_counts: list[int] = []

    def __enter__(self) -> FakeRecorder:
        if self.enter_error is not None:
            raise self.enter_error
        self.entered = True
        return self

    def __exit__(self, exc_type: Any, exc_value: Any, traceback: Any) -> None:
        self.exited = True

    def record(self, numframes: int) -> np.ndarray:
        self.frame_counts.append(numframes)
        return self.samples


class FakeDevice:
    def __init__(self, device_id: str, isloopback: bool, recorder: FakeRecorder | None = None) -> None:
        self.id = device_id
        self.name = device_id
        self.channels = 2
        self.isloopback = isloopback
        self.fake_recorder = recorder or FakeRecorder()
        self.recorder_options: dict[str, Any] | None = None

    def recorder(self, **options: Any) -> FakeRecorder:
        self.recorder_options = options
        return self.fake_recorder


@pytest.fixture
def devices(monkeypatch: pytest.MonkeyPatch) -> list[FakeDevice]:
    microphones = [FakeDevice("mic-1", False), FakeDevice("mic-2", False)]
    loopbacks = [FakeDevice("loop-1", True)]

    def all_microphones(include_loopback: bool) -> list[FakeDevice]:
        return microphones + loopbacks if include_loopback else microphones

    monkeypatch.setattr(soundcard_source.sc, "all_microphones", all_microphones)
    return microphones + loopbacks


@pytest.mark.parametrize(
    ("source_type", "expected_ids"),
    [
        (MicrophoneSource, ["mic-1", "mic-2"]),
        (WasapiLoopbackSource, ["loop-1"]),
    ],
)
def test_list_devices_filters_loopback_type(
    devices: list[FakeDevice],
    source_type: type[MicrophoneSource] | type[WasapiLoopbackSource],
    expected_ids: list[str],
) -> None:
    assert len(devices) == 3
    assert [device.id for device in source_type.list_devices()] == expected_ids


def test_start_selects_requested_device_and_read_uses_requested_frame_count(
    devices: list[FakeDevice],
) -> None:
    recorder = devices[1].fake_recorder
    source = MicrophoneSource(device_id="mic-2", sample_rate=16_000, block_size=32)

    source.start()
    source.start()
    chunk = source.read(frame_count=12)

    assert recorder.entered
    assert devices[1].recorder_options == {
        "samplerate": 16_000,
        "channels": None,
        "blocksize": 32,
    }
    assert recorder.frame_counts == [12]
    assert chunk.frame_count == 4
    assert chunk.device_id == "mic-2"
    source.stop()
    source.stop()
    assert recorder.exited


def test_read_requires_started_source(devices: list[FakeDevice]) -> None:
    source = MicrophoneSource()
    with pytest.raises(RuntimeError, match="not started"):
        source.read()
    source.start()
    source.stop()
    with pytest.raises(RuntimeError, match="not started"):
        source.read()


def test_start_clears_device_when_recorder_context_fails(monkeypatch: pytest.MonkeyPatch) -> None:
    device = FakeDevice("mic-1", False, FakeRecorder(enter_error=RuntimeError("open failed")))
    monkeypatch.setattr(soundcard_source.sc, "all_microphones", lambda include_loopback: [device])
    source = MicrophoneSource()

    with pytest.raises(RuntimeError, match="open failed"):
        source.start()

    assert source._device is None
    assert source._recorder is None
    source.stop()


def test_start_rejects_unknown_device_id(devices: list[FakeDevice]) -> None:
    source = MicrophoneSource(device_id="missing")
    with pytest.raises(ValueError, match="not found"):
        source.start()
    source.stop()


def test_start_rejects_when_no_compatible_devices_exist(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(soundcard_source.sc, "all_microphones", lambda include_loopback: [])
    with pytest.raises(RuntimeError, match="No compatible audio devices"):
        MicrophoneSource().start()


@pytest.mark.parametrize(
    ("kwargs", "message"),
    [
        ({"sample_rate": 0}, "sample_rate"),
        ({"sample_rate": -1}, "sample_rate"),
        ({"sample_rate": 48_000.5}, "sample_rate"),
        ({"block_size": 0}, "block_size"),
        ({"block_size": -1}, "block_size"),
        ({"block_size": 1024.5}, "block_size"),
        ({"channels": 0}, "channels"),
        ({"channels": []}, "channels"),
        ({"channels": [-1]}, "channels"),
        ({"channels": [0.5]}, "channels"),
    ],
)
def test_source_rejects_invalid_configuration(kwargs: dict[str, Any], message: str) -> None:
    with pytest.raises(ValueError, match=message):
        MicrophoneSource(**kwargs)


def test_source_rejects_nonpositive_read_frame_count(devices: list[FakeDevice]) -> None:
    source = MicrophoneSource()
    source.start()
    assert devices
    for frame_count in (0, -1, 1.5, True):
        with pytest.raises(ValueError, match="frame_count"):
            source.read(frame_count=frame_count)
