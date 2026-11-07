"""Capture audio rendered by one Windows application process tree."""

from __future__ import annotations

import ctypes
import os
from ctypes import wintypes
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np

from .base import AudioChunk, AudioDeviceInfo, AudioSource


@dataclass(frozen=True, slots=True)
class ProcessTarget:
    pid: int
    name: str


def _visible_process_targets() -> list[ProcessTarget]:
    if os.name != "nt":
        raise RuntimeError("按应用捕获目前仅支持 Windows 10 及更高版本。")

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user32.EnumWindows.argtypes = [callback_type, wintypes.LPARAM]
    user32.EnumWindows.restype = wintypes.BOOL
    user32.IsWindowVisible.argtypes = [wintypes.HWND]
    user32.IsWindowVisible.restype = wintypes.BOOL
    user32.GetWindowModuleFileNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, wintypes.UINT]
    user32.GetWindowModuleFileNameW.restype = wintypes.UINT
    user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowThreadProcessId.restype = wintypes.DWORD
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.QueryFullProcessImageNameW.argtypes = [
        wintypes.HANDLE,
        wintypes.DWORD,
        wintypes.LPWSTR,
        ctypes.POINTER(wintypes.DWORD),
    ]
    kernel32.QueryFullProcessImageNameW.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.CloseHandle.restype = wintypes.BOOL

    targets: dict[int, ProcessTarget] = {}

    def process_name(hwnd: int, pid: int) -> str:
        buffer = ctypes.create_unicode_buffer(32768)
        if user32.GetWindowModuleFileNameW(hwnd, buffer, len(buffer)):
            name = Path(buffer.value).name
        else:
            handle = kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
            if handle:
                try:
                    length = wintypes.DWORD(len(buffer))
                    if kernel32.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(length)):
                        name = Path(buffer.value).name
                    else:
                        name = f"应用 {pid}"
                finally:
                    kernel32.CloseHandle(handle)
            else:
                name = f"应用 {pid}"
        friendly_names = {
            "msedge.exe": "Microsoft Edge",
            "chrome.exe": "Google Chrome",
            "firefox.exe": "Mozilla Firefox",
        }
        return f"{friendly_names.get(name.casefold(), name)} · PID {pid}"

    def visit(hwnd: int, _lparam: int) -> bool:
        if not user32.IsWindowVisible(hwnd):
            return True
        pid = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value and pid.value not in targets:
            targets[pid.value] = ProcessTarget(pid.value, process_name(hwnd, pid.value))
        return True

    callback = callback_type(visit)
    if not user32.EnumWindows(callback, 0):
        raise ctypes.WinError(ctypes.get_last_error())
    return sorted(targets.values(), key=lambda target: target.name.casefold())


class ProcessLoopbackSource(AudioSource):
    """WASAPI process-loopback source backed by the pinned ProcTap API."""

    sample_rate = 48_000
    channels = 2

    def __init__(self, device_id: str | None = None, sample_rate: int = 48_000, **_: Any) -> None:
        if sample_rate != self.sample_rate:
            raise ValueError("Process loopback currently uses a fixed 48000 Hz sample rate.")
        try:
            self.process_id = int(device_id) if device_id is not None else None
        except (TypeError, ValueError) as exc:
            raise ValueError("A valid application process must be selected.") from exc
        if self.process_id is not None and self.process_id <= 0:
            raise ValueError("A valid application process must be selected.")
        self.device_id = str(self.process_id) if self.process_id is not None else ""
        self._capture: Any | None = None

    @classmethod
    def list_devices(cls) -> list[AudioDeviceInfo]:
        return [
            AudioDeviceInfo(str(target.pid), target.name, cls.channels, True)
            for target in _visible_process_targets()
        ]

    def start(self) -> None:
        if self._capture is not None:
            return
        if self.process_id is None:
            raise ValueError("A valid application process must be selected.")
        if os.name != "nt":
            raise RuntimeError("按应用捕获目前仅支持 Windows。")
        try:
            from proctap import ProcessAudioCapture
        except ImportError as exc:
            raise RuntimeError("缺少按应用捕获组件；请安装桌面版的 process-audio 依赖。") from exc

        capture = ProcessAudioCapture(pid=self.process_id)
        try:
            capture.start()
            # The pinned high-level wrapper does not expose this safeguard.
            native = getattr(getattr(capture, "_backend", None), "_native", None)
            is_specific = getattr(native, "is_process_specific", None)
            if is_specific is None or not is_specific():
                detail = ""
                get_last_error = getattr(native, "get_last_error", None)
                if get_last_error is not None:
                    detail = get_last_error()
                suffix = f"（{detail}）" if detail else ""
                raise RuntimeError(f"Windows 未能隔离所选应用的音频，已停止启动{suffix}")
        except Exception:
            capture.close()
            raise
        self._capture = capture

    def read(self, frame_count: int | None = None) -> AudioChunk:
        if self._capture is None:
            raise RuntimeError("Audio source is not started.")
        if frame_count is not None and (
            not isinstance(frame_count, int) or isinstance(frame_count, bool) or frame_count <= 0
        ):
            raise ValueError("frame_count must be a positive integer.")
        raw = self._capture.read(timeout=0.25)
        if raw:
            if len(raw) % (self.channels * 4):
                raise RuntimeError("Process audio returned an incomplete float32 audio frame.")
            samples = np.frombuffer(raw, dtype="<f4").reshape(-1, self.channels)
        else:
            samples = np.zeros((self.sample_rate // 4, self.channels), dtype=np.float32)
        return AudioChunk(samples, self.sample_rate, self.device_id)

    def stop(self) -> None:
        capture, self._capture = self._capture, None
        if capture is not None:
            capture.close()
