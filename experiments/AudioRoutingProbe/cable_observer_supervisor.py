"""Own and bound the optional exact-CABLE observer child process."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import time
from typing import Any, Callable

from cable_loopback_observer import PINNED_CABLE_ENDPOINT_ID


class CableObserverProcess:
    def __init__(self, root: Path, evidence_dir: Path, *, max_seconds: int = 10,
                 process_factory: Callable[..., Any] = subprocess.Popen,
                 clock: Callable[[], float] = time.monotonic,
                 sleep: Callable[[float], None] = time.sleep):
        self.root = root.resolve()
        self.evidence_dir = evidence_dir.resolve()
        self.max_seconds = max_seconds
        self.process_factory = process_factory
        self.clock = clock
        self.sleep = sleep
        self.ready_file = self.evidence_dir / "cable-observer-ready.json"
        self.result_file = self.evidence_dir / "cable-observer-result.json"
        self.started_at: float | None = None
        self.process: Any | None = None
        self.ready: dict[str, Any] | None = None
        self.report: dict[str, Any] | None = None
        self.cleanup: dict[str, Any] = {"state": "not-started", "forced": False}

    def start(self) -> int:
        if self.process is not None:
            raise RuntimeError("CABLE observer child already started")
        if self.ready_file.exists() or self.result_file.exists():
            raise RuntimeError("Refusing to reuse stale CABLE observer evidence files")
        self.evidence_dir.mkdir(parents=True, exist_ok=True)
        script = self.root / "experiments" / "AudioRoutingProbe" / "cable_loopback_observer.py"
        command = [sys.executable, str(script), "--endpoint-id", PINNED_CABLE_ENDPOINT_ID,
                   "--max-seconds", str(self.max_seconds), "--fixture", "target",
                   "--capture-exact-cable-loopback", "--ready-file", str(self.ready_file),
                   "--result-file", str(self.result_file)]
        self.started_at = self.clock()
        self.process = self.process_factory(command, cwd=str(self.root), stdout=subprocess.DEVNULL,
                                            stderr=subprocess.PIPE, text=True)
        return int(self.process.pid)

    def wait_ready(self, timeout_seconds: float = 8.0) -> dict[str, Any]:
        if self.process is None or self.started_at is None:
            raise RuntimeError("CABLE observer has not started")
        deadline = min(self.started_at + 20.0, self.clock() + timeout_seconds)
        while self.clock() < deadline:
            if self.ready_file.is_file():
                ready = json.loads(self.ready_file.read_text(encoding="utf-8"))
                if (ready.get("state") != "recorder-entered"
                        or ready.get("endpointId", "").casefold() != PINNED_CABLE_ENDPOINT_ID.casefold()
                        or ready.get("pcmPersisted") is not False):
                    raise RuntimeError("CABLE observer emitted an invalid ready signal")
                self.ready = ready
                return ready
            code = self.process.poll()
            if code is not None:
                detail = self._stderr_tail()
                raise RuntimeError(f"CABLE observer exited before recorder ready (exit={code}): {detail}")
            self.sleep(0.05)
        raise TimeoutError("CABLE observer did not enter its exact loopback recorder within the ready deadline")

    def finish(self) -> dict[str, Any]:
        if self.process is None or self.started_at is None:
            raise RuntimeError("CABLE observer has not started")
        remaining = max(0.0, self.started_at + 20.0 - self.clock())
        try:
            code = self.process.wait(timeout=remaining)
        except subprocess.TimeoutExpired as error:
            self.close()
            raise TimeoutError("CABLE observer exceeded its 20-second process bound") from error
        if code != 0:
            raise RuntimeError(f"CABLE observer failed (exit={code}): {self._stderr_tail()}")
        if not self.result_file.is_file():
            raise RuntimeError("CABLE observer exited successfully without scalar result JSON")
        report = json.loads(self.result_file.read_text(encoding="utf-8"))
        if (report.get("endpointId", "").casefold() != PINNED_CABLE_ENDPOINT_ID.casefold()
                or report.get("pcmPersisted") is not False
                or report.get("physicalMicrophoneOpened") is not False
                or report.get("defaultSpeakerLoopbackOpened") is not False):
            raise RuntimeError("CABLE observer scalar result failed its endpoint/privacy checks")
        self.report = report
        self.cleanup = {"state": "exited-normally", "exitCode": code, "forced": False}
        return report

    def close(self) -> dict[str, Any]:
        """Bounded cleanup of only the child created by this object."""
        process = self.process
        if process is None:
            return self.cleanup
        if process.poll() is None:
            try:
                process.terminate()
            except OSError as error:
                if process.poll() is not None:
                    self.cleanup = {"state": "exited-during-owned-cleanup", "exitCode": process.returncode,
                                    "forced": False, "cleanupError": type(error).__name__}
                    return self.cleanup
                self.cleanup = {"state": "cleanup-incomplete", "forced": False,
                                "cleanupError": type(error).__name__}
                return self.cleanup
            try:
                process.wait(timeout=2.0)
                self.cleanup = {"state": "terminated-owned-observer", "forced": False}
            except subprocess.TimeoutExpired:
                try:
                    process.kill()
                except OSError as error:
                    if process.poll() is not None:
                        self.cleanup = {"state": "exited-during-owned-cleanup", "exitCode": process.returncode,
                                        "forced": False, "cleanupError": type(error).__name__}
                        return self.cleanup
                    self.cleanup = {"state": "cleanup-incomplete", "forced": True,
                                    "cleanupError": type(error).__name__}
                    return self.cleanup
                try:
                    process.wait(timeout=2.0)
                    self.cleanup = {"state": "killed-owned-observer", "forced": True}
                except subprocess.TimeoutExpired:
                    self.cleanup = {"state": "cleanup-incomplete", "forced": True}
        elif self.cleanup.get("state") == "not-started":
            self.cleanup = {"state": "already-exited", "exitCode": process.returncode, "forced": False}
        if process.poll() is not None:
            stream = getattr(process, "stderr", None)
            if stream is not None and not getattr(stream, "closed", False):
                try:
                    stream.close()
                except Exception:
                    pass
        return self.cleanup

    def _stderr_tail(self) -> str:
        stream = getattr(self.process, "stderr", None)
        if stream is None or getattr(stream, "closed", False):
            return ""
        try:
            return (stream.read() or "")[-1200:]
        except Exception:
            return "stderr-unavailable"
