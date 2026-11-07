"""Offline lifecycle tests for browser-to-caption relay; no audio or browser opened."""
import itertools
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import browser_isolation as runner


class BrowserRelayTests(unittest.TestCase):
    def run_relay(self, fail=False):
        events = []
        class Output:
            def __enter__(self): return self
            def __exit__(self, *args): events.append("relay-close")
            def play(self, samples):
                events.append("relay-write")
                if fail: raise RuntimeError("synthetic relay failure")
        capture = SimpleNamespace(start=lambda: events.append("capture-start"),
            stop=lambda: events.append("capture-stop"),
            read=lambda: SimpleNamespace(sample_rate=48000, samples=np.ones((4800, 2))))
        class Owned:
            pid = 123
            profile = Path("owned-test")
            process = SimpleNamespace(poll=lambda: 0)
            def __init__(self, *args): pass
            def close(self): events.append("owned-close")
        class Control:
            returncode = 0
            def __init__(self, *args, **kwargs): events.append("control-start")
            def wait(self, **kwargs): return 0
            def poll(self): return 0
            def communicate(self, **kwargs): return None, ""
        def server(audio, gate):
            return SimpleNamespace(serve_forever=gate, shutdown=lambda: events.append("server-stop"),
                server_close=lambda: None), "http://127.0.0.1:1234/test/browser-fixture.html"
        fixture = SimpleNamespace(path=Path("fixed.wav"), samples=np.ones(100), duration_seconds=.01)
        devices = [runner.probe.Endpoint("physical", "Speakers"), runner.probe.Endpoint("cable", "CABLE Input")]
        clock = itertools.count(0, .7)
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as temporary, \
             patch.object(sys, "argv", ["relay", "--physical-id", "physical", "--relay-id", "cable"]), \
             patch.object(runner.probe, "BUILD_DIR", Path(temporary)), \
             patch.object(runner.probe, "_soundcard", return_value=SimpleNamespace(get_speaker=lambda _:
                 SimpleNamespace(id="cable", player=lambda *a, **k: Output()))), \
             patch.object(runner.probe, "_get_inventory", return_value=(devices, "physical")), \
             patch.object(runner.probe, "load_fixture", return_value=fixture), \
             patch.object(runner.browser_fixture, "read_audio", return_value=b"fixed"), \
             patch.object(runner.browser_fixture, "make_server", side_effect=server), \
             patch.object(runner, "OwnedEdge", Owned), \
             patch.dict(sys.modules, {"studysub.audio.process_loopback": SimpleNamespace(ProcessLoopbackSource=lambda **k: capture)}), \
             patch.object(runner.subprocess, "Popen", Control), \
             patch.object(runner.time, "monotonic", side_effect=lambda: next(clock)), \
             patch.object(runner, "signal_match", side_effect=[{"correlation": .99, "gain": 1}, {"correlation": .01, "gain": .01}]), \
             patch("builtins.print"):
            status = runner.main()
            result = json.loads((Path(temporary) / "browser-relay-result.json").read_text(encoding="utf-8"))
            self.assertFalse((Path(temporary) / "browser-isolation-result.json").exists())
        return status, result, events

    def test_control_waits_until_capture_and_relay_are_closed(self):
        status, result, events = self.run_relay()
        self.assertEqual(status, 0)
        self.assertLess(events.index("capture-stop"), events.index("control-start"))
        self.assertLess(events.index("relay-close"), events.index("control-start"))
        self.assertGreater(result["routedFrames"], 0)
        self.assertFalse(result["recognitionVerified"])
        self.assertFalse(result["translationVerified"])

    def test_relay_failure_stops_capture_and_owned_browser_without_control(self):
        status, result, events = self.run_relay(fail=True)
        self.assertEqual(status, 1)
        self.assertIn("synthetic relay failure", result["error"])
        self.assertIn("capture-stop", events)
        self.assertIn("relay-close", events)
        self.assertIn("owned-close", events)
        self.assertNotIn("control-start", events)


if __name__ == "__main__": unittest.main()
