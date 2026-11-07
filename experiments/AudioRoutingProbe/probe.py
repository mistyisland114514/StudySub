"""Offline-safe endpoint-routing probe for Windows Live Captions.

The default command only inventories playback endpoints. ``run`` is an
explicit, bounded experiment using the two fixed synthetic WAV fixtures.
It never changes the Windows default endpoint and never opens a physical mic.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
import time
import wave
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any, Iterable


ROOT = Path(__file__).resolve().parents[2]
BUILD_DIR = ROOT / "build" / "audio-routing"
FIXTURE_DIR = BUILD_DIR / "fixtures"
FIXTURES = {"target": "target.wav", "distractor": "distractor.wav"}
SAMPLE_RATE = 16_000
MAX_FIXTURE_SECONDS = 30
RUN_LIMIT_SECONDS = 20
MONITOR_CHUNK_FRAMES = 1024


class ProbeError(ValueError):
    """An invalid or unsafe probe request."""


@dataclass(frozen=True)
class Endpoint:
    id: str
    name: str
    channels: int | None = None


@dataclass(frozen=True)
class WavFixture:
    name: str
    path: Path
    samples: Any
    sample_rate: int
    duration_seconds: float


def _fixture_path(name: str, fixture_dir: Path = FIXTURE_DIR) -> Path:
    if name not in FIXTURES:
        raise ProbeError(f"Unknown fixture: {name}")
    base = fixture_dir.resolve()
    path = (base / FIXTURES[name]).resolve()
    if path.parent != base or not path.is_file():
        raise ProbeError(f"Required fixed fixture is missing or outside {base}: {name}")
    return path


def load_fixture(name: str, fixture_dir: Path = FIXTURE_DIR) -> WavFixture:
    """Read one fixed fixture, enforcing mono 16 kHz PCM16 and <=30 seconds."""
    path = _fixture_path(name, fixture_dir)
    try:
        with wave.open(str(path), "rb") as wav:
            channels = wav.getnchannels()
            sample_width = wav.getsampwidth()
            sample_rate = wav.getframerate()
            frame_count = wav.getnframes()
            compression = wav.getcomptype()
            raw = wav.readframes(frame_count) if channels == 1 and sample_width == 2 and sample_rate == SAMPLE_RATE and 0 < frame_count <= SAMPLE_RATE * MAX_FIXTURE_SECONDS else b""
    except (wave.Error, OSError) as exc:
        raise ProbeError(f"Cannot read fixture {name}: {exc}") from exc

    if channels != 1 or sample_width != 2 or sample_rate != SAMPLE_RATE:
        raise ProbeError(
            f"{name} must be mono PCM16 at {SAMPLE_RATE} Hz "
            f"(got channels={channels}, width={sample_width}, rate={sample_rate})"
        )
    if compression != "NONE":
        raise ProbeError(f"{name} must use uncompressed PCM")
    if frame_count <= 0 or frame_count > SAMPLE_RATE * MAX_FIXTURE_SECONDS:
        raise ProbeError(f"{name} must contain 1..{MAX_FIXTURE_SECONDS} seconds of audio")

    if len(raw) != frame_count * channels * sample_width:
        raise ProbeError(f"{name} has truncated PCM samples")

    import numpy as np

    samples = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
    return WavFixture(name, path, samples, sample_rate, frame_count / sample_rate)


def validate_route(
    target_id: str,
    physical_id: str,
    default_id: str,
    endpoints: Iterable[Endpoint],
    *,
    retained_device_test: bool = False,
) -> tuple[Endpoint, Endpoint]:
    devices = {device.id: device for device in endpoints}
    if not target_id or not physical_id:
        raise ProbeError("--target-id and --physical-id are required")
    if target_id == physical_id:
        raise ProbeError("Target and physical endpoints must be different")
    if target_id not in devices:
        raise ProbeError("Target endpoint id is not present in playback inventory")
    if physical_id not in devices:
        raise ProbeError("Physical endpoint id is not present in playback inventory")
    target = devices[target_id]
    physical = devices[physical_id]
    if retained_device_test and default_id != physical_id:
        raise ProbeError("Retained-device test requires default playback to be restored to --physical-id")
    if not retained_device_test and default_id != target_id:
        raise ProbeError("Current default playback endpoint must already be --target-id")
    if not any(token in target.name.casefold() for token in ("vb-audio", "cable")):
        raise ProbeError("Target endpoint name must contain VB-Audio or CABLE")
    return target, physical


def inventory_payload(speakers: Iterable[Any], default_speaker: Any) -> dict[str, Any]:
    """Convert only playback endpoint metadata into the saved inventory shape."""
    devices = [
        Endpoint(
            id=str(speaker.id),
            name=str(speaker.name),
            channels=getattr(speaker, "channels", None),
        )
        for speaker in speakers
    ]
    return {
        "default_id": str(default_speaker.id),
        "playback_devices": [asdict(device) for device in devices],
    }


def _write_json(path: Path, payload: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def _soundcard() -> Any:
    try:
        import soundcard
    except ImportError as exc:
        raise ProbeError("soundcard is required; no dependency installation is attempted") from exc
    return soundcard


def _get_inventory(soundcard_module: Any) -> tuple[list[Endpoint], str]:
    speakers = soundcard_module.all_speakers()
    default_speaker = soundcard_module.default_speaker()
    endpoints = [
        Endpoint(str(speaker.id), str(speaker.name), getattr(speaker, "channels", None))
        for speaker in speakers
    ]
    return endpoints, str(default_speaker.id)


def _inventory_command() -> int:
    soundcard = _soundcard()
    payload = inventory_payload(soundcard.all_speakers(), soundcard.default_speaker())
    destination = BUILD_DIR / "endpoints.json"
    _write_json(destination, payload)
    print(json.dumps(payload, ensure_ascii=False, indent=2))
    print(f"Saved playback endpoint inventory: {destination}")
    return 0


def _player_worker(device_id: str, fixture_name: str, wait_for_go: bool = False) -> int:
    """Child process: play one validated fixed synthetic fixture on one id."""
    fixture = load_fixture(fixture_name)
    soundcard = _soundcard()
    speaker = soundcard.get_speaker(device_id)
    if str(speaker.id) != device_id:
        raise ProbeError("Soundcard returned a different speaker id")
    if wait_for_go and sys.stdin.readline().strip() != "go":
        raise ProbeError("Parent did not authorize the gated target player to start")
    import numpy as np

    # Soundcard's get_speaker selects an explicit WASAPI id; its play() call
    # blocks until the fixture has been submitted to that endpoint.
    speaker.play(np.asarray(fixture.samples, dtype=np.float32), fixture.sample_rate)
    return 0


def _monitor_worker(target_id: str, physical_id: str, duration_seconds: float) -> int:
    """Child process: relay only target-speaker loopback to physical output."""
    soundcard = _soundcard()
    microphones = soundcard.all_microphones(include_loopback=True)
    loopback = next(
        (
            microphone
            for microphone in microphones
            if getattr(microphone, "isloopback", False)
            and str(microphone.id) == target_id
        ),
        None,
    )
    if loopback is None:
        raise ProbeError("No loopback input matched the exact target endpoint id")
    physical = soundcard.get_speaker(physical_id)
    if str(physical.id) != physical_id:
        raise ProbeError("Soundcard returned a different physical speaker id")

    with loopback.recorder(48_000, channels=2, blocksize=MONITOR_CHUNK_FRAMES) as recorder:
        deadline = time.monotonic() + duration_seconds
        with physical.player(48_000, channels=2, blocksize=MONITOR_CHUNK_FRAMES) as player:
            while time.monotonic() < deadline:
                frames = recorder.record(MONITOR_CHUNK_FRAMES)
                # Stream each short chunk immediately; no samples are written.
                player.play(frames)
    return 0


def _worker_command(
    role: str,
    device_id: str,
    fixture_name: str | None = None,
    wait_for_go: bool = False,
) -> int:
    if role == "player":
        if fixture_name not in FIXTURES:
            raise ProbeError("Invalid fixed fixture name")
        return _player_worker(device_id, fixture_name, wait_for_go)
    if role == "monitor":
        if not fixture_name:
            raise ProbeError("Monitor worker requires the target id as its fixture argument")
        return _monitor_worker(fixture_name, device_id, RUN_LIMIT_SECONDS - 2)
    raise ProbeError("Unknown worker role")


def _run_command(target_id: str, physical_id: str, monitor: bool) -> int:
    soundcard = _soundcard()
    endpoints, default_id = _get_inventory(soundcard)
    target, physical = validate_route(target_id, physical_id, default_id, endpoints)

    # Validate both fixed fixtures before launching any audio process.
    load_fixture("target")
    load_fixture("distractor")

    command = [sys.executable, str(Path(__file__).resolve()), "_worker"]
    children: list[tuple[str, subprocess.Popen[str]]] = []
    started = time.monotonic()
    worker_specs = [
        ("target_playback", [*command, "player", target.id, "target"]),
        ("distractor_playback", [*command, "player", physical.id, "distractor"]),
    ]
    if monitor:
        worker_specs.append(("target_loopback_monitor", [*command, "monitor", physical.id, target.id]))

    statuses: dict[str, dict[str, Any]] = {}
    try:
        for name, argv in worker_specs:
            children.append((name, subprocess.Popen(argv, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)))

        deadline = started + RUN_LIMIT_SECONDS
        pending = {proc for _, proc in children}
        while pending and time.monotonic() < deadline:
            for _, proc in children:
                if proc in pending and proc.poll() is not None:
                    pending.remove(proc)
            if pending:
                time.sleep(0.05)

        for name, proc in children:
            timed_out = proc.poll() is None
            if timed_out:
                proc.terminate()
            try:
                _, stderr = proc.communicate(timeout=1)
            except subprocess.TimeoutExpired:
                proc.kill()
                _, stderr = proc.communicate()
            statuses[name] = {
                "completed": not timed_out and proc.returncode == 0,
                "timed_out": timed_out,
                "exit_code": proc.returncode,
                "error": (stderr or "").strip()[-1000:] or None,
            }
    finally:
        # The parent owns all child lifecycle and closes any still-running child.
        for _, proc in children:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=1)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()

    if not monitor:
        statuses["target_loopback_monitor"] = {"started": False, "reason": "monitor option not requested"}
    result = {
        "target_endpoint": {"id": target.id, "name": target.name},
        "physical_endpoint": {"id": physical.id, "name": physical.name},
        "elapsed_seconds": round(time.monotonic() - started, 3),
        "run_limit_seconds": RUN_LIMIT_SECONDS,
        "recognitionVerified": False,
        "results": statuses,
        "interpretation": "Playback/loopback completion only; this does not verify Live Captions recognition or translation.",
    }
    destination = BUILD_DIR / "result.json"
    _write_json(destination, result)
    print(json.dumps(result, ensure_ascii=False, indent=2))
    print(f"Saved playback/listening result: {destination}")
    return 0 if all(item.get("completed", True) for item in statuses.values()) else 1


def _run_capture_selected(target_id: str, physical_id: str, *, retained_device_test: bool = False,
                          caption_app_route_test: bool = False) -> int:
    """Capture only the paused child target player, then route its audio to target."""
    soundcard = _soundcard()
    endpoints, default_id = _get_inventory(soundcard)
    sequential_control = retained_device_test or caption_app_route_test
    target, physical = validate_route(target_id, physical_id, default_id, endpoints,
                                      retained_device_test=sequential_control)
    load_fixture("target")
    load_fixture("distractor")

    # Import the project's already-validated, fail-closed process-loopback adapter.
    sys.path.insert(0, str(ROOT / "src"))
    from studysub.audio.process_loopback import ProcessLoopbackSource

    command = [sys.executable, str(Path(__file__).resolve()), "_worker"]
    children: list[tuple[str, subprocess.Popen[str]]] = []
    capture: Any | None = None
    routed_frames = 0
    capture_started = False
    target_proc: subprocess.Popen[str] | None = None
    started = time.monotonic()
    statuses: dict[str, dict[str, Any]] = {}
    try:
        # The target child waits on stdin, so its PID is known before capture
        # starts and it cannot emit audio until the parent releases it.
        target_proc = subprocess.Popen(
            [*command, "player", physical.id, "target", "--wait-for-go"],
            stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            text=True,
        )
        children.append(("target_playback", target_proc))
        distractor_proc = None
        if not sequential_control:
            distractor_proc = subprocess.Popen(
                [*command, "player", physical.id, "distractor"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
                text=True,
            )
            children.append(("distractor_playback", distractor_proc))

        capture = ProcessLoopbackSource(device_id=str(target_proc.pid), sample_rate=SAMPLE_RATE * 3)
        capture.start()
        capture_started = True

        target_speaker = soundcard.get_speaker(target.id)
        if str(target_speaker.id) != target.id:
            raise ProbeError("Soundcard returned a different target speaker id")
        if target_proc.stdin is None:
            raise ProbeError("Could not open the target player's start gate")
        deadline = started + RUN_LIMIT_SECONDS
        playback_done_at: float | None = None
        with target_speaker.player(SAMPLE_RATE * 3, channels=2) as target_player:
            if sequential_control:
                print("阶段1：目标英语neural network/derivative，同时复制到CABLE。请观察系统字幕；下一阶段才播放干扰语音。", flush=True)
            target_proc.stdin.write("go\n")
            target_proc.stdin.flush()
            while time.monotonic() < deadline:
                chunk = capture.read()
                target_player.play(chunk.samples)
                routed_frames += int(chunk.samples.shape[0])
                if target_proc.poll() is not None and (distractor_proc is None or distractor_proc.poll() is not None):
                    if playback_done_at is None:
                        playback_done_at = time.monotonic()
                    if time.monotonic() - playback_done_at >= 0.5:
                        break

        for name, proc in children:
            timed_out = proc.poll() is None
            if timed_out:
                proc.terminate()
            try:
                _, stderr = proc.communicate(timeout=1)
            except subprocess.TimeoutExpired:
                proc.kill()
                _, stderr = proc.communicate()
            statuses[name] = {
                "completed": not timed_out and proc.returncode == 0,
                "timed_out": timed_out,
                "exit_code": proc.returncode,
                "error": (stderr or "").strip()[-1000:] or None,
            }
    except Exception as exc:
        statuses["capture_and_routing"] = {"completed": False, "error": str(exc)}
    finally:
        # Parent owns capture shutdown and every child process lifecycle.
        if capture is not None:
            try:
                capture.stop()
            except Exception as exc:
                statuses["capture_cleanup"] = {"completed": False, "error": str(exc)}
        for _, proc in children:
            if proc.stdin is not None:
                try:
                    proc.stdin.close()
                except OSError:
                    pass
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=1)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()

    for name, proc in children:
        if name not in statuses:
            statuses[name] = {
                "completed": proc.returncode == 0,
                "timed_out": False,
                "exit_code": proc.returncode,
                "error": None,
            }
    if sequential_control and all(item.get("completed", True) for item in statuses.values()):
        # Do not overlap the control speech: ASR might pick one of two mixed
        # voices even when it is listening to the wrong endpoint.
        print("阶段2：采集已停止；只从物理扬声器播放干扰英语，不向CABLE发送。请观察系统字幕是否出现purple elephants/secret marker。", flush=True)
        time.sleep(1)
        try:
            control = subprocess.run([*command, "player", physical.id, "distractor"],
                                     stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                                     text=True, timeout=RUN_LIMIT_SECONDS)
            statuses["physical_only_control"] = {"completed": control.returncode == 0,
                                                  "exit_code": control.returncode,
                                                  "error": (control.stderr or "").strip()[-1000:] or None}
        except subprocess.TimeoutExpired:
            statuses["physical_only_control"] = {"completed": False, "timed_out": True}
    result = {
        "mode": ("caption-app-route-test" if caption_app_route_test else
                 "retained-caption-device-test" if retained_device_test else "capture-selected-process-loopback"),
        "default_output_id": default_id,
        "captionDeviceRetentionVerified": False,
        "target_endpoint": {"id": target.id, "name": target.name},
        "physical_endpoint": {"id": physical.id, "name": physical.name},
        "captured_process_id": target_proc.pid if target_proc is not None else None,
        "capture_started": capture_started,
        "routed_frames": routed_frames,
        "elapsed_seconds": round(time.monotonic() - started, 3),
        "run_limit_seconds": RUN_LIMIT_SECONDS * (2 if sequential_control else 1) + (1 if sequential_control else 0),
        "capture_limit_seconds": RUN_LIMIT_SECONDS,
        "recognitionVerified": False,
        "results": statuses,
        "interpretation": "Only the owned target player's process loopback was routed; playback/capture completion does not verify Live Captions recognition or translation.",
    }
    destination = BUILD_DIR / ("caption-app-route-result.json" if caption_app_route_test else
                               "retained-device-result.json" if retained_device_test else "result.json")
    _write_json(destination, result)
    print(json.dumps(result, ensure_ascii=False, indent=2))
    print(f"Saved capture/playback result: {destination}")
    return 0 if all(item.get("completed", True) for item in statuses.values()) else 1


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Bounded, synthetic endpoint-routing probe")
    subparsers = parser.add_subparsers(dest="command")
    subparsers.add_parser("inventory", help="List playback endpoints and current default id")
    run_parser = subparsers.add_parser("run", help="Play the two fixed synthetic WAV fixtures")
    run_parser.add_argument("--target-id", required=True)
    run_parser.add_argument("--physical-id", required=True)
    run_parser.add_argument("--monitor", action="store_true", help="Relay exact target loopback to physical output")
    run_parser.add_argument(
        "--capture-selected",
        action="store_true",
        help="Capture only this probe's target WAV player PID and route it to the virtual target",
    )
    mode_group = run_parser.add_mutually_exclusive_group()
    mode_group.add_argument("--test-retained-device", action="store_true",
                            help="With --capture-selected only: require physical default after captions were primed on CABLE; manual recognition observation required")
    mode_group.add_argument("--test-caption-app-route", action="store_true",
                            help="With --capture-selected only: physical default plus separately prepared caption app route; sequential manual recognition check")
    return parser


def main(argv: list[str] | None = None) -> int:
    args_list = list(sys.argv[1:] if argv is None else argv)
    if args_list and args_list[0] == "_worker":
        try:
            if len(args_list) < 4:
                raise ProbeError("Invalid worker arguments")
            role = args_list[1]
            device_id = args_list[2]
            fixture_name = args_list[3]
            wait_for_go = args_list[4:] == ["--wait-for-go"]
            if args_list[4:] and not wait_for_go:
                raise ProbeError("Invalid worker option")
            return _worker_command(role, device_id, fixture_name, wait_for_go)
        except ProbeError as exc:
            print(f"Probe worker failed: {exc}", file=sys.stderr)
            return 1

    parser = build_parser()
    args = parser.parse_args(args_list)
    try:
        if args.command in (None, "inventory"):
            return _inventory_command()
        if args.command == "run":
            if (args.test_retained_device or args.test_caption_app_route) and not args.capture_selected:
                parser.error("Caption routing tests require --capture-selected")
            if args.monitor and args.capture_selected:
                parser.error("--monitor and --capture-selected cannot be used together")
            if args.capture_selected:
                return _run_capture_selected(args.target_id, args.physical_id,
                                             retained_device_test=args.test_retained_device,
                                             caption_app_route_test=args.test_caption_app_route)
            return _run_command(args.target_id, args.physical_id, args.monitor)
    except ProbeError as exc:
        print(f"Probe refused: {exc}", file=sys.stderr)
        return 2
    except (OSError, RuntimeError, IndexError) as exc:
        print(f"Probe failed: {exc}", file=sys.stderr)
        return 1
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
