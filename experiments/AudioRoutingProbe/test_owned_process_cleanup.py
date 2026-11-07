"""No-audio checks for exact-owned process cleanup in the native harness."""
from __future__ import annotations

import ast
import ctypes
import os
from pathlib import Path
import subprocess
import sys
import time


if os.name != "nt":
    raise SystemExit("This focused process cleanup probe requires Windows.")

source_path = Path(__file__).with_name("extension_native_acceptance.py")
tree = ast.parse(source_path.read_text(encoding="utf-8"))
function = next(node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "owned_process_state")
namespace = {"os": os}
module = ast.Module(body=[function], type_ignores=[])
exec(compile(module, str(source_path), "exec"), namespace)
owned_process_state = namespace["owned_process_state"]


class FILETIME(ctypes.Structure):
    _fields_ = [("low", ctypes.c_uint32), ("high", ctypes.c_uint32)]


kernel = ctypes.WinDLL("kernel32", use_last_error=True)
kernel.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
kernel.OpenProcess.restype = ctypes.c_void_p
kernel.GetProcessTimes.argtypes = [ctypes.c_void_p, ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME), ctypes.POINTER(FILETIME)]
kernel.CloseHandle.argtypes = [ctypes.c_void_p]


def identity_for(process: subprocess.Popen[bytes]) -> dict[str, int]:
    handle = kernel.OpenProcess(0x00100000 | 0x00001000, False, process.pid)
    if not handle:
        raise OSError(ctypes.get_last_error(), "OpenProcess for test child failed")
    try:
        created, exited, kernel_time, user_time = FILETIME(), FILETIME(), FILETIME(), FILETIME()
        if not kernel.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kernel_time), ctypes.byref(user_time)):
            raise OSError(ctypes.get_last_error(), "GetProcessTimes for test child failed")
        file_time = (created.high << 32) | created.low
        return {"pid": process.pid, "createdFileTimeUtc": file_time}
    finally:
        kernel.CloseHandle(handle)


def child(seconds: int) -> subprocess.Popen[bytes]:
    return subprocess.Popen([sys.executable, "-c", f"import time; time.sleep({seconds})"])


checks = 0

# A naturally exiting child must be observed during the bounded grace period.
natural = child(1)
try:
    natural_result = owned_process_state(identity_for(natural), graceful_wait_ms=5000)
    assert natural_result["state"] == "exited-after-graceful-wait", natural_result
    assert natural_result["gracefulExit"] is True and natural_result["forcedCleanup"] is False, natural_result
    natural.wait(timeout=2)
    checks += 1
finally:
    if natural.poll() is None:
        natural.terminate()
        natural.wait(timeout=3)

# A live exact-owned child may only be killed after grace timeout, and that is
# an explicit lifecycle failure even when the forced cleanup is safe.
slow = child(30)
try:
    slow_result = owned_process_state(identity_for(slow), graceful_wait_ms=100)
    assert slow_result["state"] == "forced-termination-after-grace-timeout", slow_result
    assert slow_result["cleanupSafe"] is True and slow_result["forcedCleanup"] is True, slow_result
    assert slow_result["gracefulExit"] is False, "forced cleanup must not pass the graceful lifecycle gate"
    slow.wait(timeout=2)
    checks += 1
finally:
    if slow.poll() is None:
        slow.terminate()
        slow.wait(timeout=3)

# A creation-time mismatch must never terminate a reused PID or other process.
protected = child(30)
try:
    wrong_identity = identity_for(protected)
    wrong_identity["createdFileTimeUtc"] += 1
    mismatch = owned_process_state(wrong_identity, graceful_wait_ms=0)
    assert mismatch["state"] == "identity-mismatch" and mismatch["forcedCleanup"] is False, mismatch
    assert protected.poll() is None, "mismatched creation identity must remain untouched"
    checks += 1
finally:
    if protected.poll() is None:
        protected.terminate()
        protected.wait(timeout=3)


class NullOpenProcess:
    def OpenProcess(self, *_args: object) -> int:
        return 0


missing = owned_process_state({"pid": 123456789, "createdFileTimeUtc": 1}, _kernel=NullOpenProcess(), _get_last_error=lambda: 87)
assert missing["state"] == "exited-before-inspection" and missing["cleanupSafe"] is True, missing
assert missing["gracefulExit"] is True and missing["forcedCleanup"] is False, missing
denied = owned_process_state({"pid": 123456789, "createdFileTimeUtc": 1}, _kernel=NullOpenProcess(), _get_last_error=lambda: 5)
assert denied["state"] == "unknown-winerror-5" and denied["cleanupSafe"] is False, denied
checks += 2

print(f"Owned process cleanup probe passed: {checks} no-audio checks; no unrelated processes were targeted.")
