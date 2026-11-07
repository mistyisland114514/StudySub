"""Exercise a packaged host with the approved model's public sample WAV.

No microphone is opened, no audio is played or saved, and no service is called.
"""

from __future__ import annotations

import argparse
import base64
from pathlib import Path
from queue import Queue
import subprocess
from threading import Thread
import time
import wave

from studysub.native_host import read_message, write_message
from studysub.resources import MODEL_DIRECTORY_NAME

ROOT = Path(__file__).resolve().parents[1]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package_root", type=Path)
    args = parser.parse_args()
    executable = args.package_root.resolve() / "StudySubNativeHost" / "StudySubNativeHost.exe"
    sample = ROOT / "models" / MODEL_DIRECTORY_NAME / "test_wavs" / "0.wav"
    messages: Queue[dict] = Queue()
    process = subprocess.Popen(
        [str(executable), "chrome-extension://goljbephifckdpnebkcllfbljgppdokg/", "--parent-window=0"],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )

    def read_output() -> None:
        try:
            while (message := read_message(process.stdout)) is not None:
                messages.put(message)
        except Exception as exc:
            messages.put({"type": "reader_error", "message": str(exc)})
        messages.put({"type": "eof"})

    Thread(target=read_output, daemon=True).start()
    translations, finals = [], []

    def receive(expected: str, request_id: int | None = None) -> dict:
        while True:
            message = messages.get(timeout=40)
            if message["type"] in ("error", "reader_error", "eof"):
                raise RuntimeError(message)
            if message["type"] == "translation":
                translations.append(message)
            finals.extend(item for item in message.get("events", []) if item["kind"] == "final")
            if message["type"] == expected and (request_id is None or message.get("request_id") == request_id):
                return message

    started_at = time.perf_counter()
    try:
        with wave.open(str(sample), "rb") as audio:
            assert audio.getnchannels() == 1 and audio.getsampwidth() == 2
            write_message(process.stdin, {"type": "start", "sample_rate": audio.getframerate(), "translate": True})
            assert receive("started")["translation_enabled"]
            request_id = 0
            while block := audio.readframes(2048):
                write_message(process.stdin, {
                    "type": "audio", "request_id": request_id,
                    "sample_rate": audio.getframerate(), "pcm16_base64": base64.b64encode(block).decode(),
                })
                receive("events", request_id)
                request_id += 1
        write_message(process.stdin, {"type": "stop"})
        assert not receive("stopped")["translation_pending"]
        assert finals and len(finals) == len(translations)
        assert {item["segment_id"] for item in finals} == {item["segment_id"] for item in translations}
        assert all(item["text"] and not item["error"] for item in translations)
        process.stdin.close()
        process.wait(timeout=10)
        assert process.returncode == 0
        print(f"Packaged bilingual host passed: {len(finals)} final(s), {len(translations)} Chinese result(s), "
              f"{time.perf_counter() - started_at:.2f}s total; exit 0.")
    finally:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=5)


if __name__ == "__main__":
    main()
