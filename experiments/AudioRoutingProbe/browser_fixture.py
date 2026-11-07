"""Serve only the fixed synthetic fixture on loopback; never auto-play audio.

No browser launch, recording, endpoint switch, or user-profile access occurs here.
The printed URL is a verification target, not evidence of browser-tool approval.
"""
from __future__ import annotations

import argparse
import io
import json
import secrets
import time
import wave
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from typing import Callable

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
MAX_BYTES = 1_000_000


def read_audio(path: Path) -> bytes:
    if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_BYTES:
        raise ValueError("Missing or oversized fixed synthetic fixture")
    data = path.read_bytes()
    with wave.open(io.BytesIO(data), "rb") as wav:
        frames = wav.getnframes()
        if (wav.getnchannels(), wav.getsampwidth(), wav.getframerate(), wav.getcomptype()) != (1, 2, 16000, "NONE"):
            raise ValueError("Expected fixed mono PCM16 16000 Hz fixture")
        if not 0 < frames <= 30 * 16000 or len(wav.readframes(frames)) != frames * 2:
            raise ValueError("Invalid synthetic fixture duration or truncated PCM")
    return data


def make_server(audio: bytes, audio_gate: Callable[[], bool] | None = None, *, synthetic_autoplay: bool = False) -> tuple[HTTPServer, str]:
    prefix = "/" + secrets.token_hex(16) + "/"
    page = (HERE / "browser_fixture.html").read_bytes()
    if audio_gate is not None:
        note = "<p>专用浏览器隔离测试：点击播放后会同时听到两段固定合成英语，约15秒。只捕获本测试浏览器，不修改声音设置或开启麦克风。</p>"
        page = page.replace(b"<!-- probe-note -->", note.encode("utf-8"))
    script = (HERE / "browser_fixture.js").read_bytes()
    if synthetic_autoplay:
        script += b'\n// Explicitly authorized, owned synthetic fixture only.\ndocument.querySelector("#play").click();\n'
    assets = {
        prefix + "browser-fixture.html": ("text/html; charset=utf-8", page),
        prefix + "probe.js": ("text/javascript; charset=utf-8", script),
        prefix + "target.wav": ("audio/wav", audio),
    }

    class Handler(BaseHTTPRequestHandler):
        def setup(self) -> None:
            super().setup()
            # A partial local request must not keep this bounded server alive.
            self.connection.settimeout(2)

        def log_message(self, *_args: object) -> None:
            pass

        def do_GET(self) -> None:
            self.respond(False)

        def do_HEAD(self) -> None:
            self.respond(True)

        def respond(self, head: bool) -> None:
            expected_host = f"127.0.0.1:{self.server.server_port}"
            if self.headers.get("Host") != expected_host:
                self.send_error(403)
                return
            asset = assets.get(self.path)
            if asset is None:
                self.send_error(404)
                return
            if not head and self.path == prefix + "target.wav" and audio_gate is not None:
                if not audio_gate():
                    self.send_error(503, "Synthetic probe is not armed")
                    return
            mime, body = asset
            self.send_response(200)
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("Content-Security-Policy", "default-src 'none'; script-src 'self'; media-src 'self'; base-uri 'none'; frame-ancestors 'none'")
            self.send_header("Permissions-Policy", "microphone=(), camera=()")
            self.end_headers()
            if not head:
                self.wfile.write(body)

    server = HTTPServer(("127.0.0.1", 0), Handler)
    server.timeout = 0.5
    return server, f"http://127.0.0.1:{server.server_port}{prefix}browser-fixture.html"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seconds", type=int, default=300, help="Server lifetime, 1..600 seconds")
    args = parser.parse_args()
    if not 1 <= args.seconds <= 600:
        parser.error("seconds must be 1..600")
    audio = read_audio(ROOT / "build/audio-routing/fixtures/target.wav")
    server, url = make_server(audio)
    print(json.dumps({"url": url, "expires_after_seconds": args.seconds, "audio_autoplay": False}), flush=True)
    deadline = time.monotonic() + args.seconds
    try:
        while time.monotonic() < deadline:
            server.handle_request()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
