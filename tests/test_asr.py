from __future__ import annotations

import sys
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import pytest

from studysub.asr import MAX_PCM_BYTES, RecognitionEvent, SherpaOnnxStreamingASR


class FakeRecognizer:
    def __init__(self, **config: object) -> None:
        self.config = config
        self.stream = FakeOnlineStream(self)
        self.samples: list[tuple[int, np.ndarray]] = []
        self.result = "hello"
        self.endpoint = False
        self.reset_count = 0

    def create_stream(self) -> object:
        return self.stream

    def accept_waveform(self, stream: object, sample_rate: int, samples: np.ndarray) -> None:
        assert stream is self.stream
        self.samples.append((sample_rate, samples))

    def is_ready(self, stream: object) -> bool:
        return False

    def decode_stream(self, stream: object) -> None:
        raise AssertionError("decode_stream should only run when ready")

    def get_result(self, stream: object) -> str:
        return self.result

    def is_endpoint(self, stream: object) -> bool:
        return self.endpoint

    def reset(self, stream: object) -> None:
        self.reset_count += 1

class FakeOnlineStream:
    def __init__(self, recognizer: FakeRecognizer) -> None:
        self.recognizer = recognizer

    def accept_waveform(self, sample_rate: int, samples: np.ndarray) -> None:
        self.recognizer.accept_waveform(self, sample_rate, samples)

    def input_finished(self) -> None:
        pass


@pytest.fixture
def recognizer_factory(monkeypatch: pytest.MonkeyPatch, tmp_path: Path):
    fake = FakeRecognizer()

    def create(**config: object) -> FakeRecognizer:
        fake.config = config
        return fake

    module = SimpleNamespace(
        OnlineRecognizer=SimpleNamespace(from_transducer=create)
    )
    monkeypatch.setitem(sys.modules, "sherpa_onnx", module)
    model_files = []
    for name in ("encoder.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt"):
        path = tmp_path / name
        path.touch()
        model_files.append(path)
    asr = SherpaOnnxStreamingASR(
        encoder=model_files[0], decoder=model_files[1], joiner=model_files[2], tokens=model_files[3]
    )
    return asr, fake


def test_sherpa_receives_normalized_pcm_and_emits_timestamped_partial(recognizer_factory) -> None:
    asr, fake = recognizer_factory
    payload = np.array([32767, -32768, 16384, 0], dtype="<i2").tobytes()

    events = asr.accept_pcm16(payload, 48_000)

    assert events == [RecognitionEvent("partial", "Hello", 0.0, 4 / 48_000)]
    rate, samples = fake.samples[0]
    assert rate == 48_000
    np.testing.assert_allclose(samples, [32767 / 32768, -1.0, 0.5, 0.0])
    assert fake.config["sample_rate"] == 16_000


def test_sherpa_emits_final_on_endpoint_and_resets_segment_clock(recognizer_factory) -> None:
    asr, fake = recognizer_factory
    fake.endpoint = True
    first = asr.accept_pcm16(np.zeros(160, dtype="<i2").tobytes(), 16_000)
    fake.endpoint = False
    second = asr.accept_pcm16(np.zeros(320, dtype="<i2").tobytes(), 16_000)

    assert [event.kind for event in first] == ["partial", "final"]
    assert second == [RecognitionEvent("partial", "Hello", 0.01, 0.03)]
    assert fake.reset_count == 1


@pytest.mark.parametrize(
    ("payload", "sample_rate"),
    [(b"", 16_000), (b"\x00", 16_000), (b"\x00\x00", True), (b"\x00\x00", 7_999)],
)
def test_sherpa_rejects_invalid_pcm_or_rate(recognizer_factory, payload: bytes, sample_rate: int) -> None:
    asr, _ = recognizer_factory
    with pytest.raises(ValueError):
        asr.accept_pcm16(payload, sample_rate)


def test_sherpa_bounds_each_pcm_block(recognizer_factory) -> None:
    asr, _ = recognizer_factory
    with pytest.raises(ValueError, match="16384"):
        asr.accept_pcm16(bytes(MAX_PCM_BYTES + 2), 16_000)


def test_sherpa_rejects_rate_change_and_closes_once(recognizer_factory) -> None:
    asr, fake = recognizer_factory
    asr.accept_pcm16(b"\x00\x00", 16_000)
    with pytest.raises(ValueError, match="cannot change"):
        asr.accept_pcm16(b"\x00\x00", 48_000)
    asr.close()
    asr.close()
    assert asr._stream is None
    with pytest.raises(RuntimeError, match="closed"):
        asr.accept_pcm16(b"\x00\x00", 16_000)


def test_sherpa_finishes_remaining_partial_as_final(recognizer_factory) -> None:
    asr, _ = recognizer_factory
    asr.accept_pcm16(np.zeros(160, dtype="<i2").tobytes(), 16_000)
    assert asr.finish() == [RecognitionEvent("final", "Hello", 0.0, 0.01)]
    assert asr.finish() == []
    with pytest.raises(RuntimeError, match="closed"):
        asr.accept_pcm16(b"\x00\x00", 16_000)
