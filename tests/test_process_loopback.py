from __future__ import annotations

import sys
from types import SimpleNamespace

import numpy as np
import pytest

from studysub.audio import process_loopback
from studysub.audio.process_loopback import ProcessLoopbackSource, ProcessTarget


class FakeNative:
    def __init__(self, process_specific: bool = True) -> None:
        self.process_specific = process_specific
        self.closed = False

    def is_process_specific(self) -> bool:
        return self.process_specific

    def get_last_error(self) -> str:
        return "capture initialization failed"


class FakeCapture:
    instances: list[FakeCapture] = []
    process_specific = True
    data: bytes | None = None

    def __init__(self, pid: int) -> None:
        self.pid = pid
        self.native = FakeNative(type(self).process_specific)
        self._backend = SimpleNamespace(_native=self.native)
        self.closed = False
        self.__class__.instances.append(self)

    def start(self) -> None:
        pass

    def read(self, timeout: float) -> bytes | None:
        assert timeout == 0.25
        return type(self).data

    def close(self) -> None:
        self.closed = True


@pytest.fixture(autouse=True)
def fake_proctap(monkeypatch: pytest.MonkeyPatch) -> None:
    FakeCapture.instances.clear()
    FakeCapture.process_specific = True
    FakeCapture.data = None
    monkeypatch.setitem(sys.modules, "proctap", SimpleNamespace(ProcessAudioCapture=FakeCapture))


def test_lists_visible_processes_as_selectable_loopback_sources(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(
        process_loopback,
        "_visible_process_targets",
        lambda: [ProcessTarget(123, "browser.exe · PID 123")],
    )

    assert ProcessLoopbackSource.list_devices() == [
        process_loopback.AudioDeviceInfo("123", "browser.exe · PID 123", 2, True)
    ]


def test_process_capture_accepts_only_verified_process_specific_backend() -> None:
    source = ProcessLoopbackSource(device_id="123")
    source.start()

    chunk = source.read()
    assert chunk.device_id == "123"
    assert chunk.sample_rate == 48_000
    assert chunk.samples.shape == (12_000, 2)
    assert np.count_nonzero(chunk.samples) == 0
    source.stop()
    assert FakeCapture.instances[0].closed


def test_process_capture_rejects_system_wide_fallback() -> None:
    FakeCapture.process_specific = False
    source = ProcessLoopbackSource(device_id="456")

    with pytest.raises(RuntimeError, match="未能隔离"):
        source.start()

    assert FakeCapture.instances[0].closed


def test_process_capture_decodes_float32_stereo() -> None:
    expected = np.array([[0.25, -0.25], [0.5, -0.5]], dtype="<f4")
    FakeCapture.data = expected.tobytes()
    source = ProcessLoopbackSource(device_id="789")
    source.start()

    chunk = source.read()

    np.testing.assert_array_equal(chunk.samples, expected)


def test_process_capture_rejects_invalid_frame_size() -> None:
    FakeCapture.data = b"invalid"
    source = ProcessLoopbackSource(device_id="789")
    source.start()

    with pytest.raises(RuntimeError, match="incomplete"):
        source.read()
