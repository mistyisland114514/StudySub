"""Owned-browser synthetic isolation probe; no default-output changes or mic.

The user clicks Play in the dedicated Edge window. The fixed WAV request gates
capture initialization; a second owned player supplies a known speech distractor.
PCM stays in memory. Numerical matches do not establish caption/translation quality.
"""
from __future__ import annotations

import argparse
from contextlib import ExitStack
import json
import math
import subprocess
import sys
import threading
import time
from pathlib import Path

import numpy as np
from scipy.signal import correlate, resample_poly

import browser_fixture
import probe
from owned_edge import OwnedEdge


def signal_match(recording: np.ndarray, reference: np.ndarray) -> dict:
    x = np.asarray(recording, dtype=np.float64)
    y = np.asarray(reference, dtype=np.float64)
    if x.ndim != 1 or y.ndim != 1 or len(y) < 2 or len(x) < len(y):
        raise ValueError("A complete one-dimensional reference is required")
    if not np.isfinite(x).all() or not np.isfinite(y).all():
        raise ValueError("Non-finite audio")
    y = y - y.mean()
    energy = float(y @ y)
    if energy <= 1e-12:
        raise ValueError("Silent reference")
    dots = correlate(x, y, mode="valid", method="fft")
    # Compare correlations only where a full reference is present.
    sums = np.r_[0.0, np.cumsum(x)]
    squares = np.r_[0.0, np.cumsum(x * x)]
    n = len(y)
    window_energy = np.maximum(0.0, squares[n:] - squares[:-n] - (sums[n:] - sums[:-n]) ** 2 / n)
    scores = np.abs(dots) / np.sqrt(np.maximum(energy * window_energy, 1e-24))
    index = int(np.argmax(scores))
    return {"correlation": round(min(1.0, float(scores[index])), 6),
            "gain": round(float(dots[index]) / energy, 6), "offset_seconds": round(index / 16000, 4)}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--physical-id")
    source.add_argument("--current-physical", action="store_true",
                        help="Use the current default only if it is a physical output; never change it")
    parser.add_argument("--wait-seconds", type=int, default=180)
    parser.add_argument("--relay-id", help="Copy owned Edge audio to exact CABLE endpoint; sequential physical-only control")
    parser.add_argument("--synthetic-autoplay", action="store_true", help="Explicit opt-in for unattended fixed synthetic audio in owned profile only")
    args = parser.parse_args()
    if not 1 <= args.wait_seconds <= 300:
        parser.error("wait-seconds must be 1..300")
    soundcard = probe._soundcard()
    endpoints, default_id = probe._get_inventory(soundcard)
    if args.current_physical:
        args.physical_id = default_id
    if args.physical_id != default_id or default_id not in {d.id for d in endpoints}:
        parser.error("Expected the exact physical output to remain default; no settings will be changed")
    if "cable" in next(d.name.casefold() for d in endpoints if d.id == default_id):
        parser.error("This stage requires physical-speaker default output")
    if args.relay_id:
        probe.validate_route(args.relay_id, args.physical_id, default_id, endpoints, retained_device_test=True)
    target = probe.load_fixture("target")
    distractor = probe.load_fixture("distractor")
    seconds = max(target.duration_seconds, distractor.duration_seconds) + 3
    if seconds > 20:
        parser.error("Fixed fixtures exceed the 20-second capture bound")

    sys.path.insert(0, str(probe.ROOT / "src"))
    from studysub.audio.process_loopback import ProcessLoopbackSource

    requested = threading.Event()
    ready = threading.Event()
    state = {"armed": False}

    def gate() -> bool:
        requested.set()
        return ready.wait(10) and state["armed"]

    server_options = {"synthetic_autoplay": True} if args.synthetic_autoplay else {}
    server, url = browser_fixture.make_server(browser_fixture.read_audio(target.path), gate, **server_options)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    owned = None
    capture = None
    player = None
    outputs = ExitStack()
    result = {"mode": "owned-edge-process-isolation", "defaultEndpointChanged": False,
              "microphoneOpened": False, "pcmPersisted": False, "recognitionVerified": False,
              "translationVerified": False, "captureStarted": False, "captureLimitSeconds": 20}
    if args.relay_id:
        result.update(mode="owned-edge-caption-relay", relayEndpointId=args.relay_id,
                      controlMode="sequential-physical-only-after-capture-stop", routedFrames=0)
    try:
        owned = OwnedEdge(probe.BUILD_DIR, url, **server_options)
        result.update({"browserPid": owned.pid, "ownedProfile": str(owned.profile), "url": url})
        print(json.dumps({"state": "waiting-for-user-play", **result}, ensure_ascii=True), flush=True)
        print("请先暂停其他音视频，再在新 Edge 测试窗口点击“播放合成英语”。\n"
              "本次只用固定合成内容，不开麦克风、不修改默认声音设备。\n"
              "若看不到测试窗口，请保留这个控制台的提示并反馈；不要在日常网页播放内容。", flush=True)
        deadline = time.monotonic() + args.wait_seconds
        while not requested.wait(0.25):
            _ = owned.pid
            if time.monotonic() >= deadline:
                raise TimeoutError("No user playback request; no audio capture started")
        capture = ProcessLoopbackSource(device_id=str(owned.pid), sample_rate=48000)
        capture.start()
        result["captureStarted"] = True
        relay = None
        if args.relay_id:
            speaker = soundcard.get_speaker(args.relay_id)
            if str(speaker.id) != args.relay_id:
                raise RuntimeError("Relay endpoint mismatch")
            relay = outputs.enter_context(speaker.player(48000, channels=2))
        else:
            player = subprocess.Popen([sys.executable, str(Path(probe.__file__).resolve()),
                                   "_worker", "player", args.physical_id, "distractor"],
                                  stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
        chunks = []
        started = time.monotonic()
        deadline = started + seconds
        state["armed"] = True
        ready.set()
        frames = 0
        while time.monotonic() < deadline:
            _ = owned.pid
            chunk = capture.read()
            if chunk.sample_rate != 48000 or chunk.samples.ndim != 2 or chunk.samples.shape[1] != 2:
                raise RuntimeError("Unexpected process-loopback format")
            chunks.append(np.mean(chunk.samples, axis=1))
            if relay is not None:
                relay.play(chunk.samples)
                result["routedFrames"] += len(chunk.samples)
            frames += len(chunk.samples)
            if frames > 48000 * 21:
                raise RuntimeError("Capture exceeded the in-memory sample bound")
        capture.stop()
        capture = None
        outputs.close()
        if args.relay_id:
            print("目标捕获和CABLE转发已停止；现在只从扬声器播放purple elephants/secret marker干扰。", flush=True)
            player = subprocess.Popen([sys.executable, str(Path(probe.__file__).resolve()),
                                       "_worker", "player", args.physical_id, "distractor"],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
            try:
                player.wait(timeout=20)
            except subprocess.TimeoutExpired:
                raise RuntimeError("Physical-only control exceeded time bound")
        _, error = player.communicate(timeout=2)
        if player.returncode != 0:
            raise RuntimeError("Distractor playback failed: " + (error or "")[-400:])
        recording = resample_poly(np.concatenate(chunks), 1, 3)
        matches = {"target": signal_match(recording, target.samples),
                   "distractor": signal_match(recording, distractor.samples)}
        ratio = abs(matches["distractor"]["gain"]) / max(abs(matches["target"]["gain"]), 1e-12)
        result.update({"capturedSeconds": round(len(recording) / 16000, 3), "matches": matches,
                       "distractorToTargetMatchedGainDb": round(20 * math.log10(max(ratio, 1e-12)), 2),
                       "distractorCompleted": True,
                       "signalMatchPassed": matches["target"]["correlation"] >= 0.5 and matches["distractor"]["correlation"] < 0.2})
    except Exception as exc:
        result["error"] = str(exc)
    finally:
        state["armed"] = False
        ready.set()
        cleanup_errors = []
        def cleanup(name, action):
            try:
                action()
            except Exception as exc:
                cleanup_errors.append(f"{name}: {exc}")
        if capture is not None:
            cleanup("capture", capture.stop)
        cleanup("relay", outputs.close)
        if player is not None and player.poll() is None:
            cleanup("distractor stop", player.terminate)
            cleanup("distractor wait", lambda: player.communicate(timeout=5))
        if owned is not None:
            cleanup("owned browser", owned.close)
        cleanup("server stop", server.shutdown)
        cleanup("server close", server.server_close)
        thread.join(timeout=3)
        if cleanup_errors:
            result["cleanupErrors"] = cleanup_errors
        result["ownedBrowserClosed"] = owned is not None and owned.process.poll() is not None
        path = probe.BUILD_DIR / ("browser-relay-result.json" if args.relay_id else "browser-isolation-result.json")
        path.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(result, ensure_ascii=True), flush=True)
    return 0 if result.get("signalMatchPassed") and "error" not in result and not result.get("cleanupErrors") else 1


if __name__ == "__main__":
    raise SystemExit(main())
