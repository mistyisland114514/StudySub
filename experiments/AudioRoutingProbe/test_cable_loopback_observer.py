"""Offline exact-CABLE observer validation; fake recorder only, no device access."""
from __future__ import annotations

import sys
from pathlib import Path
from types import SimpleNamespace
import json
import tempfile
import unittest
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import cable_loopback_observer as observer


class FakeRecorder:
    def __init__(self, samples: np.ndarray):
        self.samples = samples
        self.cursor = 0
        self.requests: list[int] = []
        self.entered = False

    def __enter__(self):
        self.entered = True
        return self

    def __exit__(self, *_):
        return False

    def record(self, frames: int) -> np.ndarray:
        self.requests.append(frames)
        end = min(len(self.samples), self.cursor + frames)
        block = self.samples[self.cursor:end]
        self.cursor = end
        if len(block) == 0:
            return np.zeros((frames, 2), dtype=np.float32)
        if len(block) < frames:
            block = np.pad(block, ((0, frames - len(block)), (0, 0)))
        return block


class CableLoopbackObserverTests(unittest.TestCase):
    def setUp(self):
        self.endpoint_id = observer.PINNED_CABLE_ENDPOINT_ID
        self.speaker = SimpleNamespace(id=self.endpoint_id, name="CABLE Input (VB-Audio Virtual Cable)")
        reference = np.sin(2 * np.pi * 440 * np.arange(16_000) / 16_000).astype(np.float32) * 0.4
        self.samples = np.repeat(reference, 3)[:, None].repeat(2, axis=1)
        self.recorder = FakeRecorder(self.samples)
        self.loopback = SimpleNamespace(id=self.endpoint_id,
            name="CABLE Input (VB-Audio Virtual Cable) loopback", isloopback=True,
            recorder=self.make_recorder)
        self.physical = SimpleNamespace(id="physical", name="Microphone array", isloopback=False,
            recorder=lambda *_a, **_kw: self.fail("physical microphone recorder must never open"))
        self.soundcard = SimpleNamespace(all_speakers=lambda: [self.speaker],
            all_microphones=lambda **kwargs: [self.physical, self.loopback])
        self.fixture = SimpleNamespace(samples=reference)

    def make_recorder(self, sample_rate: int, *, channels: int, blocksize: int):
        self.assertEqual(sample_rate, observer.SAMPLE_RATE)
        self.assertEqual(channels, 2)
        self.assertEqual(blocksize, observer.BLOCK_FRAMES)
        return self.recorder

    def test_wrong_or_unknown_endpoint_rejected_before_recorder_open(self):
        wrong_ids = ("physical", "{0.0.0.00000000}.{e736aff8-2dfd-449d-8250-6fc98419652e}", "unknown")
        for wrong_id in wrong_ids:
            with self.subTest(endpoint=wrong_id), self.assertRaises(observer.ObserverError):
                observer.observe_exact_cable(wrong_id, 1, self.soundcard, self.fixture)
        self.assertEqual(self.recorder.requests, [])

    def test_rejects_missing_or_nonloopback_exact_match_before_open(self):
        self.loopback.isloopback = False
        with self.assertRaisesRegex(observer.ObserverError, "loopback"):
            observer.observe_exact_cable(self.endpoint_id, 1, self.soundcard, self.fixture)
        self.assertEqual(self.recorder.requests, [])

    def test_bounds_capture_and_returns_scalars_only(self):
        times = iter((0.0, 0.01, 0.02, 0.03, 0.04))
        report = observer.observe_exact_cable(self.endpoint_id, 1, self.soundcard, self.fixture,
                                             clock=lambda: next(times, 0.05))
        self.assertLessEqual(report["sampleCount"], observer.SAMPLE_RATE)
        self.assertTrue(self.recorder.requests)
        self.assertLessEqual(sum(self.recorder.requests), observer.SAMPLE_RATE)
        self.assertTrue(all(0 < count <= observer.BLOCK_FRAMES for count in self.recorder.requests))
        self.assertTrue(report["pcmRetained"] is False and report["pcmPersisted"] is False)
        self.assertFalse(report["physicalMicrophoneOpened"])
        self.assertTrue(report["exactCableLoopbackOpened"])
        self.assertFalse(report["defaultSpeakerLoopbackOpened"])
        self.assertIn("fixtureCorrelation", report)
        self.assertGreater(report["fixtureCorrelation"], 0.95)
        self.assertAlmostEqual(report["peakAbs"], 0.4, places=3)
        self.assertNotIn("samples", report)

    def test_ready_file_and_callback_only_follow_successful_context_entry(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd() / "build" / "audio-routing") as temporary:
            ready_path = Path(temporary) / "ready.json"
            callback_events = []
            report = observer.observe_exact_cable(
                self.endpoint_id, 1, self.soundcard, self.fixture,
                ready_file=ready_path,
                on_ready=lambda ready: callback_events.append((self.recorder.entered, ready["state"])))
            ready = json.loads(ready_path.read_text(encoding="utf-8"))
            self.assertTrue(self.recorder.entered)
            self.assertEqual(callback_events, [(True, "recorder-entered")])
            self.assertEqual(ready["state"], "recorder-entered")
            self.assertFalse(ready["pcmPersisted"])
            self.assertIn("sampleCount", report)

    def test_failed_recorder_enter_does_not_emit_ready_signal(self):
        class FailedRecorder:
            def __enter__(self):
                raise RuntimeError("synthetic open failure")
            def __exit__(self, *_):
                return False
        self.loopback.recorder = lambda *args, **kwargs: FailedRecorder()
        with tempfile.TemporaryDirectory(dir=Path.cwd() / "build" / "audio-routing") as temporary:
            ready_path = Path(temporary) / "ready.json"
            callback_events = []
            with self.assertRaisesRegex(RuntimeError, "synthetic open failure"):
                observer.observe_exact_cable(self.endpoint_id, 1, self.soundcard, self.fixture,
                                             ready_file=ready_path,
                                             on_ready=lambda ready: callback_events.append(ready))
            self.assertFalse(ready_path.exists())
            self.assertEqual(callback_events, [])

    def test_request_limit_and_exact_inventory_name_are_required(self):
        for seconds in (0, observer.MAX_SECONDS + 1):
            with self.subTest(seconds=seconds), self.assertRaises(observer.ObserverError):
                observer.validate_observer_request(self.endpoint_id, seconds)
        self.speaker.name = "USB Speakers"
        with self.assertRaisesRegex(observer.ObserverError, "VB-Audio/CABLE"):
            observer.resolve_exact_loopback(self.endpoint_id, [self.speaker], [self.loopback])

    def test_cli_without_opt_in_and_wrong_id_never_import_or_open_audio_api(self):
        with patch.object(observer.probe, "_soundcard") as soundcard, patch("sys.stderr"):
            with self.assertRaises(SystemExit):
                observer.main(["--endpoint-id", self.endpoint_id, "--max-seconds", "5"])
            with self.assertRaises(SystemExit):
                observer.main(["--endpoint-id", "unknown", "--max-seconds", "5",
                               "--capture-exact-cable-loopback"])
        soundcard.assert_not_called()


if __name__ == "__main__":
    unittest.main()
