"""Diagnose helper readiness with owned silent render workers only."""
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import time
import ctypes
import integrated_acceptance as acceptance
import probe

def main():
    env = dict(os.environ, DOTNET_ROOT=str(probe.ROOT / "build/dotnet-sdk/runtime"))
    root = probe.ROOT
    results = []
    # Hold a creation-verified handle to this process; do not select the host shell.
    kernel = ctypes.WinDLL("kernel32")
    kernel.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
    kernel.OpenProcess.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    own = kernel.OpenProcess(0x1000, 0, os.getpid())
    parent = type("Parent", (), {"_handle": own})()
    try:
        for mode in ("source", "packaged"):
            worker = subprocess.Popen([str(root / "build/audio-routing/app-route-bin/StudySub.RouteScope.exe"), "hold"], env=env,
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
            helper = None
            try:
                if not worker.stdout.readline().startswith("READY"): raise RuntimeError("Owned worker not ready")
                command = ([sys.executable, str(root / "desktop/audio_helper.py")] if mode == "source" else
                    [str(root / "dist/StudySub-Captions-0.2.16-audio-test2-win-x64/audio-helper/StudySub.AudioRelay.exe")])
                command += ["relay", "--pid", str(worker.pid), "--created", str(acceptance.process_created(worker)),
                    "--parent-pid", str(os.getpid()), "--parent-created", str(acceptance.process_created(parent)),
                    "--cable-id", "{0.0.0.00000000}.{acd9046a-bc85-4833-aa2b-e7792d91400c}"]
                helper = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
                state = {}
                def read_ready(): state["line"] = helper.stdout.readline(); state["time"] = time.monotonic()
                started = time.monotonic()
                thread = threading.Thread(target=read_ready, daemon=True); thread.start(); thread.join(5)
                ready_before_stop = "line" in state
                helper.stdin.write("stop\n"); helper.stdin.flush()
                helper.wait(timeout=10); thread.join(1)
                results.append({"mode": mode, "readyBeforeStop": ready_before_stop,
                    "line": state.get("line"), "readySeconds": round(state.get("time", time.monotonic()) - started, 3),
                    "exit": helper.returncode, "diagnostics": helper.stderr.read()})
            finally:
                if helper is not None and helper.poll() is None: helper.kill(); helper.wait()
                worker.stdin.write("quit\n"); worker.stdin.flush(); worker.wait(timeout=5)
    finally:
        kernel.CloseHandle(own)
    (probe.BUILD_DIR / "helper-startup-result.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    print(json.dumps(results))

if __name__ == "__main__": main()
