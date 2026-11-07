"""Fake-child lifecycle checks for the bounded cable observer supervisor."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cable_loopback_observer import PINNED_CABLE_ENDPOINT_ID
from cable_observer_supervisor import CableObserverProcess


class FakeClock:
    def __init__(self):
        self.now = 0.0
    def __call__(self):
        return self.now
    def sleep(self, duration):
        self.now += duration


class FakeProcess:
    def __init__(self, *, result=0, never_exit=False, stderr=None):
        self.pid = 8421
        self.returncode = None if never_exit else result
        self.never_exit = never_exit
        self.stderr = stderr
        self.terminated = False
        self.killed = False
    def poll(self):
        return self.returncode
    def wait(self, timeout=None):
        if self.returncode is not None:
            return self.returncode
        if self.never_exit:
            raise subprocess.TimeoutExpired("fake observer", timeout)
        self.returncode = 0
        return self.returncode
    def terminate(self):
        self.terminated = True
        self.returncode = 1
    def kill(self):
        self.killed = True
        self.returncode = -9


class CableObserverSupervisorTests(unittest.TestCase):
    def test_ready_and_scalar_result_are_validated(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd() / "build" / "audio-routing") as temporary:
            root = Path(temporary)
            evidence = root / "evidence"
            fake_process = FakeProcess()
            def factory(command, **kwargs):
                ready_path = Path(command[command.index("--ready-file") + 1])
                result_path = Path(command[command.index("--result-file") + 1])
                self.assertIn(PINNED_CABLE_ENDPOINT_ID, command)
                ready_path.write_text(json.dumps({"state": "recorder-entered",
                    "endpointId": PINNED_CABLE_ENDPOINT_ID, "pcmPersisted": False}), encoding="utf-8")
                result_path.write_text(json.dumps({"endpointId": PINNED_CABLE_ENDPOINT_ID,
                    "pcmPersisted": False, "physicalMicrophoneOpened": False,
                    "defaultSpeakerLoopbackOpened": False, "sampleCount": 100}), encoding="utf-8")
                return fake_process
            supervisor = CableObserverProcess(root, evidence, process_factory=factory)
            self.assertEqual(supervisor.start(), 8421)
            self.assertEqual(supervisor.wait_ready(), {"state": "recorder-entered",
                "endpointId": PINNED_CABLE_ENDPOINT_ID, "pcmPersisted": False})
            report = supervisor.finish()
            self.assertEqual(report["sampleCount"], 100)
            self.assertEqual(supervisor.close()["state"], "exited-normally")

    def test_ready_timeout_terminates_only_owned_fake_child(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd() / "build" / "audio-routing") as temporary:
            clock = FakeClock()
            process = FakeProcess(never_exit=True)
            supervisor = CableObserverProcess(Path(temporary), Path(temporary) / "evidence",
                process_factory=lambda *_a, **_k: process, clock=clock, sleep=clock.sleep)
            supervisor.start()
            with self.assertRaisesRegex(TimeoutError, "recorder"):
                supervisor.wait_ready(timeout_seconds=0.15)
            cleanup = supervisor.close()
            self.assertEqual(cleanup["state"], "terminated-owned-observer")
            self.assertTrue(process.terminated)
            self.assertFalse(process.killed)

    def test_total_process_timeout_is_not_reported_as_success(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd() / "build" / "audio-routing") as temporary:
            process = FakeProcess(never_exit=True)
            supervisor = CableObserverProcess(Path(temporary), Path(temporary) / "evidence",
                process_factory=lambda *_a, **_k: process)
            supervisor.start()
            with self.assertRaisesRegex(TimeoutError, "20-second process bound"):
                supervisor.finish()
            self.assertTrue(process.terminated)
            self.assertEqual(supervisor.cleanup["state"], "terminated-owned-observer")


if __name__ == "__main__":
    unittest.main()
