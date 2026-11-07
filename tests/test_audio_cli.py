from __future__ import annotations

import wave
from argparse import Namespace
from pathlib import Path

import numpy as np
import pytest

from studysub.audio import AudioChunk, AudioDeviceInfo, AudioSource
from studysub.audio_cli import (
    MAX_CAPTURE_DURATION,
    build_parser,
    print_devices,
    selected_device_id,
    write_wav,
)


class IndexedSource(AudioSource):
    @classmethod
    def list_devices(cls):
        return [
            AudioDeviceInfo("first", "First", 1, False),
            AudioDeviceInfo("second", "Second", 1, False),
        ]

    def start(self) -> None:
        pass

    def read(self, frame_count: int | None = None) -> AudioChunk:
        raise NotImplementedError

    def stop(self) -> None:
        pass


def test_device_listing_escapes_names_not_supported_by_console_encoding(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    class EncodedOutput:
        encoding = "cp936"

        def __init__(self) -> None:
            self.value = ""

        def write(self, text: str) -> int:
            self.value += text
            return len(text)

        def flush(self) -> None:
            pass

    output = EncodedOutput()

    class UnicodeDeviceSource(IndexedSource):
        @classmethod
        def list_devices(cls):
            return [AudioDeviceInfo("id", "Headset ®", 1, False)]

    monkeypatch.setattr("sys.stdout", output)
    print_devices(UnicodeDeviceSource)

    assert r"Headset \xae" in output.value


def test_selected_device_id_rejects_negative_and_out_of_range_indices() -> None:
    assert selected_device_id(IndexedSource, 0) == "first"
    assert selected_device_id(IndexedSource, 1) == "second"
    for index in (-1, 2):
        with pytest.raises(ValueError, match="out of range"):
            selected_device_id(IndexedSource, index)


@pytest.mark.parametrize(
    "args",
    [
        ["capture", "microphone", "--duration", "0"],
        ["capture", "microphone", "--duration", "-1"],
        ["capture", "microphone", "--duration", "nan"],
        ["capture", "microphone", "--duration", "inf"],
        ["capture", "microphone", "--duration", str(MAX_CAPTURE_DURATION + 1)],
        ["capture", "microphone", "--sample-rate", "0"],
        ["capture", "microphone", "--block-size", "0"],
    ],
)
def test_parser_rejects_invalid_capture_parameters(args: list[str]) -> None:
    with pytest.raises(SystemExit):
        build_parser().parse_args(args)


def test_parser_accepts_three_hour_capture_limit() -> None:
    args = build_parser().parse_args(
        ["capture", "microphone", "--duration", str(MAX_CAPTURE_DURATION)]
    )
    assert args.duration == MAX_CAPTURE_DURATION


def test_wav_writer_supports_mono_arrays_and_clips_samples(tmp_path: Path) -> None:
    path = tmp_path / "mono.wav"
    write_wav(path, [AudioChunk(np.array([-2.0, 0.0, 2.0]), 16_000, "device")])

    with wave.open(str(path), "rb") as wav_file:
        assert wav_file.getnchannels() == 1
        assert wav_file.getsampwidth() == 2
        assert wav_file.getframerate() == 16_000
        assert np.frombuffer(wav_file.readframes(3), dtype="<i2").tolist() == [-32767, 0, 32767]


def test_wav_writer_streams_chunks_without_concatenating(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    path = tmp_path / "streamed.wav"
    chunks = (
        AudioChunk(np.full((3, 2), value, dtype=np.float32), 16_000, "device")
        for value in (0.25, -0.25, 0.5)
    )

    def fail_concatenate(*args, **kwargs):
        raise AssertionError("streaming WAV writer must not concatenate the recording")

    monkeypatch.setattr(np, "concatenate", fail_concatenate)
    write_wav(path, chunks)

    with wave.open(str(path), "rb") as wav_file:
        assert wav_file.getnframes() == 9
        assert np.frombuffer(wav_file.readframes(9), dtype="<i2").tolist() == [
            8191,
            8191,
            8191,
            -8191,
            -8191,
            -8191,
            16383,
            16383,
            16383,
        ]


def test_wav_writer_discards_partial_file_when_chunk_validation_fails(tmp_path: Path) -> None:
    path = tmp_path / "partial.wav"
    path.write_bytes(b"previous output")
    chunks = [
        AudioChunk(np.ones((2, 1)), 16_000, "device"),
        AudioChunk(np.ones((2, 1)), 8_000, "device"),
    ]

    with pytest.raises(ValueError, match="same sample rate"):
        write_wav(path, chunks)

    assert path.read_bytes() == b"previous output"
    assert list(tmp_path.iterdir()) == [path]


@pytest.mark.parametrize(
    "chunks",
    [
        [],
        [AudioChunk(np.ones((2, 1)), 0, "device")],
        [AudioChunk(np.ones((2, 1)), 16_000.5, "device")],
        [AudioChunk(np.ones((2, 1)), 16_000, "device"), AudioChunk(np.ones((2, 1)), 8_000, "device")],
        [AudioChunk(np.ones((2, 1)), 16_000, "device"), AudioChunk(np.ones((2, 2)), 16_000, "device")],
        [AudioChunk(np.array([np.nan]), 16_000, "device")],
        [AudioChunk(np.array([np.inf]), 16_000, "device")],
        [AudioChunk(np.empty((0, 1)), 16_000, "device")],
    ],
)
def test_wav_writer_rejects_invalid_or_inconsistent_chunks(
    tmp_path: Path,
    chunks: list[AudioChunk],
) -> None:
    with pytest.raises(ValueError):
        write_wav(tmp_path / "invalid.wav", chunks)


class FailingSource(AudioSource):
    instances: list[FailingSource] = []

    def __init__(self, device_id=None, sample_rate=48_000, block_size=2_048) -> None:
        self.stopped = False
        type(self).instances.append(self)

    @classmethod
    def list_devices(cls):
        return []

    def start(self) -> None:
        raise RuntimeError("start failed")

    def read(self, frame_count: int | None = None) -> AudioChunk:
        raise NotImplementedError

    def stop(self) -> None:
        self.stopped = True


def test_capture_stops_source_when_start_fails(monkeypatch: pytest.MonkeyPatch) -> None:
    from studysub import audio_cli

    FailingSource.instances.clear()
    monkeypatch.setattr(audio_cli, "source_class", lambda source_name: FailingSource)
    args = Namespace(
        source="microphone",
        device=None,
        sample_rate=48_000,
        block_size=2_048,
        duration=1.0,
        wav=None,
    )

    with pytest.raises(RuntimeError, match="start failed"):
        audio_cli.capture(args)

    assert FailingSource.instances[-1].stopped


class ReadFailingSource(FailingSource):
    def start(self) -> None:
        pass

    def read(self, frame_count: int | None = None) -> AudioChunk:
        raise RuntimeError("read failed")


def test_capture_stops_source_when_read_fails(monkeypatch: pytest.MonkeyPatch) -> None:
    from studysub import audio_cli

    ReadFailingSource.instances.clear()
    monkeypatch.setattr(audio_cli, "source_class", lambda source_name: ReadFailingSource)
    args = Namespace(
        source="microphone",
        device=None,
        sample_rate=48_000,
        block_size=2_048,
        duration=1.0,
        wav=None,
    )

    with pytest.raises(RuntimeError, match="read failed"):
        audio_cli.capture(args)

    assert ReadFailingSource.instances[-1].stopped
