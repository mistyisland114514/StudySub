from __future__ import annotations

import base64
import io
import json
import struct

import pytest

from studysub.asr import RecognitionEvent
from studysub.native_host import NativeASRSession, NativeMessageError, read_message, run_host, write_message


class FakeASR:
    def __init__(self) -> None:
        self.accepted: list[tuple[bytes, int]] = []
        self.closed = False

    def accept_pcm16(self, payload: bytes, sample_rate: int) -> list[RecognitionEvent]:
        self.accepted.append((payload, sample_rate))
        return [RecognitionEvent("partial", "hello", 0.0, len(payload) / 2 / sample_rate)]

    def finish(self) -> list[RecognitionEvent]:
        return [RecognitionEvent("final", "你好", 0.0, 0.2)]

    def close(self) -> None:
        self.closed = True


def framed(message: dict[str, object]) -> bytes:
    body = json.dumps(message).encode("utf-8")
    return struct.pack("<I", len(body)) + body


def read_output(stream: io.BytesIO) -> list[dict[str, object]]:
    stream.seek(0)
    messages = []
    while message := read_message(stream):
        messages.append(message)
    return messages


def test_native_messaging_reads_and_writes_length_prefixed_json() -> None:
    incoming = io.BytesIO(framed({"type": "start", "sample_rate": 48_000}))
    assert read_message(incoming) == {"type": "start", "sample_rate": 48_000}
    assert read_message(incoming) is None

    outgoing = io.BytesIO()
    write_message(outgoing, {"type": "events", "text": "你好"})
    assert read_output(outgoing) == [{"type": "events", "text": "你好"}]


def test_native_messaging_reads_partial_pipe_chunks() -> None:
    class PartialReader(io.BytesIO):
        def read(self, size: int = -1) -> bytes:
            return super().read(min(size, 2))

    assert read_message(PartialReader(framed({"type": "start", "sample_rate": 48_000}))) == {
        "type": "start",
        "sample_rate": 48_000,
    }


@pytest.mark.parametrize("payload", [b"\x00", struct.pack("<I", 0), struct.pack("<I", 1 << 20 | 1)])
def test_native_messaging_rejects_invalid_frames(payload: bytes) -> None:
    with pytest.raises(NativeMessageError):
        read_message(io.BytesIO(payload))


def test_session_streams_pcm_and_flushes_final_event() -> None:
    recognizer = FakeASR()
    session = NativeASRSession(lambda: recognizer)
    assert session.handle({"type": "start", "sample_rate": 16_000}) == {
        "type": "started",
        "sample_rate": 16_000,
    }
    pcm = b"\x00\x00\xff\x7f"
    response = session.handle(
        {
            "type": "audio",
            "request_id": 1,
            "sample_rate": 16_000,
            "pcm16_base64": base64.b64encode(pcm).decode("ascii"),
        }
    )
    assert response["type"] == "events"
    assert recognizer.accepted == [(pcm, 16_000)]
    assert session.handle({"type": "stop"})["events"] == [
        {"kind": "final", "text": "你好", "start_seconds": 0.0, "end_seconds": 0.2}
    ]
    assert recognizer.closed


def test_native_host_handles_one_extension_session() -> None:
    recognizer = FakeASR()
    audio = b"\x00\x00"
    source = io.BytesIO(
        framed({"type": "start", "sample_rate": 16_000})
        + framed(
            {
                "type": "audio",
                "request_id": 1,
                "sample_rate": 16_000,
                "pcm16_base64": base64.b64encode(audio).decode(),
            }
        )
        + framed({"type": "stop"})
    )
    destination = io.BytesIO()
    run_host(source, destination, lambda: recognizer)
    assert [message["type"] for message in read_output(destination)] == ["started", "events", "stopped"]
    assert recognizer.closed


def test_native_host_finishes_chinese_before_stopped_ack() -> None:
    class FakeTranslator:
        def translate(self, text):
            return "中文译文"

    source = io.BytesIO(framed({"type": "start", "sample_rate": 16_000, "translate": True}) + framed({"type": "stop"}))
    destination = io.BytesIO()
    run_host(source, destination, FakeASR, FakeTranslator)
    messages = read_output(destination)
    assert messages[0]["translation_enabled"] is True
    translation = next(item for item in messages if item["type"] == "translation")
    stopped = messages[-1]
    assert stopped["type"] == "stopped"
    assert stopped["translation_pending"] is False
    assert translation["text"] == "中文译文"
    assert translation["segment_id"] == stopped["events"][0]["segment_id"]


def test_native_translation_failure_does_not_become_asr_error() -> None:
    def unavailable():
        raise RuntimeError("missing translation model")

    source = io.BytesIO(framed({"type": "start", "sample_rate": 16_000, "translate": True}) + framed({"type": "stop"}))
    destination = io.BytesIO()
    run_host(source, destination, FakeASR, unavailable)
    messages = read_output(destination)
    assert not any(item["type"] == "error" for item in messages)
    assert next(item for item in messages if item["type"] == "translation")["error"] == "missing translation model"


def test_native_session_rejects_audio_before_start() -> None:
    session = NativeASRSession(lambda: FakeASR())
    with pytest.raises(NativeMessageError, match="Start an ASR session"):
        session.handle({"type": "audio", "request_id": 1, "sample_rate": 16_000, "pcm16_base64": "AAA="})


def test_native_session_validates_audio_metadata_before_recognition() -> None:
    recognizer = FakeASR()
    session = NativeASRSession(lambda: recognizer)
    session.handle({"type": "start", "sample_rate": 16_000})
    with pytest.raises(NativeMessageError, match="request_id"):
        session.handle(
            {"type": "audio", "sample_rate": 16_000, "pcm16_base64": base64.b64encode(b"\x00\x00").decode()}
        )
    assert recognizer.accepted == []


@pytest.mark.parametrize(
    "message",
    [
        {"type": "start", "sample_rate": True},
        {"type": "start", "sample_rate": 7_999},
    ],
)
def test_native_session_rejects_invalid_sample_rate(message: dict[str, object]) -> None:
    session = NativeASRSession(lambda: FakeASR())
    with pytest.raises(NativeMessageError, match="sample_rate"):
        session.handle(message)


@pytest.mark.parametrize("encoded", ["***", "AA=="])
def test_native_session_rejects_malformed_pcm(encoded: str) -> None:
    recognizer = FakeASR()
    session = NativeASRSession(lambda: recognizer)
    session.handle({"type": "start", "sample_rate": 16_000})
    with pytest.raises(NativeMessageError):
        session.handle({"type": "audio", "request_id": 1, "sample_rate": 16_000, "pcm16_base64": encoded})
