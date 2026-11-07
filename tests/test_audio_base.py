from __future__ import annotations

import wave

import numpy as np
import pytest

from studysub.audio import AudioChunk, AudioSource, MicrophoneSource, WasapiLoopbackSource
from studysub.audio_cli import rms, write_wav


def test_audio_chunk_reports_frames() -> None:
    chunk = AudioChunk(np.zeros((128, 2), dtype=np.float32), 48_000, "device")
    assert chunk.frame_count == 128


def test_rms_distinguishes_silence_and_signal() -> None:
    assert rms(np.zeros((100, 1), dtype=np.float32)) == 0.0
    assert rms(np.ones((100, 1), dtype=np.float32) * 0.25) == pytest.approx(0.25)


def test_wav_writer_creates_mono_pcm_file(tmp_path) -> None:
    path = tmp_path / "sample.wav"
    chunks = [AudioChunk(np.ones((480, 2), dtype=np.float32) * 0.25, 16_000, "device")]
    write_wav(path, chunks)
    with wave.open(str(path), "rb") as wav_file:
        assert wav_file.getnchannels() == 1
        assert wav_file.getsampwidth() == 2
        assert wav_file.getframerate() == 16_000
        assert wav_file.getnframes() == 480
        assert np.frombuffer(wav_file.readframes(480), dtype="<i2")[0] == 8191


def test_source_classes_are_independent_audio_source_implementations() -> None:
    assert issubclass(MicrophoneSource, AudioSource)
    assert issubclass(WasapiLoopbackSource, AudioSource)
    assert MicrophoneSource.expected_loopback is False
    assert WasapiLoopbackSource.expected_loopback is True


def test_source_stop_is_safe_before_start() -> None:
    MicrophoneSource().stop()
    WasapiLoopbackSource().stop()