"""Per-frame transport diagnostics. Stores byte counts and phases, never PCM."""
from __future__ import annotations

from datetime import datetime, timezone
import time


def _utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def _safe_error(error: Exception) -> tuple[str, int | None, str]:
    host_error = getattr(error, "host_error", None)
    if isinstance(host_error, dict):
        phase = host_error.get("phase")
        description = "Native Host reported a pipe-write failure." if isinstance(phase, str) else "Native Host reported a protocol error."
        return str(host_error.get("exceptionType") or type(error).__name__), host_error.get("hresult"), description
    error_type = type(error).__name__
    hresult = getattr(error, "hresult", None)
    if not isinstance(hresult, int):
        hresult = getattr(error, "winerror", None)
    if isinstance(error, BrokenPipeError):
        description = "Host stdin pipe closed during frame submission."
    elif isinstance(error, OSError):
        description = "Operating-system I/O failed during frame submission."
    else:
        description = "Frame transport failed during " + error_type + "."
    return error_type, hresult if isinstance(hresult, int) else None, description


class SessionTransportDiagnostics:
    def __init__(self) -> None:
        now = _utc_now()
        self._started_monotonic = time.monotonic()
        self.data: dict = {
            "status": "in-progress",
            "phase": "preparing-fixture",
            "startedAtUtc": now,
            "finishedAtUtc": None,
            "lastRequestId": None,
            "framesPrepared": 0,
            "framesSubmittedToHostStdin": 0,
            "framesAcknowledgedAfterHostWrite": 0,
            "bytesPrepared": 0,
            "bytesSubmittedToHostStdin": 0,
            "bytesAcknowledgedAfterHostWrite": 0,
            "peakFrameBytes": 0,
            "frames": [],
        }

    def prepare(self, request_id: int, frame_bytes: int) -> dict:
        now = _utc_now()
        frame = {
            "requestId": request_id,
            "phase": "prepared",
            "bytes": frame_bytes,
            "submissionAttempted": False,
            "submittedToHostStdin": False,
            "acknowledgementReceived": False,
            "acknowledgedAfterHostWrite": False,
            "stageTimesUtc": {"prepared": now},
        }
        self.data["frames"].append(frame)
        self.data["phase"] = "prepared"
        self.data["lastRequestId"] = request_id
        self.data["framesPrepared"] += 1
        self.data["bytesPrepared"] += frame_bytes
        self.data["peakFrameBytes"] = max(self.data["peakFrameBytes"], frame_bytes)
        return frame

    def set_phase(self, frame: dict, phase: str) -> None:
        now = _utc_now()
        frame["phase"] = phase
        frame["stageTimesUtc"][phase] = now
        self.data["phase"] = phase

    def submission_started(self, frame: dict) -> None:
        frame["submissionAttempted"] = True
        self.set_phase(frame, "writing-host-stdin")

    def submitted(self, frame: dict) -> None:
        now = _utc_now()
        frame["submittedToHostStdin"] = True
        frame["phase"] = "submitted-to-host-stdin"
        frame["stageTimesUtc"][frame["phase"]] = now
        self.data["phase"] = frame["phase"]
        self.data["framesSubmittedToHostStdin"] += 1
        self.data["bytesSubmittedToHostStdin"] += frame["bytes"]

    def acknowledgement_wait_started(self, frame: dict) -> None:
        self.set_phase(frame, "awaiting-host-ack")

    def acknowledgement_received(self, frame: dict) -> None:
        frame["acknowledgementReceived"] = True
        self.set_phase(frame, "host-ack-received")

    def acknowledged(self, frame: dict) -> None:
        if not frame["submittedToHostStdin"] or not frame["acknowledgementReceived"]:
            raise RuntimeError("Cannot count an ACK before a completed Host stdin write and ACK message.")
        frame["acknowledgedAfterHostWrite"] = True
        self.set_phase(frame, "acknowledged-after-host-write")
        self.data["framesAcknowledgedAfterHostWrite"] += 1
        self.data["bytesAcknowledgedAfterHostWrite"] += frame["bytes"]

    def complete(self) -> None:
        self.data["status"] = "complete"
        self.data["phase"] = "complete"
        self.data["finishedAtUtc"] = _utc_now()
        self.data["elapsedMs"] = round((time.monotonic() - self._started_monotonic) * 1000, 3)
        self.data["allFramesAcknowledgedAfterHostWrite"] = (
            self.data["framesAcknowledgedAfterHostWrite"] == self.data["framesPrepared"]
        )

    def fail(self, phase: str, error: Exception) -> None:
        error_type, hresult, description = _safe_error(error)
        self.data["status"] = "failed"
        self.data["phase"] = phase
        self.data["finishedAtUtc"] = _utc_now()
        self.data["elapsedMs"] = round((time.monotonic() - self._started_monotonic) * 1000, 3)
        self.data["errorType"] = error_type
        self.data["errorHresult"] = hresult
        self.data["errorDescription"] = description
        self.data["allFramesAcknowledgedAfterHostWrite"] = False
        host_error = getattr(error, "host_error", None)
        if isinstance(host_error, dict):
            self.data["hostError"] = {
                key: host_error[key]
                for key in ("phase", "exceptionType", "hresult")
                if key in host_error
            }
        if self.data["frames"]:
            frame = self.data["frames"][-1]
            frame["phase"] = phase
            frame["stageTimesUtc"][phase] = self.data["finishedAtUtc"]
            frame["errorType"] = error_type
            frame["errorHresult"] = hresult
            if isinstance(host_error, dict):
                frame["hostError"] = self.data.get("hostError")
