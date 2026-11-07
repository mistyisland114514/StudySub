"""Launch an owned Edge profile; never attach to a user browser PID."""
from __future__ import annotations

import ctypes
import os
import subprocess
import tempfile
from pathlib import Path
from urllib.parse import urlsplit


def edge_path() -> Path:
    for env in ("ProgramFiles(x86)", "ProgramFiles"):
        base = os.environ.get(env)
        if base:
            path = Path(base) / "Microsoft/Edge/Application/msedge.exe"
            if path.is_file():
                return path.resolve()
    raise RuntimeError("Installed Microsoft Edge was not found")


def browser_args(executable: Path, profile: Path, url: str, *, synthetic_autoplay: bool = False) -> list[str]:
    parsed = urlsplit(url)
    if parsed.scheme != "http" or parsed.hostname != "127.0.0.1" or not parsed.port or parsed.username or parsed.password:
        raise ValueError("Only the owned loopback HTTP fixture may be opened")
    if not parsed.path.endswith("/browser-fixture.html") or parsed.query or parsed.fragment:
        raise ValueError("Expected the fixed synthetic fixture page")
    if executable.name.casefold() != "msedge.exe" or not executable.is_absolute() or not profile.is_absolute():
        raise ValueError("Expected absolute Edge and fresh test-profile paths")
    args = [str(executable), f"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check"]
    if synthetic_autoplay:
        args.append("--autoplay-policy=no-user-gesture-required")
    return [*args, "--new-window", url]


class OwnedEdge:
    def __init__(self, build: Path, url: str, *, synthetic_autoplay: bool = False):
        if os.name != "nt":
            raise RuntimeError("This owned-browser experiment requires Windows")
        self.process: subprocess.Popen | None = None
        self.job = None
        self.profile: Path | None = None
        self.args: list[str] = []
        self.kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        self.kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p]
        self.kernel.CreateJobObjectW.restype = ctypes.c_void_p
        self.kernel.SetInformationJobObject.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_uint32]
        self.kernel.SetInformationJobObject.restype = ctypes.c_int
        self.kernel.AssignProcessToJobObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
        self.kernel.AssignProcessToJobObject.restype = ctypes.c_int
        self.kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        self.kernel.CloseHandle.restype = ctypes.c_int

        class Basic(ctypes.Structure):
            _fields_ = [("process_time", ctypes.c_int64), ("job_time", ctypes.c_int64),
                        ("flags", ctypes.c_uint32), ("min_working", ctypes.c_size_t),
                        ("max_working", ctypes.c_size_t), ("active_limit", ctypes.c_uint32),
                        ("affinity", ctypes.c_size_t), ("priority", ctypes.c_uint32),
                        ("scheduling", ctypes.c_uint32)]

        class Limits(ctypes.Structure):
            _fields_ = [("basic", Basic), ("io_counters", ctypes.c_uint64 * 6),
                        ("process_memory", ctypes.c_size_t), ("job_memory", ctypes.c_size_t),
                        ("peak_process_memory", ctypes.c_size_t), ("peak_job_memory", ctypes.c_size_t)]

        try:
            executable = edge_path()
            build.mkdir(parents=True, exist_ok=True)
            self.profile = Path(tempfile.mkdtemp(prefix="edge-owned-", dir=build)).resolve()
            self.args = browser_args(executable, self.profile, url, synthetic_autoplay=synthetic_autoplay)
            self.job = self.kernel.CreateJobObjectW(None, None)
            if not self.job:
                raise ctypes.WinError(ctypes.get_last_error())
            limits = Limits()
            limits.basic.flags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if not self.kernel.SetInformationJobObject(self.job, 9, ctypes.byref(limits), ctypes.sizeof(limits)):
                raise ctypes.WinError(ctypes.get_last_error())
            startup = subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow = 1  # SW_SHOWNORMAL: this is a user-visible test window.
            self.process = subprocess.Popen(self.args, startupinfo=startup,
                                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            if not self.kernel.AssignProcessToJobObject(self.job, int(self.process._handle)):
                error = ctypes.get_last_error()
                # Only the exact process created above is eligible for cleanup.
                if self.process.poll() is None:
                    subprocess.run(["taskkill.exe", "/PID", str(self.process.pid), "/T", "/F"],
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=10)
                raise ctypes.WinError(error)
        except BaseException:
            self.close()
            raise

    @property
    def pid(self) -> int:
        if self.process is None or self.process.poll() is not None:
            raise RuntimeError("Owned Edge root exited; refusing capture")
        return self.process.pid

    def close(self) -> None:
        if self.job:
            self.kernel.CloseHandle(self.job)
            self.job = None
        if self.process is not None:
            try:
                self.process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                # No broad process-name termination or profile deletion.
                self.process.terminate()
                self.process.wait(timeout=5)
