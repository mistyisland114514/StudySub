"""Local-only receiver for browser tab-audio capture prototypes."""

from __future__ import annotations

import argparse
import json
import logging
import math
import re
import secrets
import threading
import time
from dataclasses import dataclass
from pathlib import Path
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from importlib.resources import files
from urllib.parse import urlsplit
from collections.abc import Callable

import numpy as np

from .audio_cli import MAX_CAPTURE_DURATION
from .asr import RecognitionEvent, StreamingASR, sherpa_factory

logger = logging.getLogger("studysub.browser")

MAX_PCM_FRAMES = 16_384
MAX_PCM_BYTES = MAX_PCM_FRAMES * 2
MAX_JSON_BYTES = 1_024
MAX_ACTIVE_SESSIONS = 4
SESSION_IDLE_TIMEOUT_SECONDS = 15 * 60
MIN_SAMPLE_RATE = 8_000
MAX_SAMPLE_RATE = 192_000


@dataclass(slots=True)
class CaptureSession:
    sample_rate: int
    frame_count: int
    sum_squares: float
    peak: float
    last_activity: float
    recognizer: StreamingASR | None = None

    def snapshot(self, chunk_rms: float | None = None) -> dict[str, object]:
        result: dict[str, object] = {
            "sample_rate": self.sample_rate,
            "frame_count": self.frame_count,
            "duration_seconds": self.frame_count / self.sample_rate,
            "rms": math.sqrt(self.sum_squares / self.frame_count) if self.frame_count else 0.0,
            "peak": self.peak,
        }
        if chunk_rms is not None:
            result["chunk_rms"] = chunk_rms
        return result


class CaptureRegistry:
    """Keep only aggregate counters and levels; never retain audio samples."""

    def __init__(
        self,
        max_capture_seconds: int = MAX_CAPTURE_DURATION,
        idle_timeout_seconds: int = SESSION_IDLE_TIMEOUT_SECONDS,
        asr_factory: Callable[[], StreamingASR] | None = None,
    ) -> None:
        self.max_capture_seconds = max_capture_seconds
        self.idle_timeout_seconds = idle_timeout_seconds
        self.asr_factory = asr_factory
        self._sessions: dict[str, CaptureSession] = {}
        self._lock = threading.Lock()

    def _expire_idle_sessions(self, now: float) -> None:
        expired = [
            token
            for token, session in self._sessions.items()
            if now - session.last_activity > self.idle_timeout_seconds
        ]
        for token in expired:
            session = self._sessions.pop(token)
            if session.recognizer:
                session.recognizer.close()

    def create(self, sample_rate: object) -> str:
        if (
            not isinstance(sample_rate, int)
            or isinstance(sample_rate, bool)
            or not MIN_SAMPLE_RATE <= sample_rate <= MAX_SAMPLE_RATE
        ):
            raise ValueError(f"sample_rate must be an integer between {MIN_SAMPLE_RATE} and {MAX_SAMPLE_RATE}.")
        now = time.monotonic()
        with self._lock:
            self._expire_idle_sessions(now)
            session_limit = 1 if self.asr_factory else MAX_ACTIVE_SESSIONS
            if len(self._sessions) >= session_limit:
                raise RuntimeError("Too many active capture sessions.")
            token = secrets.token_urlsafe(24)
            recognizer = self.asr_factory() if self.asr_factory else None
            self._sessions[token] = CaptureSession(sample_rate, 0, 0.0, 0.0, now, recognizer)
        return token

    def consume(self, token: str, payload: bytes) -> dict[str, object]:
        if not payload or len(payload) > MAX_PCM_BYTES or len(payload) % 2:
            raise ValueError(f"PCM chunks must contain 1 to {MAX_PCM_FRAMES} mono int16 frames.")
        samples = np.frombuffer(payload, dtype="<i2")
        now = time.monotonic()
        with self._lock:
            self._expire_idle_sessions(now)
            session = self._sessions.get(token)
            if session is None:
                raise KeyError("Capture session not found or expired.")
            if session.frame_count + samples.size > session.sample_rate * self.max_capture_seconds:
                raise OverflowError("Capture session exceeded its maximum duration.")
            normalized = samples.astype(np.float64) / 32768.0
            sum_squares = float(np.dot(normalized, normalized))
            chunk_peak = float(np.max(np.abs(normalized)))
            session.frame_count += int(samples.size)
            session.sum_squares += sum_squares
            session.peak = max(session.peak, chunk_peak)
            session.last_activity = now
            chunk_rms = math.sqrt(sum_squares / samples.size)
            result = session.snapshot(chunk_rms)
            events = session.recognizer.accept_pcm16(payload, session.sample_rate) if session.recognizer else []
            result["events"] = [self._event_dict(event) for event in events]
            return result

    def finish(self, token: str) -> dict[str, object]:
        now = time.monotonic()
        with self._lock:
            self._expire_idle_sessions(now)
            session = self._sessions.pop(token, None)
            if session is None:
                raise KeyError("Capture session not found or expired.")
            events: list[RecognitionEvent] = []
            if session.recognizer:
                try:
                    events = session.recognizer.finish()
                finally:
                    session.recognizer.close()
            result = session.snapshot()
            result["events"] = [self._event_dict(event) for event in events]
            return result

    def abort(self, token: str) -> None:
        with self._lock:
            session = self._sessions.pop(token, None)
            if session and session.recognizer:
                session.recognizer.close()

    @staticmethod
    def _event_dict(event: RecognitionEvent) -> dict[str, str | float]:
        return {
            "kind": event.kind,
            "text": event.text,
            "start_seconds": event.start_seconds,
            "end_seconds": event.end_seconds,
        }

    def session_count(self) -> int:
        with self._lock:
            self._expire_idle_sessions(time.monotonic())
            return len(self._sessions)


class LocalCaptureHTTPServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(
        self,
        port: int,
        registry: CaptureRegistry | None = None,
        extension_origin: str | None = None,
    ) -> None:
        super().__init__(("127.0.0.1", port), CaptureRequestHandler)
        self.registry = registry or CaptureRegistry()
        if extension_origin and not re.fullmatch(r"chrome-extension://[a-p]{32}", extension_origin):
            self.server_close()
            raise ValueError("extension_origin must be an exact chrome-extension:// origin.")
        self.extension_origin = extension_origin


class CaptureRequestHandler(BaseHTTPRequestHandler):
    server: LocalCaptureHTTPServer

    def do_GET(self) -> None:
        route = urlsplit(self.path).path
        routes = {
            "/": ("index.html", "text/html; charset=utf-8"),
            "/capture.js": ("capture.js", "text/javascript; charset=utf-8"),
            "/capture-worklet.js": ("capture-worklet.js", "text/javascript; charset=utf-8"),
            "/test-signal": ("test-signal.html", "text/html; charset=utf-8"),
            "/test-signal.js": ("test-signal.js", "text/javascript; charset=utf-8"),
            "/style.css": ("style.css", "text/css; charset=utf-8"),
        }
        asset = routes.get(route)
        if asset is None:
            self._json_response(HTTPStatus.NOT_FOUND, {"error": "Not found."})
            return
        name, content_type = asset
        body = files("studysub").joinpath("web", name).read_bytes()
        self.send_response(HTTPStatus.OK)
        self._send_security_headers()
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self) -> None:
        if not self._is_same_origin_request():
            self._json_response(HTTPStatus.FORBIDDEN, {"error": "Same-origin local requests only."})
            return
        route_parts = urlsplit(self.path).path.strip("/").split("/")
        if route_parts == ["api", "session"]:
            self._create_session()
        elif len(route_parts) == 3 and route_parts[:2] == ["api", "audio"]:
            self._consume_audio(route_parts[2])
        elif len(route_parts) == 3 and route_parts[:2] == ["api", "finish"]:
            self._finish_session(route_parts[2])
        else:
            self._json_response(HTTPStatus.NOT_FOUND, {"error": "Not found."})

    def do_OPTIONS(self) -> None:
        if (
            self.server.extension_origin
            and self.headers.get("Host") == f"127.0.0.1:{self.server.server_port}"
            and self.headers.get("Origin") == self.server.extension_origin
            and self.headers.get("Access-Control-Request-Method") == "POST"
            and self.headers.get("Access-Control-Request-Headers", "").lower() == "content-type"
        ):
            self.send_response(HTTPStatus.NO_CONTENT)
            self._send_security_headers()
            self._add_extension_cors_header()
            self.send_header("Access-Control-Allow-Methods", "POST, OPTIONS")
            self.send_header("Access-Control-Allow-Headers", "Content-Type")
            self.send_header("Access-Control-Max-Age", "600")
            self.end_headers()
            return
        self._json_response(HTTPStatus.FORBIDDEN, {"error": "Extension origin is not allowed."})

    def _is_same_origin_request(self) -> bool:
        expected_host = f"127.0.0.1:{self.server.server_port}"
        expected_origin = f"http://{expected_host}"
        origin = self.headers.get("Origin")
        return self.headers.get("Host") == expected_host and (
            origin == expected_origin or (self.server.extension_origin and origin == self.server.extension_origin)
        )

    def _read_body(self, content_type: str, max_length: int) -> bytes:
        if self.headers.get_content_type() != content_type:
            raise ValueError(f"Content-Type must be {content_type}.")
        raw_length = self.headers.get("Content-Length")
        try:
            length = int(raw_length) if raw_length is not None else 0
        except ValueError as exc:
            raise ValueError("Invalid Content-Length.") from exc
        if length <= 0 or length > max_length:
            raise ValueError(f"Request body must contain 1 to {max_length} bytes.")
        return self.rfile.read(length)

    def _create_session(self) -> None:
        try:
            payload = json.loads(self._read_body("application/json", MAX_JSON_BYTES))
            if not isinstance(payload, dict):
                raise ValueError("Session request must be a JSON object.")
            token = self.server.registry.create(payload.get("sample_rate"))
        except RuntimeError as exc:
            self._json_response(HTTPStatus.TOO_MANY_REQUESTS, {"error": str(exc)})
            return
        except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as exc:
            self._json_response(HTTPStatus.BAD_REQUEST, {"error": str(exc)})
            return
        self._json_response(HTTPStatus.CREATED, {"token": token})

    def _consume_audio(self, token: str) -> None:
        try:
            payload = self._read_body("application/octet-stream", MAX_PCM_BYTES)
            stats = self.server.registry.consume(token, payload)
        except KeyError as exc:
            self._json_response(HTTPStatus.NOT_FOUND, {"error": str(exc)})
            return
        except OverflowError as exc:
            self._json_response(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, {"error": str(exc)})
            return
        except ValueError as exc:
            self._json_response(HTTPStatus.BAD_REQUEST, {"error": str(exc)})
            return
        except Exception:
            self.server.registry.abort(token)
            logger.exception("Local ASR processing failed; capture session aborted.")
            self._json_response(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": "Local ASR processing failed; capture stopped."})
            return
        self._json_response(HTTPStatus.OK, stats)

    def _finish_session(self, token: str) -> None:
        try:
            payload = json.loads(self._read_body("application/json", MAX_JSON_BYTES))
            if not isinstance(payload, dict):
                raise ValueError("Finish request must be a JSON object.")
            stats = self.server.registry.finish(token)
        except KeyError as exc:
            self._json_response(HTTPStatus.NOT_FOUND, {"error": str(exc)})
            return
        except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as exc:
            self._json_response(HTTPStatus.BAD_REQUEST, {"error": str(exc)})
            return
        except Exception:
            logger.exception("Local ASR finalization failed.")
            self._json_response(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": "Local ASR finalization failed."})
            return
        self._json_response(HTTPStatus.OK, stats)

    def _json_response(self, status: HTTPStatus, payload: dict[str, object]) -> None:
        body = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        self.send_response(status)
        self._send_security_headers()
        self._add_extension_cors_header()
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _add_extension_cors_header(self) -> None:
        origin = self.headers.get("Origin")
        if self.server.extension_origin and origin == self.server.extension_origin:
            self.send_header("Access-Control-Allow-Origin", origin)
            self.send_header("Vary", "Origin")

    def _send_security_headers(self) -> None:
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Referrer-Policy", "no-referrer")
        self.send_header(
            "Content-Security-Policy",
            "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; "
            "worker-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'",
        )

    def log_message(self, format: str, *args: object) -> None:
        logger.debug("Local capture HTTP request from %s", self.client_address[0])


def positive_port(value: str) -> int:
    try:
        port = int(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError("port must be an integer") from exc
    if not 0 < port <= 65_535:
        raise argparse.ArgumentTypeError("port must be between 1 and 65535")
    return port


def main() -> None:
    parser = argparse.ArgumentParser(description="Local-only browser tab audio bridge")
    parser.add_argument("--port", type=positive_port, default=8_765)
    parser.add_argument("--asr-model-dir", type=Path, help="Enable local English sherpa-onnx streaming ASR")
    parser.add_argument("--extension-origin", help="Allow one exact chrome-extension:// origin for local bridge calls")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    registry = CaptureRegistry(asr_factory=sherpa_factory(args.asr_model_dir) if args.asr_model_dir else None)
    with LocalCaptureHTTPServer(args.port, registry, args.extension_origin) as server:
        logger.info("Local capture bridge ready at http://127.0.0.1:%s", server.server_port)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            logger.info("Stopping local capture bridge.")


if __name__ == "__main__":
    main()
