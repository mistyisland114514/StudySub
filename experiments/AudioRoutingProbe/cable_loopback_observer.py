"""Bounded scalar-only observer for the already validated VB-CABLE Input loopback.

This tool never opens a physical microphone or the default-speaker loopback.
It accepts only the pinned CABLE endpoint ID from this machine's saved playback
inventory, and capture starts only with an explicit opt-in switch. PCM remains
in memory for correlation and is discarded before returning the scalar report.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import time
from typing import Any, Callable, Iterable

import numpy as np
from scipy.signal import resample_poly

import probe
from browser_isolation import signal_match


# From build/audio-routing/endpoints.json and the already exercised route/helper
# diagnostics. Fail closed if this machine's inventory changes.
PINNED_CABLE_ENDPOINT_ID = "{0.0.0.00000000}.{acd9046a-bc85-4833-aa2b-e7792d91400c}"
SAMPLE_RATE = 48_000
ANALYSIS_RATE = 16_000
BLOCK_FRAMES = 4_800  # 100 ms
MAX_SECONDS = 10
MIN_SECONDS = 1
CABLE_NAME_MARKERS = ("vb-audio", "cable")


class ObserverError(ValueError):
    """An unsafe or invalid observation request."""


def _same_id(left: str, right: str) -> bool:
    return left.casefold() == right.casefold()


def _is_cable_name(name: str) -> bool:
    folded = name.casefold()
    return any(marker in folded for marker in CABLE_NAME_MARKERS)


def validate_observer_request(endpoint_id: str, max_seconds: int) -> None:
    if not endpoint_id or not _same_id(endpoint_id, PINNED_CABLE_ENDPOINT_ID):
        raise ObserverError("Endpoint ID is not the pinned, validated CABLE Input endpoint.")
    if not MIN_SECONDS <= max_seconds <= MAX_SECONDS:
        raise ObserverError(f"max-seconds must be {MIN_SECONDS}..{MAX_SECONDS}.")


def resolve_exact_loopback(endpoint_id: str, speakers: Iterable[Any], microphones: Iterable[Any]) -> Any:
    """Return only the same-ID CABLE loopback input; never fall back by name."""
    if not _same_id(endpoint_id, PINNED_CABLE_ENDPOINT_ID):
        raise ObserverError("Endpoint ID is not the pinned, validated CABLE Input endpoint.")
    speaker_matches = [speaker for speaker in speakers if _same_id(str(speaker.id), endpoint_id)]
    if len(speaker_matches) != 1:
        raise ObserverError("Pinned CABLE playback endpoint is missing or ambiguous.")
    speaker = speaker_matches[0]
    if not _is_cable_name(str(speaker.name)):
        raise ObserverError("Pinned playback endpoint no longer identifies as VB-Audio/CABLE.")

    loopback_matches = [
        microphone for microphone in microphones
        if bool(getattr(microphone, "isloopback", False))
        and _same_id(str(microphone.id), endpoint_id)
    ]
    if len(loopback_matches) != 1:
        raise ObserverError("No unique loopback input exists for the exact CABLE endpoint ID.")
    loopback = loopback_matches[0]
    if not _is_cable_name(str(loopback.name)):
        raise ObserverError("Exact-ID loopback no longer identifies as VB-Audio/CABLE.")
    return loopback


def _scalar_report(chunks: list[np.ndarray], *, endpoint_id: str, endpoint_name: str,
                   max_seconds: int, started: float, chunk_times: list[float], fixture: Any,
                   clock=time.monotonic) -> dict[str, Any]:
    if not chunks:
        raise ObserverError("The exact CABLE loopback returned no samples.")
    capture = np.concatenate(chunks, axis=0)
    if capture.ndim != 2 or capture.shape[1] not in (1, 2):
        raise ObserverError("CABLE loopback returned an unexpected channel layout.")
    mono = np.mean(capture, axis=1, dtype=np.float64)
    analyzed = resample_poly(mono, 1, 3)
    reference = np.asarray(fixture.samples, dtype=np.float64)[:min(ANALYSIS_RATE, len(fixture.samples))]
    match: dict[str, Any] | None = None
    if len(reference) >= int(ANALYSIS_RATE * 0.25) and len(analyzed) >= len(reference):
        match = signal_match(analyzed, reference)
    now = clock()
    peak = float(np.max(np.abs(mono)))
    report = {
        "mode": "exact-pinned-cable-loopback-scalar-observation",
        "endpointId": endpoint_id,
        "endpointName": endpoint_name,
        "pinnedEndpointId": PINNED_CABLE_ENDPOINT_ID,
        "maxSeconds": max_seconds,
        "captureRate": SAMPLE_RATE,
        "analysisRate": ANALYSIS_RATE,
        "chunkCount": len(chunks),
        "sampleCount": int(capture.shape[0]),
        "channelCount": int(capture.shape[1]),
        "peakAbs": round(peak, 8),
        "clippedSampleCount": int(np.count_nonzero(np.abs(capture) >= 0.999)),
        "firstChunkOffsetMs": round((chunk_times[0] - started) * 1000, 2),
        "lastChunkOffsetMs": round((chunk_times[-1] - started) * 1000, 2),
        "elapsedMs": round((now - started) * 1000, 2),
        "fixtureCorrelation": match["correlation"] if match else None,
        "fixtureGain": match["gain"] if match else None,
        "fixtureOffsetSeconds": match["offset_seconds"] if match else None,
        "pcmRetained": False,
        "pcmPersisted": False,
        "physicalMicrophoneOpened": False,
        "exactCableLoopbackOpened": True,
        "defaultSpeakerLoopbackOpened": False,
        "recognitionVerified": False,
        "translationVerified": False,
        "interpretation": "Exact CABLE loopback statistics only; correlation and peak do not prove audible rendering or ASR acceptance.",
    }
    # Drop references to sample arrays before returning the report.
    del capture, mono, analyzed, chunks
    return report


def observe_exact_cable(endpoint_id: str, max_seconds: int, soundcard_module: Any,
                        fixture: Any, *, ready_file: Path | None = None,
                        on_ready: Callable[[dict[str, Any]], None] | None = None,
                        clock=time.monotonic) -> dict[str, Any]:
    """Open only the exact pinned CABLE loopback for a bounded in-memory sample."""
    validate_observer_request(endpoint_id, max_seconds)
    speakers = soundcard_module.all_speakers()
    microphones = soundcard_module.all_microphones(include_loopback=True)
    loopback = resolve_exact_loopback(endpoint_id, speakers, microphones)

    chunks: list[np.ndarray] = []
    chunk_times: list[float] = []
    started = clock()
    deadline = started + max_seconds
    max_frames = SAMPLE_RATE * max_seconds
    observed_frames = 0
    with loopback.recorder(SAMPLE_RATE, channels=2, blocksize=BLOCK_FRAMES) as recorder:
        # This signal is emitted only after the exact loopback recorder's
        # context manager entered successfully and before the first read.
        started = clock()
        ready = {
            "state": "recorder-entered",
            "endpointId": endpoint_id,
            "sampleRate": SAMPLE_RATE,
            "maxSeconds": max_seconds,
            "readyUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "pcmPersisted": False,
        }
        if ready_file is not None:
            if ready_file.exists():
                raise ObserverError("Refusing to overwrite a stale observer ready file.")
            ready_file.parent.mkdir(parents=True, exist_ok=True)
            temporary = ready_file.with_name(ready_file.name + ".tmp")
            temporary.write_text(json.dumps(ready) + "\n", encoding="utf-8")
            temporary.replace(ready_file)
        if on_ready is not None:
            on_ready(ready)
        deadline = started + max_seconds
        while observed_frames < max_frames and clock() < deadline:
            request_frames = min(BLOCK_FRAMES, max_frames - observed_frames)
            frames = np.asarray(recorder.record(request_frames), dtype=np.float32)
            if frames.ndim == 1:
                frames = frames[:, None]
            if frames.ndim != 2 or frames.shape[0] == 0 or frames.shape[1] not in (1, 2):
                raise ObserverError("CABLE loopback returned an empty or invalid audio block.")
            if frames.shape[0] > request_frames:
                frames = frames[:request_frames]
            chunks.append(frames)
            observed_frames += int(frames.shape[0])
            chunk_times.append(clock())
    return _scalar_report(chunks, endpoint_id=endpoint_id, endpoint_name=str(loopback.name),
                          max_seconds=max_seconds, started=started, chunk_times=chunk_times,
                          fixture=fixture, clock=clock)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--endpoint-id", required=True, help="Exact pinned CABLE Input endpoint GUID")
    parser.add_argument("--max-seconds", required=True, type=int, help="Capture bound, 1..10 seconds")
    parser.add_argument("--fixture", choices=("target",), default="target",
                        help="Use only the fixed synthetic target fixture as the correlation reference")
    parser.add_argument("--capture-exact-cable-loopback", action="store_true",
                        help="Required opt-in; otherwise endpoint recorder is never opened")
    parser.add_argument("--ready-file", type=Path,
                        help="Optional scalar signal written only after exact recorder context entry")
    parser.add_argument("--result-file", type=Path,
                        help="Optional path for scalar-only JSON; PCM is never written")
    args = parser.parse_args(argv)
    try:
        validate_observer_request(args.endpoint_id, args.max_seconds)
        if not args.capture_exact_cable_loopback:
            raise ObserverError("Pass --capture-exact-cable-loopback to opt in; no endpoint was opened.")
        soundcard = probe._soundcard()
        fixture = probe.load_fixture(args.fixture)
        report = observe_exact_cable(args.endpoint_id, args.max_seconds, soundcard, fixture,
                                     ready_file=args.ready_file)
    except Exception as error:
        parser.error(str(error))
    rendered = json.dumps(report, ensure_ascii=False, indent=2)
    print(rendered)
    if args.result_file:
        args.result_file.parent.mkdir(parents=True, exist_ok=True)
        args.result_file.write_text(rendered + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
