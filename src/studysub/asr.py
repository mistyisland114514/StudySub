"""Provider-neutral streaming ASR contract and local sherpa-onnx adapter.

Audio is accepted as bounded mono PCM16 blocks and converted only for the
duration of each call. Recognition results remain in memory and are not logged
or persisted by this module.
"""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from collections.abc import Callable
from typing import Literal, Protocol

import numpy as np
from .english_case import restore_english_case

MIN_SAMPLE_RATE = 8_000
MAX_SAMPLE_RATE = 192_000
MAX_PCM_BYTES = 32_768


@dataclass(frozen=True, slots=True)
class RecognitionEvent:
    kind: Literal["partial", "final"]
    text: str
    start_seconds: float
    end_seconds: float


class StreamingASR(Protocol):
    """Incremental recognizer consuming mono signed 16-bit little-endian PCM."""

    def accept_pcm16(self, payload: bytes, sample_rate: int) -> list[RecognitionEvent]: ...

    def finish(self) -> list[RecognitionEvent]: ...

    def close(self) -> None: ...


class SherpaOnnxStreamingASR:
    """Thin adapter for a streaming transducer model loaded from local files."""

    def __init__(
        self,
        *,
        encoder: Path,
        decoder: Path,
        joiner: Path,
        tokens: Path,
        num_threads: int = 2,
        provider: str = "cpu",
    ) -> None:
        paths = (encoder, decoder, joiner, tokens)
        missing = [str(path) for path in paths if not path.is_file()]
        if missing:
            raise FileNotFoundError(f"Missing sherpa-onnx model file(s): {', '.join(missing)}")
        try:
            import sherpa_onnx
        except ImportError as exc:
            raise RuntimeError(
                "Local ASR requires the optional sherpa-onnx runtime; install it in the project venv."
            ) from exc

        self._recognizer = sherpa_onnx.OnlineRecognizer.from_transducer(
            tokens=str(tokens),
            encoder=str(encoder),
            decoder=str(decoder),
            joiner=str(joiner),
            num_threads=num_threads,
            sample_rate=16_000,
            feature_dim=80,
            enable_endpoint_detection=True,
            decoding_method="greedy_search",
            provider=provider,
        )
        self._stream = self._recognizer.create_stream()
        self._sample_rate: int | None = None
        self._frame_count = 0
        self._segment_start_frame = 0
        self._last_text = ""
        self._finished = False
        self._closed = False

    def accept_pcm16(self, payload: bytes, sample_rate: int) -> list[RecognitionEvent]:
        if self._closed or self._finished:
            raise RuntimeError("Recognizer is closed.")
        if not isinstance(payload, bytes) or not payload or len(payload) > MAX_PCM_BYTES or len(payload) % 2:
            raise ValueError(f"PCM input must contain 1 to {MAX_PCM_BYTES // 2} mono PCM16 frames.")
        if (
            not isinstance(sample_rate, int)
            or isinstance(sample_rate, bool)
            or not MIN_SAMPLE_RATE <= sample_rate <= MAX_SAMPLE_RATE
        ):
            raise ValueError(f"sample_rate must be an integer between {MIN_SAMPLE_RATE} and {MAX_SAMPLE_RATE}.")
        if self._sample_rate is not None and sample_rate != self._sample_rate:
            raise ValueError("sample_rate cannot change during a recognition stream.")

        self._sample_rate = sample_rate
        samples = np.frombuffer(payload, dtype="<i2").astype(np.float32) / 32768.0
        self._stream.accept_waveform(sample_rate, samples)
        self._frame_count += samples.size
        events: list[RecognitionEvent] = []
        while self._recognizer.is_ready(self._stream):
            self._recognizer.decode_stream(self._stream)
        text = restore_english_case(self._recognizer.get_result(self._stream).strip())
        if text and text != self._last_text:
            events.append(
                RecognitionEvent(
                    "partial",
                    text,
                    self._segment_start_frame / sample_rate,
                    self._frame_count / sample_rate,
                )
            )
            self._last_text = text
        if self._recognizer.is_endpoint(self._stream):
            if text:
                events.append(
                    RecognitionEvent(
                        "final",
                        text,
                        self._segment_start_frame / sample_rate,
                        self._frame_count / sample_rate,
                    )
                )
            self._recognizer.reset(self._stream)
            self._segment_start_frame = self._frame_count
            self._last_text = ""
        return events

    def finish(self) -> list[RecognitionEvent]:
        if self._closed:
            raise RuntimeError("Recognizer is closed.")
        if self._finished:
            return []
        self._finished = True
        if self._sample_rate is None:
            return []
        self._stream.input_finished()
        while self._recognizer.is_ready(self._stream):
            self._recognizer.decode_stream(self._stream)
        text = restore_english_case(self._recognizer.get_result(self._stream).strip())
        if not text:
            return []
        return [
            RecognitionEvent(
                "final",
                text,
                self._segment_start_frame / self._sample_rate,
                self._frame_count / self._sample_rate,
            )
        ]

    def close(self) -> None:
        if self._closed:
            return
        self._stream = None
        self._recognizer = None
        self._closed = True


def sherpa_factory(model_dir: Path) -> Callable[[], StreamingASR]:
    """Create the project's approved English Zipformer recognizer lazily."""
    suffix = "-chunk-16-left-128"
    return lambda: SherpaOnnxStreamingASR(
        encoder=model_dir / f"encoder-epoch-99-avg-1{suffix}.int8.onnx",
        decoder=model_dir / f"decoder-epoch-99-avg-1{suffix}.onnx",
        joiner=model_dir / f"joiner-epoch-99-avg-1{suffix}.int8.onnx",
        tokens=model_dir / "tokens.txt",
        num_threads=2,
    )
