from __future__ import annotations

import json
import threading
from collections.abc import Iterator
from typing import Any
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from studysub.asr import RecognitionEvent

import numpy as np
import pytest

from studysub.browser_bridge import CaptureRegistry, LocalCaptureHTTPServer


@pytest.fixture
def bridge() -> Iterator[tuple[LocalCaptureHTTPServer, str, str]]:
    server = LocalCaptureHTTPServer(
        0,
        CaptureRegistry(max_capture_seconds=1, idle_timeout_seconds=60),
    )
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    host, port = server.server_address
    origin = f"http://{host}:{port}"
    try:
        yield server, origin, origin
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


def request(
    url: str,
    path: str,
    body: bytes = b"",
    content_type: str = "application/json",
    origin: str | None = None,
) -> Any:
    headers = {"Content-Type": content_type}
    if origin is not None:
        headers["Origin"] = origin
    req = Request(f"{url}{path}", data=body, headers=headers, method="POST")
    return urlopen(req, timeout=2)


def create_session(url: str, origin: str, sample_rate: int = 16_000) -> str:
    response = request(
        url,
        "/api/session",
        json.dumps({"sample_rate": sample_rate}).encode(),
        origin=origin,
    )
    assert response.status == 201
    return json.loads(response.read())["token"]


def test_bridge_serves_local_capture_assets_with_privacy_headers(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
) -> None:
    _, url, _ = bridge
    with urlopen(f"{url}/", timeout=2) as response:
        page = response.read().decode()
        assert response.headers["Content-Security-Policy"]
        assert response.headers["Cache-Control"] == "no-store"
    assert "not saved to disk or uploaded" in page
    with urlopen(f"{url}/capture.js", timeout=2) as response:
        assert response.headers.get_content_type() == "text/javascript"
        assert b"getDisplayMedia" in response.read()
    with urlopen(f"{url}/capture-worklet.js", timeout=2) as response:
        assert b"registerProcessor" in response.read()
    with urlopen(f"{url}/test-signal", timeout=2) as response:
        assert b"440 Hz" in response.read()


def test_bridge_consumes_pcm_and_keeps_only_aggregate_stats(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
) -> None:
    server, url, origin = bridge
    token = create_session(url, origin)
    pcm = np.array([16_384, -16_384], dtype="<i2").tobytes()

    with request(url, f"/api/audio/{token}", pcm, "application/octet-stream", origin) as response:
        stats = json.loads(response.read())

    assert stats["frame_count"] == 2
    assert stats["duration_seconds"] == pytest.approx(2 / 16_000)
    assert stats["chunk_rms"] == pytest.approx(0.5)
    assert stats["peak"] == pytest.approx(0.5)
    session = server.registry._sessions[token]
    assert set(session.__slots__) == {
        "sample_rate",
        "frame_count",
        "sum_squares",
        "peak",
        "last_activity",
        "recognizer",
    }
    with request(url, f"/api/finish/{token}", b"{}", origin=origin) as response:
        final_stats = json.loads(response.read())
    assert final_stats["frame_count"] == 2
    assert server.registry.session_count() == 0


def test_asr_registry_emits_events_and_closes_recognizer() -> None:
    class FakeASR:
        closed = False

        def accept_pcm16(self, payload: bytes, sample_rate: int) -> list[RecognitionEvent]:
            assert sample_rate == 16_000
            return [RecognitionEvent("partial", "lecture", 0.0, len(payload) / 2 / sample_rate)]

        def finish(self) -> list[RecognitionEvent]:
            return []

        def close(self) -> None:
            self.closed = True

    fake = FakeASR()
    registry = CaptureRegistry(asr_factory=lambda: fake)
    token = registry.create(16_000)
    with pytest.raises(RuntimeError, match="Too many"):
        registry.create(16_000)

    result = registry.consume(token, np.array([100, 200], dtype="<i2").tobytes())
    assert result["events"] == [
        {"kind": "partial", "text": "lecture", "start_seconds": 0.0, "end_seconds": 2 / 16_000}
    ]
    registry.finish(token)
    assert fake.closed


def test_bridge_allows_only_configured_extension_origin() -> None:
    extension_origin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop"
    server = LocalCaptureHTTPServer(0, CaptureRegistry(), extension_origin)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    host, port = server.server_address
    url = f"http://{host}:{port}"
    try:
        preflight = Request(
            f"{url}/api/session",
            headers={
                "Origin": extension_origin,
                "Access-Control-Request-Method": "POST",
                "Access-Control-Request-Headers": "content-type",
            },
            method="OPTIONS",
        )
        with urlopen(preflight, timeout=2) as response:
            assert response.status == 204
            assert response.headers["Access-Control-Allow-Origin"] == extension_origin

        token = create_session(url, extension_origin)
        with pytest.raises(HTTPError) as error:
            request(url, "/api/session", b'{"sample_rate":16000}', origin="chrome-extension://pppppppppppppppppppppppppppppppp")
        assert error.value.code == 403
        with request(url, f"/api/finish/{token}", b"{}", origin=extension_origin):
            pass
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


def test_bridge_rejects_cross_origin_audio_requests(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
) -> None:
    _, url, origin = bridge
    token = create_session(url, origin)
    pcm = np.array([100], dtype="<i2").tobytes()

    with pytest.raises(HTTPError) as error:
        request(url, f"/api/audio/{token}", pcm, "application/octet-stream", "http://example.test")

    assert error.value.code == 403


@pytest.mark.parametrize(
    ("sample_rate", "expected_status"),
    [(0, 400), (True, 400), (300_000, 400)],
)
def test_bridge_rejects_invalid_session_sample_rates(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
    sample_rate: object,
    expected_status: int,
) -> None:
    _, url, origin = bridge
    body = json.dumps({"sample_rate": sample_rate}).encode()
    try:
        request(url, "/api/session", body, origin=origin)
    except HTTPError as error:
        assert error.code == expected_status
    else:
        pytest.fail("Invalid sample rate was accepted.")


def test_bridge_enforces_maximum_capture_duration(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
) -> None:
    _, url, origin = bridge
    token = create_session(url, origin, sample_rate=16_000)
    full_second = np.zeros(16_000, dtype="<i2").tobytes()
    with request(url, f"/api/audio/{token}", full_second, "application/octet-stream", origin):
        pass

    one_extra_frame = np.zeros(1, dtype="<i2").tobytes()
    with pytest.raises(HTTPError) as error:
        request(url, f"/api/audio/{token}", one_extra_frame, "application/octet-stream", origin)
    assert error.value.code == 413


@pytest.mark.parametrize(
    ("payload", "content_type"),
    [
        (b"\x00", "application/octet-stream"),
        (b"", "application/octet-stream"),
        (b"\x00\x00", "text/plain"),
    ],
)
def test_bridge_rejects_malformed_pcm_requests(
    bridge: tuple[LocalCaptureHTTPServer, str, str],
    payload: bytes,
    content_type: str,
) -> None:
    _, url, origin = bridge
    token = create_session(url, origin)

    with pytest.raises(HTTPError) as error:
        request(url, f"/api/audio/{token}", payload, content_type, origin)

    assert error.value.code == 400
