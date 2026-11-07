"""Explicitly authorized physical-microphone test with bounded synthetic speech.

No PCM is saved. The real app uses its ordinary microphone/translation path.
Only invoke with fresh app directory and explicit permission for ambient pickup.
"""
from __future__ import annotations
import argparse
import json
from pathlib import Path
import subprocess
import threading
import time

import probe


def wait_file(path, program, seconds=20):
    deadline = time.monotonic() + seconds
    while not path.exists():
        if program.poll() is not None: raise RuntimeError("Test application exited before " + path.name)
        if (path.parent / "error.json").exists(): raise RuntimeError("Application reported an error; inspect owned test error.json")
        if time.monotonic() >= deadline: raise TimeoutError("Wait expired: " + path.name)
        time.sleep(.2)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app-dir", required=True, type=Path)
    parser.add_argument("--allow-physical-microphone", action="store_true", required=True)
    args = parser.parse_args()
    directory = args.app_dir.resolve()
    report = directory / "synthetic-acceptance"
    if (directory / "data").exists() or report.exists(): parser.error("Fresh isolated application folder required")
    soundcard = probe._soundcard()
    mic = soundcard.default_microphone()
    if mic.isloopback or "cable" in mic.name.casefold() or mic.channels < 2: parser.error("Expected physical stereo microphone array")
    physical = soundcard.default_speaker()
    if "cable" in physical.name.casefold(): parser.error("Expected physical default speakers")
    probe.load_fixture("target")
    (directory / "synthetic-target.json").write_text(json.dumps({"Pid": 0, "Created": 0,
        "Name": "麦克风阵列（固定合成测试）", "MicrophoneId": str(mic.id)}), encoding="utf-8")
    program = None
    finished = threading.Event()
    result = {"mode": "physical-microphone-synthetic-acceptance", "physicalMicrophoneOpened": True,
              "pcmPersisted": False, "defaultSettingsChanged": False, "watchdogSeconds": 60}
    def watchdog():
        if finished.wait(45): return
        report.mkdir(exist_ok=True)
        (report / "stop.signal").write_text("watchdog-stop", encoding="ascii")
        if not finished.wait(15) and program is not None and program.poll() is None:
            program.terminate()
    started = time.monotonic()
    try:
        startup = subprocess.STARTUPINFO(); startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW; startup.wShowWindow = 1
        program = subprocess.Popen([str(directory / "StudySub.Captions.exe"), "--synthetic-acceptance"], startupinfo=startup)
        threading.Thread(target=watchdog, daemon=True).start()
        wait_file(report / "ready.json", program, 25)
        print("MIC_READY: fixed target English begins; no PCM file is saved.", flush=True)
        player = [str(probe.ROOT / ".venv/Scripts/python.exe"), str(Path(probe.__file__)), "_worker", "player", str(physical.id), "target"]
        if subprocess.run(player, timeout=20).returncode: raise RuntimeError("Fixed target playback failed")
        time.sleep(2)
        (report / "pause.signal").write_text("pause-and-release-microphone", encoding="ascii")
        wait_file(report / "paused.json", program, 10)
        paused = json.loads((report / "paused.json").read_text())
        if not paused["paused"] or not paused["microphoneReleased"]: raise RuntimeError("Pause did not release microphone")
        route = directory / "data/audio-route"
        if (route / "pending.json").exists(): raise RuntimeError("Pause did not restore caption app routing")
        result["pauseReleasedMicrophone"] = True
        time.sleep(1)
        (report / "resume.signal").write_text("resume-selected-microphone", encoding="ascii")
        wait_file(report / "resumed.json", program, 15)
        resumed = json.loads((report / "resumed.json").read_text())
        if not resumed["resumed"] or not resumed["microphoneConnected"]: raise RuntimeError("Microphone resume failed")
        result["resumeConnected"] = True
        # Reuse the same known phrase to check real repeated speech after resume.
        if subprocess.run(player, timeout=20).returncode: raise RuntimeError("Second fixed playback failed")
        time.sleep(1)
        (report / "stop.signal").write_text("stop-and-export", encoding="ascii")
        program.wait(timeout=20)
        if (report / "error.json").exists(): raise RuntimeError("Application acceptance error; inspect test error.json")
        session = json.loads((report / "browser-test.json").read_text(encoding="utf-8-sig"))
        source = session["FullSource"].lower()
        rows = session["Records"]
        result.update(records=len(rows), translated=sum(bool(r["TranslationOriginal"]) for r in rows),
            targetRecognized=all(word in source for word in ("neural", "derivative", "application")),
            previewObserved=json.loads((report / "result.json").read_text())["previewObserved"],
            restored=not (route / "pending.json").exists(),
            exportedFormats=[format for format in ("md", "txt", "csv", "json", "docx") if (report / ("browser-test." + format)).exists()])
        if not result["targetRecognized"] or not result["translated"] or not result["restored"]:
            raise RuntimeError("Microphone recognition/translation/restoration incomplete")
    except Exception as error:
        result["error"] = str(error)
    finally:
        if program is not None and program.poll() is None:
            report.mkdir(exist_ok=True); (report / "stop.signal").write_text("cleanup", encoding="ascii")
            try: program.wait(timeout=15)
            except subprocess.TimeoutExpired: program.terminate(); program.wait(timeout=5)
        finished.set()
        (directory / "synthetic-target.json").unlink(missing_ok=True)
        result["elapsedSeconds"] = round(time.monotonic() - started, 3)
        result["applicationExited"] = program is not None and program.poll() is not None
        (probe.BUILD_DIR / "microphone-acceptance-result.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(result, ensure_ascii=True), flush=True)
    return 1 if "error" in result else 0


if __name__ == "__main__": raise SystemExit(main())
