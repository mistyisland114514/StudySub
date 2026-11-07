"""Bounded synthetic test helper: copy one browser process stream to speakers.

The tested browser is expected to play only the fixed local synthetic WAV to the
VB-CABLE default render endpoint. Windows Live Captions reads that endpoint. This
helper captures only the explicitly selected browser process and mirrors its PCM
to the previously saved physical speaker so the test remains audible. Samples
are never written to disk.
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import sys
import time
from pathlib import Path
from typing import Any


ROOT = Path(__file__).resolve().parents[2]
MAX_SECONDS = 20


def _open_browser_process(pid: int) -> tuple[Any, str, Any]:
    """Open an inspect-only handle and verify the exact browser image."""
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
    kernel32.OpenProcess.restype = ctypes.c_void_p
    kernel32.QueryFullProcessImageNameW.argtypes = [
        ctypes.c_void_p, ctypes.c_uint32, ctypes.c_wchar_p, ctypes.POINTER(ctypes.c_uint32)
    ]
    kernel32.QueryFullProcessImageNameW.restype = ctypes.c_int
    kernel32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
    kernel32.GetExitCodeProcess.restype = ctypes.c_int
    kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
    kernel32.CloseHandle.restype = ctypes.c_int
    handle = kernel32.OpenProcess(0x1000, 0, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        raise OSError(ctypes.get_last_error(), "Cannot open selected browser process")
    buffer = ctypes.create_unicode_buffer(32768)
    length = ctypes.c_uint32(len(buffer))
    if not kernel32.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(length)):
        error = ctypes.get_last_error()
        kernel32.CloseHandle(handle)
        raise OSError(error, "Cannot read selected process image")
    return (handle, Path(buffer.value).name.casefold(), kernel32)


def _speaker(device_id: str) -> Any:
    try:
        import soundcard
    except ImportError as exc:
        raise RuntimeError("The project virtual environment is missing soundcard.") from exc
    speaker = soundcard.get_speaker(device_id)
    if str(speaker.id) != device_id:
        raise RuntimeError("The physical speaker id did not match the selected device.")
    return speaker


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pid", type=int, required=True, help="Exact dedicated browser process id")
    parser.add_argument("--physical-id", required=True, help="Exact saved physical speaker endpoint id")
    parser.add_argument("--seconds", type=float, default=15.0)
    parser.add_argument("--wait-for-go", action="store_true", help="Start only after stdin receives 'go'")
    args = parser.parse_args(argv)
    if args.pid <= 0 or not 0 < args.seconds <= MAX_SECONDS:
        parser.error(f"pid must be positive and seconds must be in 0..{MAX_SECONDS}")
    if os.name != "nt":
        parser.error("This probe only runs on Windows.")

    sys.path.insert(0, str(ROOT / "src"))
    from studysub.audio.process_loopback import ProcessLoopbackSource

    try:
        target_handle, image, kernel32 = _open_browser_process(args.pid)
    except OSError as exc:
        parser.error(f"Cannot verify target process: {exc}")
    if image not in {"msedge.exe", "chrome.exe", "firefox.exe"}:
        kernel32.CloseHandle(target_handle)
        parser.error("The target PID must belong to a supported browser executable.")

    capture = None
    capture_started = False
    frames = 0
    started = time.monotonic()
    try:
        speaker = _speaker(args.physical_id)
        capture = ProcessLoopbackSource(device_id=str(args.pid), sample_rate=48_000)
        capture.start()
        capture_started = True
        if args.wait_for_go and sys.stdin.readline().strip() != "go":
            raise RuntimeError("Probe start gate was not released.")
        deadline = time.monotonic() + args.seconds
        with speaker.player(48_000, channels=2) as player:
            while time.monotonic() < deadline:
                code = ctypes.c_uint32()
                if not kernel32.GetExitCodeProcess(target_handle, ctypes.byref(code)) or code.value != 259:
                    break
                chunk = capture.read()
                if chunk.sample_rate != 48_000 or chunk.samples.ndim != 2 or chunk.samples.shape[1] != 2:
                    raise RuntimeError("Process loopback returned an unexpected audio format.")
                player.play(chunk.samples)
                frames += int(chunk.samples.shape[0])
    finally:
        if capture_started and capture is not None:
            capture.stop()
        kernel32.CloseHandle(target_handle)

    result = {
        "mode": "browser-process-loopback-to-physical-monitor",
        "target_pid": args.pid,
        "target_image": image,
        "physical_endpoint_id": args.physical_id,
        "frames_mirrored": frames,
        "elapsed_seconds": round(time.monotonic() - started, 3),
        "max_seconds": MAX_SECONDS,
        "samples_persisted": False,
    }
    output = ROOT / "build" / "audio-routing" / "browser-monitor-result.json"
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=2))
    return 0 if frames else 1


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as exc:
        print(f"Browser audio monitor stopped: {exc}", file=sys.stderr)
        raise SystemExit(2)
