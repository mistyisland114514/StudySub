"""Offline validation tests; no audio devices or subprocesses are opened."""

from __future__ import annotations

import sys
import io
import itertools
from contextlib import nullcontext
import tempfile
import unittest
import wave
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import probe


class ProbeValidationTests(unittest.TestCase):
    def setUp(self) -> None:
        # The OS temp folder is outside the managed writable roots in some
        # sandboxes, so keep ephemeral fixtures beside this test and remove
        # them at teardown.
        self.temp = tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent)
        self.fixture_dir = Path(self.temp.name)
        self._write_wav("target.wav")
        self._write_wav("distractor.wav")

    def tearDown(self) -> None:
        self.temp.cleanup()

    def _write_wav(
        self,
        name: str,
        *,
        channels: int = 1,
        width: int = 2,
        rate: int = 16_000,
        frames: int = 160,
    ) -> None:
        with wave.open(str(self.fixture_dir / name), "wb") as wav:
            wav.setnchannels(channels)
            wav.setsampwidth(width)
            wav.setframerate(rate)
            wav.writeframes(b"\0" * frames * channels * width)

    def test_only_fixed_fixture_names_are_accepted(self) -> None:
        with self.assertRaises(probe.ProbeError):
            probe.load_fixture("private-lecture.wav", self.fixture_dir)
        with self.assertRaises(probe.ProbeError):
            probe.load_fixture("../target.wav", self.fixture_dir)

    def test_fixed_wav_is_loaded_as_pcm16(self) -> None:
        loaded = probe.load_fixture("target", self.fixture_dir)
        self.assertEqual(loaded.sample_rate, 16_000)
        self.assertEqual(loaded.samples.dtype.name, "float32")
        self.assertEqual(len(loaded.samples), 160)

    def test_rejects_missing_fixed_fixture(self) -> None:
        (self.fixture_dir / "distractor.wav").unlink()
        with self.assertRaisesRegex(probe.ProbeError, "missing"):
            probe.load_fixture("distractor", self.fixture_dir)

    def test_rejects_non_mono_pcm16_or_wrong_sample_rate(self) -> None:
        for kwargs in (
            {"channels": 2},
            {"width": 3},
            {"rate": 44_100},
        ):
            with self.subTest(kwargs=kwargs):
                self._write_wav("target.wav", **kwargs)
                with self.assertRaisesRegex(probe.ProbeError, "mono PCM16"):
                    probe.load_fixture("target", self.fixture_dir)
                self._write_wav("target.wav")

    def test_rejects_truncated_pcm(self) -> None:
        path = self.fixture_dir / "target.wav"
        path.write_bytes(path.read_bytes()[:-2])
        with self.assertRaisesRegex(probe.ProbeError, "truncated"):
            probe.load_fixture("target", self.fixture_dir)

    def test_rejects_overlong_fixture(self) -> None:
        self._write_wav("target.wav", frames=16_000 * 30 + 1)
        with self.assertRaisesRegex(probe.ProbeError, "1..30 seconds"):
            probe.load_fixture("target", self.fixture_dir)

    def test_route_requires_distinct_endpoints_default_target_and_cable(self) -> None:
        endpoints = [
            probe.Endpoint("target", "CABLE Input (VB-Audio Virtual Cable)"),
            probe.Endpoint("physical", "Speakers"),
        ]
        target, physical = probe.validate_route("target", "physical", "target", endpoints)
        self.assertEqual((target.id, physical.id), ("target", "physical"))
        for args in (
            ("target", "target", "target", endpoints),
            ("target", "physical", "physical", endpoints),
            ("missing", "physical", "target", endpoints),
            ("target", "missing", "target", endpoints),
        ):
            with self.subTest(args=args), self.assertRaises(probe.ProbeError):
                probe.validate_route(*args)

    def test_route_rejects_non_cable_target(self) -> None:
        endpoints = [probe.Endpoint("target", "USB Speakers"), probe.Endpoint("physical", "Speakers")]
        with self.assertRaisesRegex(probe.ProbeError, "VB-Audio or CABLE"):
            probe.validate_route("target", "physical", "target", endpoints)

    def test_retained_device_mode_requires_physical_default_explicitly(self) -> None:
        endpoints = [probe.Endpoint("cable", "CABLE Input"), probe.Endpoint("physical", "Speakers")]
        target, physical = probe.validate_route("cable", "physical", "physical", endpoints,
                                                retained_device_test=True)
        self.assertEqual((target.id, physical.id), ("cable", "physical"))
        with self.assertRaisesRegex(probe.ProbeError, "restored"):
            probe.validate_route("cable", "physical", "cable", endpoints, retained_device_test=True)
        with self.assertRaises(probe.ProbeError):
            probe.validate_route("cable", "physical", "physical", endpoints)

    def test_retained_control_plays_only_after_capture_stops(self) -> None:
        self._check_sequential_control(retained_device_test=True)

    def test_app_route_control_stops_capture_and_preserves_prior_result_file(self) -> None:
        self._check_sequential_control(caption_app_route_test=True)

    def test_app_route_cli_requires_capture_and_excludes_retained_mode(self) -> None:
        base = ["run", "--target-id", "cable", "--physical-id", "physical", "--test-caption-app-route"]
        with patch("sys.stderr", io.StringIO()):
            with self.assertRaises(SystemExit):
                probe.main(base)
            with self.assertRaises(SystemExit):
                probe.main(base + ["--capture-selected", "--test-retained-device"])

    def _check_sequential_control(self, **mode) -> None:
        import numpy as np
        events = []
        capture = SimpleNamespace(start=lambda: events.append("capture-start"),
                                  stop=lambda: events.append("capture-stop"),
                                  read=lambda: SimpleNamespace(samples=np.zeros((480, 2))))
        process = SimpleNamespace(pid=123, stdin=io.StringIO(), returncode=0,
                                  poll=lambda: 0, communicate=lambda **kwargs: (None, ""))
        speaker = SimpleNamespace(id="cable", player=lambda *args, **kwargs:
                                  nullcontext(SimpleNamespace(play=lambda samples: events.append("relay"))))
        endpoints = [probe.Endpoint("cable", "CABLE Input"), probe.Endpoint("physical", "Speakers")]
        def physical_control(*args, **kwargs):
            events.append("physical-control")
            return SimpleNamespace(returncode=0, stderr="")
        clock = itertools.count(0, 0.3)
        with patch.object(probe, "_soundcard", return_value=SimpleNamespace(get_speaker=lambda _: speaker)), \
             patch.object(probe, "_get_inventory", return_value=(endpoints, "physical")), \
             patch.object(probe, "load_fixture"), \
             patch.dict(sys.modules, {"studysub.audio.process_loopback": SimpleNamespace(ProcessLoopbackSource=lambda **kwargs: capture)}), \
             patch.object(probe.subprocess, "Popen", return_value=process) as start, \
             patch.object(probe.subprocess, "run", side_effect=physical_control) as control, \
             patch.object(probe.time, "monotonic", side_effect=lambda: next(clock)), \
             patch.object(probe.time, "sleep"), \
             patch.object(probe, "_write_json") as output, patch("builtins.print"):
            self.assertEqual(probe._run_capture_selected("cable", "physical", **mode), 0)
        self.assertEqual(start.call_count, 1)
        self.assertIn("target", start.call_args.args[0])
        self.assertIn("distractor", control.call_args.args[0])
        self.assertLess(events.index("capture-stop"), events.index("physical-control"))
        self.assertFalse(output.call_args.args[1]["captionDeviceRetentionVerified"])
        if mode.get("caption_app_route_test"):
            self.assertEqual(output.call_args.args[0].name, "caption-app-route-result.json")
            self.assertEqual(output.call_args.args[1]["mode"], "caption-app-route-test")

    def test_inventory_includes_only_playback_metadata_and_default_id(self) -> None:
        speakers = [SimpleNamespace(id="speaker-1", name="Speakers", channels=2)]
        default = SimpleNamespace(id="speaker-1")
        result = probe.inventory_payload(speakers, default)
        self.assertEqual(result, {
            "default_id": "speaker-1",
            "playback_devices": [{"id": "speaker-1", "name": "Speakers", "channels": 2}],
        })


if __name__ == "__main__":
    unittest.main()
