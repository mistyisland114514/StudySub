"""Native Messaging host that runs the local streaming ASR for the extension."""

from __future__ import annotations

import argparse
import base64
import binascii
import json
import os
import struct
import sys
from collections.abc import Callable
from pathlib import Path
from typing import BinaryIO
from threading import Lock

from .asr import MAX_PCM_BYTES, RecognitionEvent, StreamingASR, sherpa_factory
from .resources import model_directory, translation_model_directory
from .translation import LocalTranslator, TranslationResult, TranslationService, Translator

MAX_MESSAGE_BYTES = 1024 * 1024
MODEL_DIRECTORY_NAME = "sherpa-onnx-streaming-zipformer-en-2023-06-26"


class NativeMessageError(ValueError):
    """A malformed or unsupported message from the browser extension."""


def _read_exact(stream: BinaryIO, size: int) -> bytes:
    chunks = bytearray()
    while len(chunks) < size:
        chunk = stream.read(size - len(chunks))
        if not chunk:
            break
        chunks.extend(chunk)
    return bytes(chunks)


def read_message(stream: BinaryIO) -> dict[str, object] | None:
    """Read one length-prefixed Native Messaging JSON object."""
    header = _read_exact(stream, 4)
    if not header:
        return None
    if len(header) != 4:
        raise NativeMessageError("Incomplete Native Messaging frame header.")
    size = struct.unpack("<I", header)[0]
    if size == 0 or size > MAX_MESSAGE_BYTES:
        raise NativeMessageError("Native Messaging frame size is invalid.")
    body = _read_exact(stream, size)
    if len(body) != size:
        raise NativeMessageError("Incomplete Native Messaging frame body.")
    try:
        message = json.loads(body.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise NativeMessageError("Native Messaging frame is not valid UTF-8 JSON.") from exc
    if not isinstance(message, dict) or not isinstance(message.get("type"), str):
        raise NativeMessageError("Native Messaging message must be an object with a type.")
    return message


def write_message(stream: BinaryIO, message: dict[str, object]) -> None:
    body = json.dumps(message, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    if not body or len(body) > MAX_MESSAGE_BYTES:
        raise NativeMessageError("Native Messaging response exceeds the message size limit.")
    stream.write(struct.pack("<I", len(body)))
    stream.write(body)
    stream.flush()


class NativeASRSession:
    """Own at most one in-memory ASR stream for a browser connection."""

    def __init__(self, asr_factory: Callable[[], StreamingASR]) -> None:
        self._asr_factory = asr_factory
        self._recognizer: StreamingASR | None = None
        self._sample_rate: int | None = None

    def handle(self, message: dict[str, object]) -> dict[str, object]:
        message_type = message["type"]
        if message_type == "start":
            return self._start(message)
        if message_type == "audio":
            recognizer = self._recognizer
            if recognizer is None:
                raise NativeMessageError("Start an ASR session before sending audio.")
            encoded = message.get("pcm16_base64")
            if not isinstance(encoded, str):
                raise NativeMessageError("Audio message requires pcm16_base64.")
            try:
                pcm16 = base64.b64decode(encoded, validate=True)
            except (binascii.Error, ValueError) as exc:
                raise NativeMessageError("Audio payload is not valid base64.") from exc
            if not pcm16 or len(pcm16) > MAX_PCM_BYTES or len(pcm16) % 2:
                raise NativeMessageError("Audio payload must contain an even, non-empty PCM16 block.")
            sample_rate = self._validated_sample_rate(message)
            if sample_rate != self._active_sample_rate:
                raise NativeMessageError("Audio sample rate does not match the active session.")
            request_id = message.get("request_id")
            if not isinstance(request_id, int) or isinstance(request_id, bool) or request_id < 0:
                raise NativeMessageError("Audio message requires a nonnegative integer request_id.")
            events = recognizer.accept_pcm16(pcm16, sample_rate)
            return {
                "type": "events",
                "request_id": request_id,
                "events": [self._event_data(event) for event in events],
            }
        if message_type == "stop":
            return self._stop()
        raise NativeMessageError("Unsupported Native Messaging message type.")

    @property
    def _active_sample_rate(self) -> int | None:
        return self._sample_rate

    def _start(self, message: dict[str, object]) -> dict[str, object]:
        if self._recognizer is not None:
            raise NativeMessageError("An ASR session is already active.")
        self._sample_rate = self._validated_sample_rate(message)
        self._recognizer = self._asr_factory()
        return {"type": "started", "sample_rate": self._sample_rate}

    @staticmethod
    def _validated_sample_rate(message: dict[str, object]) -> int:
        value = message.get("sample_rate")
        if not isinstance(value, int) or isinstance(value, bool) or not 8_000 <= value <= 192_000:
            raise NativeMessageError("sample_rate must be an integer from 8000 to 192000.")
        return value

    def _stop(self) -> dict[str, object]:
        recognizer = self._recognizer
        if recognizer is None:
            return {"type": "stopped", "events": []}
        self._recognizer = None
        self._sample_rate = None
        try:
            events = recognizer.finish()
        finally:
            recognizer.close()
        return {"type": "stopped", "events": [self._event_data(event) for event in events]}

    @staticmethod
    def _event_data(event: RecognitionEvent) -> dict[str, object]:
        return {
            "kind": event.kind,
            "text": event.text,
            "start_seconds": event.start_seconds,
            "end_seconds": event.end_seconds,
        }

    def close(self) -> None:
        recognizer, self._recognizer = self._recognizer, None
        if recognizer is not None:
            recognizer.close()


def run_host(input_stream: BinaryIO, output_stream: BinaryIO, asr_factory: Callable[[], StreamingASR],
             translation_factory: Callable[[], Translator] | None = None) -> None:
    """Handle messages until Edge closes the native host pipe."""
    session = NativeASRSession(asr_factory)
    writer_lock = Lock()
    generation = 0
    next_segment_id = 0
    translate_enabled = False

    def send(message: dict[str, object]) -> None:
        with writer_lock:
            write_message(output_stream, message)

    def translated(result: TranslationResult) -> None:
        result_generation, segment_id = result.key
        if result_generation == generation:
            send({"type": "translation", "segment_id": segment_id, "text": result.text, "error": result.error})

    translator = TranslationService(translation_factory, translated) if translation_factory else None
    try:
        while (message := read_message(input_stream)) is not None:
            try:
                response = session.handle(message)
                if message.get("type") == "start":
                    generation += 1
                    translate_enabled = translator is not None and message.get("translate") is True
                    if translation_factory is not None:
                        response["translation_enabled"] = translate_enabled
            except Exception as exc:
                response = {"type": "error", "message": str(exc)}
                if message.get("type") == "audio":
                    session.close()
            translation_jobs = []
            if translate_enabled and response.get("type") in ("events", "stopped"):
                for event in response.get("events", []):
                    if event["kind"] == "final":
                        next_segment_id += 1
                        event["segment_id"] = next_segment_id
                        translation_jobs.append(((generation, next_segment_id), event["text"]))
            if response.get("type") != "stopped":
                send(response)
            for key, source in translation_jobs:
                if not translator.submit(key, source):
                    translated(TranslationResult(key, source, error="翻译队列已满，当前句段只保留英文。"))
            if response.get("type") == "stopped":
                if translate_enabled:
                    response["translation_pending"] = not translator.wait_idle(8.0)
                send(response)
    finally:
        session.close()
        if translator:
            translator.close()


def project_root() -> Path:
    return Path(__file__).resolve().parents[2]


def main() -> None:
    parser = argparse.ArgumentParser(description="StudySub Edge Native Messaging ASR host")
    # Edge passes the calling extension's origin as argv[1], followed by
    # --parent-window. Accept it even though allowed_origins is enforced by
    # Edge before this process is launched.
    parser.add_argument("extension_origin", nargs="?", help="Calling extension origin provided by Edge")
    parser.add_argument("--parent-window", help="Browser parent window handle (provided by Edge)")
    parser.parse_args()
    model_dir = Path(os.environ.get("STUDYSUB_MODEL_DIR", model_directory()))
    run_host(sys.stdin.buffer, sys.stdout.buffer, sherpa_factory(model_dir),
             lambda: LocalTranslator(translation_model_directory()))


if __name__ == "__main__":
    main()
