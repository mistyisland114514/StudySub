"""Explicit process or microphone relay. No ASR, PCM files or cloud access."""
from __future__ import annotations
import argparse
from contextlib import ExitStack
import ctypes
from ctypes import wintypes
import json
import math
import os
import operator
import sys
import struct
import time
import re
from datetime import datetime, timezone


class SyntheticRelayTrace:
    """Synthetic-test-only counters; never retains PCM, device IDs, or text."""
    def __init__(self, enabled: bool | None = None):
        self.enabled = (os.environ.get("STUDYSUB_AUDIO_TRACE") == "synthetic") if enabled is None else enabled
        self.data = {
            "traceEnabled": self.enabled,
            "framesReceived": 0,
            "frameBytesReceived": 0,
            "playCallsReturned": 0,
            "playBytesReturned": 0,
            "controlBytesRead": 0,
            "ownedProcessWaitResults": [],
            "peekFailures": [],
            "exitReason": "not-finished",
            "counterMeaning": "framesReceived counts complete PCM pipe frames; playCallsReturned counts player.play calls that returned; neither proves device output or ASR acceptance.",
        }

    def set_phase(self, phase: str):
        if self.enabled: self.data["phase"] = phase

    def record_control_bytes(self, byte_count: int):
        if self.enabled: self.data["controlBytesRead"] += byte_count

    def record_peek_failure(self, stream: str, win32_error: int):
        if self.enabled:
            self.data["peekFailures"].append({"stream": stream, "win32Error": win32_error})

    def record_process_waits(self, roles: list[str], results: list[int]):
        if self.enabled:
            self.data["ownedProcessWaitResults"] = [
                {"role": role, "result": value, "signaledOrFailed": value != 258}
                for role, value in zip(roles, results)
            ]

    def record_frame_received(self, byte_count: int):
        if self.enabled:
            self.data["framesReceived"] += 1
            self.data["frameBytesReceived"] += byte_count

    def record_play_returned(self, byte_count: int):
        if self.enabled:
            self.data["playCallsReturned"] += 1
            self.data["playBytesReturned"] += byte_count

    def record_exception(self, phase: str, error: Exception):
        if not self.enabled: return
        hresult = getattr(error, "hresult", None)
        if not isinstance(hresult, int): hresult = getattr(error, "winerror", None)
        self.data["exitReason"] = "exception"
        self.data["exceptionPhase"] = phase
        self.data["exceptionType"] = type(error).__name__
        self.data["exceptionHresult"] = hresult if isinstance(hresult, int) else None
        self.data["exceptionDescription"] = f"Relay operation failed during {phase} ({type(error).__name__})."

    def finish(self, exit_reason: str, remaining_buffer_bytes: int):
        if not self.enabled: return
        if self.data["exitReason"] != "exception": self.data["exitReason"] = exit_reason
        self.data["pipeBufferRemainingBytes"] = remaining_buffer_bytes
        self.data["timestampUtc"] = datetime.now(timezone.utc).isoformat()

    def emit(self):
        if not self.enabled: return
        try:
            print(json.dumps({"component": "audio-helper", "event": "exit-summary", **self.data}, separators=(",", ":")),
                  file=sys.stderr, flush=True)
        except BaseException:
            # Diagnostics must not replace the original capture/cleanup outcome.
            pass


def play_pipe_frame(output, samples, trace: SyntheticRelayTrace, pcm_bytes: int):
    trace.record_frame_received(pcm_bytes)
    play_pipe_samples_exact(output, samples)
    trace.record_play_returned(pcm_bytes)


def play_pipe_samples_exact(output, samples):
    # SoundCard 0.4.4 can release more WASAPI frames than the remaining
    # samples. That inserts extra time at each frame boundary. Limit every
    # buffer to the actual number of samples that remain.
    from soundcard.mediafoundation import _ffi
    import numpy as np
    data = np.asarray(samples, dtype=np.float32)
    if data.ndim != 2 or data.shape[1] != len(set(output.channelmap)):
        raise ValueError("Unexpected pipe audio channel layout")
    order = sorted(range(len(output.channelmap)), key=lambda k: output.channelmap[k])
    data = np.ascontiguousarray(data[:, order])
    offset = 0
    while offset < len(data):
        count = min(output._render_available_frames(), len(data) - offset)
        if count <= 0:
            time.sleep(.001)
            continue
        block = data[offset:offset + count].tobytes()
        buffer = output._render_buffer(count)
        _ffi.memmove(buffer[0], block, len(block))
        output._render_release(count)
        offset += count


def _check_render_cancelled(process_stopped, owned_processes_running):
    if process_stopped():
        raise RuntimeError("Render preparation stopped before READY.")
    if not owned_processes_running():
        raise RuntimeError("An owned process exited before render preparation completed.")


def emit_render_preparation(trace: SyntheticRelayTrace, details: dict):
    """Emit scalar pre-READY evidence; logging never changes outcome."""
    if not trace.enabled and details.get("mode") != "initialize-render":
        return
    try:
        print(json.dumps({"component": "audio-helper", "event": "render-preparation",
                          "details": dict(details)}, separators=(",", ":")),
              file=sys.stderr, flush=True)
    except BaseException:
        pass


def prepare_pipe_render(output, sample_rate: int, *, mode: str | None,
                        delay_only_ms: int | None, process_stopped,
                        owned_processes_running, emit_ready, trace: SyntheticRelayTrace,
                        monotonic=None, sleeper=None):
    """Prepare an explicitly selected pipe render path before announcing READY.

    The production initialize-render mode and synthetic-only experiment modes
    never inspect or count incoming PCM. The default mode preserves the
    existing READY path.
    """
    if mode is None:
        if delay_only_ms is not None:
            raise ValueError("delay-only timing requires an explicit experiment mode")
        emit_ready()
        return {"mode": "default", "paddingResult": "not-observed"}
    if mode not in ("initialize-render", "prime-render", "delay-only"):
        raise ValueError("Unsupported render preparation mode.")
    if mode in ("prime-render", "delay-only") and not trace.enabled:
        raise RuntimeError("Render experiments require STUDYSUB_AUDIO_TRACE=synthetic.")
    if mode != "delay-only" and delay_only_ms is not None:
        raise ValueError("render preparation modes are mutually exclusive")
    if mode == "delay-only" and (not isinstance(delay_only_ms, int) or isinstance(delay_only_ms, bool)
                                  or not 0 <= delay_only_ms <= 2000):
        raise ValueError("delay-only-ms must be 0..2000")

    import numpy as np
    clock = monotonic or time.monotonic
    wait = sleeper or time.sleep
    started = clock()
    details = {"mode": mode, "sampleRate": sample_rate, "durationMs": None,
               "paddingResult": "not-observed", "bufferFrames": None,
               "readinessMeaning": "render-initialized-only; not-ASR-ready"}
    trace.data["renderPreparation"] = details
    try:
        _check_render_cancelled(process_stopped, owned_processes_running)
        if mode in ("initialize-render", "prime-render"):
            name = "prime-render" if mode == "prime-render" else "initialize-render"
            try:
                raw_buffer_frames = output.buffersize
                if isinstance(raw_buffer_frames, bool):
                    raise ValueError("boolean buffersize")
                buffer_frames = operator.index(raw_buffer_frames)
                padding = output.currentpadding
            except Exception as error:
                details["paddingResult"] = "api-error"
                raise RuntimeError(f"{name} unsupported: output buffersize/currentpadding API failed ({type(error).__name__})") from error
            if buffer_frames <= 0 or buffer_frames > sample_rate * 2:
                details["paddingResult"] = "unsupported-buffer-size"
                raise RuntimeError(f"{name} unsupported: buffersize is outside the safe sample-rate bound")
            if (not isinstance(padding, (int, float)) or isinstance(padding, bool)
                    or not math.isfinite(float(padding)) or padding < 0 or padding > buffer_frames):
                details["paddingResult"] = "invalid-initial-padding"
                raise RuntimeError(f"{name} unsupported: invalid output buffersize/currentpadding value")
            details["bufferFrames"] = buffer_frames
            details["initialPadding"] = padding
            # This silence is a separate pre-READY write. It does not read from
            # the input pipe and does not call play_pipe_frame's PCM counters.
            output.play(np.zeros((buffer_frames, 2), dtype=np.float32))
            deadline = clock() + 2.0
            while True:
                _check_render_cancelled(process_stopped, owned_processes_running)
                if clock() > deadline:
                    details["paddingResult"] = "timeout-nonzero"
                    raise TimeoutError(f"{name} currentpadding did not reach zero within 2 seconds")
                try:
                    padding = output.currentpadding
                except Exception as error:
                    details["paddingResult"] = "api-error"
                    raise RuntimeError(f"{name} unsupported: currentpadding API failed ({type(error).__name__})") from error
                if (not isinstance(padding, (int, float)) or isinstance(padding, bool)
                        or not math.isfinite(float(padding)) or padding < 0 or padding > buffer_frames):
                    details["paddingResult"] = "invalid-padding-value"
                    raise RuntimeError(f"{name} unsupported: invalid currentpadding value")
                details["currentPadding"] = padding
                if padding == 0:
                    details["paddingResult"] = "drained-to-zero"
                    break
                remaining = deadline - clock()
                if remaining <= 0:
                    details["paddingResult"] = "timeout-nonzero"
                    raise TimeoutError(f"{name} currentpadding did not reach zero within 2 seconds")
                wait(min(0.01, remaining))
            _check_render_cancelled(process_stopped, owned_processes_running)
        else:
            details["delayMs"] = delay_only_ms
            deadline = started + delay_only_ms / 1000.0
            while True:
                _check_render_cancelled(process_stopped, owned_processes_running)
                remaining = deadline - clock()
                if remaining <= 0:
                    break
                wait(min(0.01, remaining))
            _check_render_cancelled(process_stopped, owned_processes_running)
            details["paddingResult"] = "not-observed-delay-control"
        details["durationMs"] = round((clock() - started) * 1000, 3)
        emit_render_preparation(trace, details)
        emit_ready()
        return details
    except BaseException as error:
        details["durationMs"] = round((clock() - started) * 1000, 3)
        details["failureType"] = type(error).__name__
        if isinstance(error, TimeoutError): details["failureReason"] = "padding-timeout"
        emit_render_preparation(trace, details)
        raise


def peek_pipe_available(kernel, handle, trace: SyntheticRelayTrace, stream: str, last_error_reader=None):
    available = wintypes.DWORD()
    if not kernel.PeekNamedPipe(handle, None, 0, None, ctypes.byref(available), None):
        # Capture GetLastError before tracing or any other API can overwrite it.
        error = (last_error_reader or ctypes.get_last_error)()
        trace.record_peek_failure(stream, error)
        return None
    return available.value


def microphone_devices(soundcard):
    # Do not offer the relay's own virtual input or a speaker loopback as a mic.
    return [m for m in soundcard.all_microphones(include_loopback=False)
            if not m.isloopback and "cable" not in m.name.casefold()]


def microphone_stereo(samples):
    import numpy as np
    data = np.asarray(samples, dtype=np.float32)
    if data.ndim != 2 or not 0 < len(data) <= 9600 or data.shape[1] < 1 or not np.isfinite(data).all():
        raise RuntimeError("麦克风返回了无效声音数据，已停止捕获。")
    # Fixed downmix, never normalize quiet background noise into loud speech.
    mono = np.clip(data.mean(axis=1), -1, 1)
    return np.repeat(mono[:, None], 2, axis=1)


def select_microphone(soundcard, device_id):
    microphone = next((m for m in microphone_devices(soundcard) if str(m.id) == device_id), None)
    if microphone is None: raise RuntimeError("所选麦克风不可用；未切换到其他录音设备。")
    if microphone.channels < 2: raise RuntimeError("此单声道麦克风尚未兼容验证；当前先支持双声道麦克风阵列。")
    return microphone


def process_handle(pid: int, created: int):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    handle = kernel.OpenProcess(0x1000 | 0x100000, False, pid)
    if not handle:
        raise RuntimeError("Target process is not accessible")
    stamps = [wintypes.FILETIME() for _ in range(4)]
    if not kernel.GetProcessTimes(handle, *(ctypes.byref(stamp) for stamp in stamps)):
        kernel.CloseHandle(handle)
        raise RuntimeError("Cannot verify process creation time")
    actual = (stamps[0].dwHighDateTime << 32) | stamps[0].dwLowDateTime
    if actual != created:
        kernel.CloseHandle(handle)
        raise RuntimeError("PID was reused or target changed")
    return kernel, handle


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("inventory")
    commands.add_parser("inputs")
    for command in ("relay", "microphone", "pipe"):
        relay = commands.add_parser(command)
        names = ("pid", "created", "parent-pid", "parent-created") if command == "relay" else ("parent-pid", "parent-created")
        for name in names:
            relay.add_argument("--" + name, required=True, type=int)
        relay.add_argument("--cable-id", required=True)
        if command == "microphone": relay.add_argument("--mic-id", required=True)
        if command == "pipe":
            relay.add_argument("--pipe-name", required=True)
            relay.add_argument("--sample-rate", required=True, type=int)
            preparation = relay.add_mutually_exclusive_group()
            preparation.add_argument("--initialize-render", action="store_true")
            preparation.add_argument("--prime-render", action="store_true")
            preparation.add_argument("--delay-only-ms", type=int)
    args = parser.parse_args()
    render_mode = ("initialize-render" if getattr(args, "initialize_render", False) else
                   "prime-render" if getattr(args, "prime_render", False) else
                   "delay-only" if getattr(args, "delay_only_ms", None) is not None else None)
    if getattr(args, "delay_only_ms", None) is not None and not 0 <= args.delay_only_ms <= 2000:
        parser.error("--delay-only-ms must be 0..2000")
    if render_mode is not None and args.command != "pipe":
        parser.error("render preparation options are supported only by the pipe command")
    if render_mode in ("prime-render", "delay-only") and os.environ.get("STUDYSUB_AUDIO_TRACE") != "synthetic":
        parser.error("render experiments require STUDYSUB_AUDIO_TRACE=synthetic")
    import soundcard
    if args.command == "inventory":
        print(json.dumps({"defaultId": str(soundcard.default_speaker().id), "devices": [
            {"id": str(s.id), "name": s.name} for s in soundcard.all_speakers()]}), flush=True)
        return 0
    if args.command == "inputs":
        print(json.dumps({"defaultInputId": str(soundcard.default_microphone().id), "inputs": [
            {"id": str(m.id), "name": m.name, "channels": m.channels} for m in microphone_devices(soundcard)]}), flush=True)
        return 0
    trace = SyntheticRelayTrace()
    handles = []
    capture = None
    streams = ExitStack()
    phase = "process-identity-check"
    exit_reason = "normal-return"
    pipe_buffer = bytearray()
    try:
        print("relay: checking owned process identities", file=sys.stderr, flush=True)
        if args.command == "relay": handles = [process_handle(args.pid, args.created)]
        handles.append(process_handle(args.parent_pid, args.parent_created))
        cable = next((s for s in soundcard.all_speakers() if str(s.id) == args.cable_id and "cable" in s.name.casefold()), None)
        if cable is None or str(soundcard.default_speaker().id) == args.cable_id:
            raise RuntimeError("Expected CABLE relay with a physical system default")
        # Avoid a blocking stdin thread alongside native WASAPI initialization.
        # Its interaction stalled stream readiness until a stop line arrived in
        # both source and packaged probes. Poll only the owned control pipe.
        import msvcrt
        control = msvcrt.get_osfhandle(sys.stdin.fileno())
        kernel = handles[0][0]
        kernel.PeekNamedPipe.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
            ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
        def stopped():
            trace.set_phase("control-pipe-peek")
            available = peek_pipe_available(kernel, control, trace, "control")
            if available is None:
                return True
            if not available: return False
            control_bytes = os.read(sys.stdin.fileno(), min(available, 64))
            trace.record_control_bytes(len(control_bytes))
            return bool(control_bytes)
        recorder = None
        if args.command == "microphone":
            microphone = select_microphone(soundcard, args.mic_id)
            # SoundCard documents a Windows single-channel recording issue.
            recorder = streams.enter_context(microphone.recorder(48000, blocksize=9600))
        elif args.command == "pipe":
            if not re.fullmatch(r"studysub-tab-[a-f0-9]{32}", args.pipe_name) or not 8000 <= args.sample_rate <= 96000:
                raise RuntimeError("Invalid tab pipe parameters")
            pipe = streams.enter_context(open("\\\\.\\pipe\\" + args.pipe_name, "rb", buffering=0))
            pipe_handle = msvcrt.get_osfhandle(pipe.fileno())
        else:
            from studysub.audio.process_loopback import ProcessLoopbackSource
            capture = ProcessLoopbackSource(str(args.pid), sample_rate=48000)
            print("relay: starting process loopback", file=sys.stderr, flush=True)
            capture.start()
        print("relay: opening CABLE render stream", file=sys.stderr, flush=True)
        with cable.player(args.sample_rate if args.command == "pipe" else 48000, channels=2) as output:
            def emit_ready():
                print("relay: ready", file=sys.stderr, flush=True)
                print("READY", flush=True)

            def owned_processes_running():
                wait_roles = (["target"] if args.command == "relay" else []) + ["parent"]
                wait_results = [owned_kernel.WaitForSingleObject(handle, 0) for owned_kernel, handle in handles]
                trace.record_process_waits(wait_roles, wait_results)
                return all(result == 258 for result in wait_results)

            if args.command == "pipe":
                phase = "render-experiment-before-ready"
                trace.set_phase(phase)
                prepare_pipe_render(output, args.sample_rate, mode=render_mode,
                    delay_only_ms=getattr(args, "delay_only_ms", None), process_stopped=stopped,
                    owned_processes_running=owned_processes_running, emit_ready=emit_ready, trace=trace)
            else:
                emit_ready()
            while True:
                phase = "control-pipe-peek"
                if stopped():
                    exit_reason = "control-pipe-closed-or-signaled"
                    break
                phase = "owned-process-wait"
                wait_roles = (["target"] if args.command == "relay" else []) + ["parent"]
                wait_results = [owned_kernel.WaitForSingleObject(handle, 0) for owned_kernel, handle in handles]
                trace.record_process_waits(wait_roles, wait_results)
                if any(result != 258 for result in wait_results):
                    exit_reason = "owned-process-wait-nonrunning"
                    break
                if args.command == "pipe":
                    phase = "audio-pipe-peek"
                    trace.set_phase(phase)
                    available = peek_pipe_available(kernel, pipe_handle, trace, "audio")
                    if available is None:
                        exit_reason = "audio-pipe-peek-failed"
                        break
                    if available:
                        phase = "audio-pipe-read"
                        pipe_buffer.extend(pipe.read(min(available, 65540)))
                    else:
                        time.sleep(.005)
                    while len(pipe_buffer) >= 4:
                        phase = "decode-pcm-frame"
                        size = struct.unpack_from("<I", pipe_buffer)[0]
                        if not 0 < size <= 65536 or size % 2:
                            raise RuntimeError("Invalid tab PCM frame")
                        if len(pipe_buffer) < size + 4:
                            break
                        import numpy as np
                        mono = np.frombuffer(bytes(pipe_buffer[4:4 + size]), dtype="<i2").astype(np.float32) / 32768
                        del pipe_buffer[:4 + size]
                        phase = "output-play"
                        play_pipe_frame(output, np.repeat(mono[:, None], 2, axis=1), trace, size)
                elif recorder is not None:
                    phase = "microphone-record-play"
                    output.play(microphone_stereo(recorder.record(numframes=4800)))
                else:
                    phase = "process-capture-play"
                    chunk = capture.read()
                    if chunk.sample_rate != 48000 or chunk.samples.ndim != 2 or chunk.samples.shape[1] != 2:
                        raise RuntimeError("Unexpected audio format")
                    output.play(chunk.samples)
    except Exception as error:
        trace.record_exception(phase, error)
        raise
    finally:
        try:
            try:
                if capture is not None:
                    capture.stop()
            finally:
                streams.close()
        finally:
            for kernel, handle in handles:
                kernel.CloseHandle(handle)
            trace.finish(exit_reason, len(pipe_buffer))
            trace.emit()
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as error:
        print(str(error), file=sys.stderr)
        raise SystemExit(1)
