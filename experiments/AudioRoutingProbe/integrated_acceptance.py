"""Unattended, user-authorized synthetic acceptance of the shipped application path."""
from __future__ import annotations
import argparse
import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import subprocess
import sys
import threading
import time
import zipfile
import xml.etree.ElementTree as ET

import browser_fixture
from owned_edge import OwnedEdge
import probe


def process_created(process):
    stamps = [wintypes.FILETIME() for _ in range(4)]
    get_times = ctypes.WinDLL("kernel32", use_last_error=True).GetProcessTimes
    get_times.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    if not get_times(int(process._handle), *(ctypes.byref(stamp) for stamp in stamps)):
        raise ctypes.WinError(ctypes.get_last_error())
    return (stamps[0].dwHighDateTime << 32) | stamps[0].dwLowDateTime


def verify_exports(folder):
    session = json.loads((folder / "browser-test.json").read_text(encoding="utf-8-sig"))
    rows = session["Records"]
    source = " ".join(row["SourceOriginal"] for row in rows).lower()
    translations = [row["TranslationOriginal"] for row in rows]
    expected = ("neural network", "derivative", "selected application")
    if not all(part in source for part in expected):
        raise RuntimeError("Target recognition incomplete: " + source)
    if "purple" in source or "elephant" in source or "secret marker" in source:
        raise RuntimeError("Physical-only distractor leaked into history")
    if not translations or not all(any("\u4e00" <= c <= "\u9fff" for c in text) for text in translations):
        raise RuntimeError("Missing Chinese translation")
    for extension in ("md", "txt", "csv", "json", "docx"):
        if (folder / ("browser-test." + extension)).stat().st_size <= 20:
            raise RuntimeError("Empty export: " + extension)
    with zipfile.ZipFile(folder / "browser-test.docx") as word:
        if word.testzip(): raise RuntimeError("Word ZIP is corrupt")
        xml = ET.fromstring(word.read("word/document.xml"))
        text = "".join(xml.itertext())
        if not all(row["SourceOriginal"] in text and row["TranslationOriginal"] in text for row in rows):
            raise RuntimeError("Word export lacks original or translation")
    return {"records": len(rows), "allRowsTranslated": True, "targetComplete": True,
            "distractorAbsent": True, "fiveExportsNonempty": True, "wordContentVerified": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app-dir", required=True, type=Path)
    parser.add_argument("--fault", choices=("main", "controller"), help="Owned-process recovery test; no speech released")
    parser.add_argument("--physical-microphone-fault", action="store_true", help="Explicit physical mic authorization, fault tests only")
    args = parser.parse_args()
    if args.physical_microphone_fault and not args.fault: parser.error("Physical microphone option is for bounded fault tests only")
    directory = args.app_dir.resolve()
    if (directory / "data").exists() or (directory / "synthetic-acceptance").exists():
        parser.error("Requires fresh app folder without any existing history")
    app = directory / "StudySub.Captions.exe"
    if not app.is_file(): parser.error("Missing application executable")
    soundcard = probe._soundcard()
    physical = soundcard.default_speaker()
    if "cable" in physical.name.casefold(): parser.error("Keep system default physical speakers")
    target = probe.load_fixture("target")
    probe.load_fixture("distractor")
    ready = threading.Event()
    allowed = {"play": False}
    def gate(): return ready.wait(45) and allowed["play"]
    server, url = browser_fixture.make_server(browser_fixture.read_audio(target.path), gate, synthetic_autoplay=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True); thread.start()
    owned = None
    program = None
    result = {"mode": "packaged-application-source-acceptance", "defaultEndpointChanged": False,
              "microphoneRequested": False, "pcmPersisted": False}
    report = directory / "synthetic-acceptance"
    try:
        owned = OwnedEdge(probe.BUILD_DIR, url, synthetic_autoplay=True)
        identity = {"Pid": owned.pid, "Created": process_created(owned.process), "Name": "Edge synthetic owned test"}
        if args.physical_microphone_fault:
            microphone = soundcard.default_microphone()
            if microphone.isloopback or "cable" in microphone.name.casefold() or microphone.channels < 2:
                raise RuntimeError("Expected physical stereo microphone array")
            identity = {"Pid": 0, "Created": 0, "Name": "麦克风故障恢复测试", "MicrophoneId": str(microphone.id)}
            result.update(mode="physical-microphone-recovery", microphoneRequested=True, physicalMicrophoneOpened=True)
        (directory / "synthetic-target.json").write_text(json.dumps(identity), encoding="utf-8")
        startup = subprocess.STARTUPINFO(); startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW; startup.wShowWindow = 1
        program = subprocess.Popen([str(app), "--synthetic-acceptance"], startupinfo=startup)
        result.update(browserPid=owned.pid, appPid=program.pid, url=url, profile=str(owned.profile))
        deadline = time.monotonic() + 40
        while not (report / "ready.json").exists():
            if program.poll() is not None or (report / "error.json").exists():
                raise RuntimeError("Application did not start: " + ((report / "error.json").read_text() if (report / "error.json").exists() else str(program.returncode)))
            if time.monotonic() > deadline: raise TimeoutError("Application readiness timeout")
            time.sleep(.2)
        print("APP_READY: application source capture active; fixed Edge speech begins.", flush=True)
        if args.fault:
            route = directory / "data/audio-route"
            pending = json.loads((route / "pending.json").read_text())
            if args.fault == "controller":
                kernel = ctypes.WinDLL("kernel32", use_last_error=True)
                kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
                kernel.OpenProcess.restype = wintypes.HANDLE
                kernel.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
                kernel.CloseHandle.argtypes = [wintypes.HANDLE]
                handle = kernel.OpenProcess(0x1000 | 1, False, pending["OwnerPid"])
                if not handle: raise RuntimeError("Cannot open owned controller")
                try:
                    check = type("OwnedController", (), {"_handle": handle})()
                    if process_created(check) != pending["OwnerCreated"]: raise RuntimeError("Controller identity changed")
                    if not kernel.TerminateProcess(handle, 17): raise ctypes.WinError(ctypes.get_last_error())
                finally: kernel.CloseHandle(handle)
            program.terminate(); program.wait(timeout=10)
            if args.fault == "controller":
                # Actual normal app startup must recover the durable journal.
                program = subprocess.Popen([str(app)], startupinfo=startup)
            deadline = time.monotonic() + 20
            while (route / "pending.json").exists() and time.monotonic() < deadline: time.sleep(.2)
            if (route / "pending.json").exists(): raise RuntimeError("Fault recovery left pending preferences")
            restoration = json.loads((route / "last-restoration.json").read_text())
            result.update(faultMode=args.fault, restorationVerified=restoration["restored"], syntheticSpeechReleased=False)
            if program.poll() is None: program.terminate(); program.wait(timeout=10)
            return 0
        allowed["play"] = True; ready.set()
        time.sleep(target.duration_seconds + 4)
        # The selected browser is now silent. The unrelated player is a separate tree.
        print("CONTROL: selected Edge silent; physical-only distractor begins.", flush=True)
        control = subprocess.run([sys.executable, str(Path(probe.__file__)), "_worker", "player", str(physical.id), "distractor"], timeout=20)
        if control.returncode: raise RuntimeError("Distractor did not play")
        time.sleep(3)
        (report / "stop.signal").write_text("stop-and-export", encoding="ascii")
        program.wait(timeout=35)
        if (report / "error.json").exists(): raise RuntimeError((report / "error.json").read_text())
        result.update(verify_exports(report))
        route = directory / "data/audio-route"
        if (route / "pending.json").exists(): raise RuntimeError("Route recovery is still pending")
        restoration = json.loads((route / "last-restoration.json").read_text())
        if not restoration["restored"]: raise RuntimeError("No verified restoration")
        result.update(restorationVerified=True, previewObserved=json.loads((report / "result.json").read_text())["previewObserved"])
    except Exception as error:
        result["error"] = str(error)
    finally:
        allowed["play"] = False; ready.set()
        if program is not None and program.poll() is None:
            report.mkdir(exist_ok=True)
            (report / "stop.signal").write_text("cleanup-stop", encoding="ascii")
            try: program.wait(timeout=25)
            except subprocess.TimeoutExpired: program.terminate(); program.wait(timeout=10)
        if owned is not None: owned.close()
        server.shutdown(); server.server_close(); thread.join(timeout=3)
        (directory / "synthetic-target.json").unlink(missing_ok=True)
        result["ownedBrowserClosed"] = owned is not None and owned.process.poll() is not None
        result["appExited"] = program is not None and program.poll() is not None
        filename = (f"microphone-recovery-{args.fault}.json" if args.physical_microphone_fault else
                    "integrated-application-result.json" if not args.fault else f"integrated-recovery-{args.fault}.json")
        (probe.BUILD_DIR / filename).write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(result, ensure_ascii=True), flush=True)
    return 1 if "error" in result else 0


if __name__ == "__main__": raise SystemExit(main())
