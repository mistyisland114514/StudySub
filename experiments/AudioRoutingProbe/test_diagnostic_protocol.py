"""Offline diagnostics tests; these never open a device or invoke audio APIs."""
from __future__ import annotations

import contextlib
import importlib.util
import io
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from transport_diagnostics import SessionTransportDiagnostics

spec = importlib.util.spec_from_file_location("audio_helper_source", HERE.parents[1] / "desktop" / "audio_helper.py")
audio_helper = importlib.util.module_from_spec(spec)
assert spec and spec.loader
spec.loader.exec_module(audio_helper)


class DiagnosticProtocolTests(unittest.TestCase):
    def setUp(self):
        self._stderr_redirect = contextlib.redirect_stderr(io.StringIO())
        self._stderr_redirect.__enter__()

    def tearDown(self):
        self._stderr_redirect.__exit__(None, None, None)

    def test_prime_render_uses_exact_zero_buffer_before_ready_without_pcm_counters(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        events = []
        class FakeClock:
            now = 0.0
            def monotonic(self): return self.now
            def sleep(self, seconds): self.now += seconds
        clock = FakeClock()
        class FakeOutput:
            buffersize = 7
            paddings = iter((2, 1, 0))
            def __init__(self): self.samples = None
            @property
            def currentpadding(self):
                events.append("padding")
                return next(self.paddings)
            def play(self, samples):
                events.append("play")
                self.samples = samples.copy()
        output = FakeOutput()
        summary_output = io.StringIO()
        def ready_after_summary():
            summary = json.loads(summary_output.getvalue().strip().splitlines()[-1])
            self.assertEqual(summary["event"], "render-preparation")
            events.append("stderr-render-preparation")
            events.append("READY")
        with contextlib.redirect_stderr(summary_output):
            audio_helper.prepare_pipe_render(output, 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=ready_after_summary, trace=trace,
                monotonic=clock.monotonic, sleeper=clock.sleep)
        self.assertEqual(output.samples.shape, (7, 2))
        self.assertEqual(str(output.samples.dtype), "float32")
        self.assertTrue((output.samples == 0).all())
        self.assertLess(events.index("play"), events.index("READY"))
        self.assertLess(events.index("stderr-render-preparation"), events.index("READY"))
        self.assertEqual(trace.data["framesReceived"], 0)
        self.assertEqual(trace.data["playCallsReturned"], 0)
        self.assertEqual(trace.data["renderPreparation"]["bufferFrames"], 7)
        self.assertEqual(trace.data["renderPreparation"]["paddingResult"], "drained-to-zero")
        trace.finish("normal-return", 0)
        summary_output = io.StringIO()
        with contextlib.redirect_stderr(summary_output): trace.emit()
        summary = json.loads(summary_output.getvalue())
        self.assertEqual(summary["renderPreparation"]["sampleRate"], 48000)
        self.assertEqual(summary["renderPreparation"]["bufferFrames"], 7)
        self.assertEqual(summary["renderPreparation"]["paddingResult"], "drained-to-zero")

    def test_production_initialize_render_requires_no_synthetic_trace_and_summarizes_before_ready(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=False)
        events = []
        class FakeClock:
            now = 0.0
            def monotonic(self): return self.now
            def sleep(self, seconds): self.now += seconds
        clock = FakeClock()
        class FakeOutput:
            buffersize = 5
            paddings = iter((2, 0))
            @property
            def currentpadding(self): return next(self.paddings)
            def play(self, samples):
                self.samples = samples.copy()
                events.append("zero-buffer-played")
        output = FakeOutput()
        stderr = io.StringIO()
        def ready():
            event = json.loads(stderr.getvalue().strip())
            self.assertEqual(event["event"], "render-preparation")
            self.assertEqual(event["details"]["mode"], "initialize-render")
            self.assertEqual(event["details"]["readinessMeaning"], "render-initialized-only; not-ASR-ready")
            events.append("READY")
        with contextlib.redirect_stderr(stderr):
            result = audio_helper.prepare_pipe_render(output, 48000, mode="initialize-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=ready, trace=trace, monotonic=clock.monotonic, sleeper=clock.sleep)
        self.assertEqual(output.samples.shape, (5, 2))
        self.assertEqual(str(output.samples.dtype), "float32")
        self.assertTrue((output.samples == 0).all())
        self.assertEqual(events, ["zero-buffer-played", "READY"])
        self.assertEqual(result["paddingResult"], "drained-to-zero")
        self.assertEqual(trace.data["framesReceived"], 0)
        self.assertEqual(trace.data["playCallsReturned"], 0)
        self.assertNotIn("pid", stderr.getvalue().casefold())

    def test_production_initialize_render_timeout_keeps_ready_closed(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=False)
        ready = []
        class FakeClock:
            now = 0.0
            def monotonic(self): return self.now
            def sleep(self, seconds): self.now += seconds
        clock = FakeClock()
        class FakeOutput:
            buffersize = 2
            currentpadding = 1
            def play(self, samples): self.samples = samples
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr):
            with self.assertRaisesRegex(TimeoutError, "initialize-render currentpadding did not reach zero"):
                audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="initialize-render", delay_only_ms=None,
                    process_stopped=lambda: False, owned_processes_running=lambda: True,
                    emit_ready=lambda: ready.append(True), trace=trace,
                    monotonic=clock.monotonic, sleeper=clock.sleep)
        self.assertEqual(ready, [])
        event = json.loads(stderr.getvalue().strip())
        self.assertEqual(event["details"]["paddingResult"], "timeout-nonzero")
        self.assertNotIn("pid", stderr.getvalue().casefold())

    def test_production_initialize_render_checks_stop_and_owner_before_writing(self):
        for stop_requested, owned_alive, expected in (
            (True, True, "stopped before READY"),
            (False, False, "owned process exited"),
        ):
            with self.subTest(expected=expected):
                ready = []
                trace = audio_helper.SyntheticRelayTrace(enabled=False)
                class FakeOutput:
                    buffersize = 2
                    currentpadding = 0
                    def play(self, _samples): raise AssertionError("ownership guard must run before render initialization")
                with self.assertRaisesRegex(RuntimeError, expected):
                    audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="initialize-render", delay_only_ms=None,
                        process_stopped=lambda: stop_requested, owned_processes_running=lambda: owned_alive,
                        emit_ready=lambda: ready.append(True), trace=trace)
                self.assertEqual(ready, [])

    def test_prime_render_padding_timeout_never_emits_ready(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready = []
        class FakeClock:
            now = 0.0
            def monotonic(self): return self.now
            def sleep(self, seconds): self.now += seconds
        clock = FakeClock()
        class FakeOutput:
            buffersize = 3
            currentpadding = 1
            def play(self, samples): self.samples = samples
        with self.assertRaisesRegex(TimeoutError, "did not reach zero"):
            audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: ready.append(True), trace=trace,
                monotonic=clock.monotonic, sleeper=clock.sleep)
        self.assertEqual(ready, [])
        self.assertEqual(trace.data["renderPreparation"]["paddingResult"], "timeout-nonzero")
        self.assertEqual(trace.data["framesReceived"], 0)

    def test_prime_render_missing_padding_api_fails_without_play_or_ready(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready = []
        class FakeOutput:
            buffersize = 4
            def play(self, _samples): raise AssertionError("unsupported API must be detected before write")
        with self.assertRaisesRegex(RuntimeError, r"API failed \(AttributeError\)"):
            audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: ready.append(True), trace=trace)
        self.assertEqual(ready, [])
        self.assertEqual(trace.data["renderPreparation"]["failureType"], "RuntimeError")

    def test_prime_render_api_exception_is_unsupported_and_never_ready(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready = []
        class FakeOutput:
            buffersize = 4
            @property
            def currentpadding(self): raise OSError("fake unsupported endpoint")
            def play(self, _samples): raise AssertionError("padding failure must happen before write")
        summary_output = io.StringIO()
        with contextlib.redirect_stderr(summary_output):
            with self.assertRaisesRegex(RuntimeError, "prime-render unsupported: output buffersize/currentpadding API failed"):
                audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                    process_stopped=lambda: False, owned_processes_running=lambda: True,
                    emit_ready=lambda: ready.append(True), trace=trace)
        self.assertEqual(ready, [])
        summary = json.loads(summary_output.getvalue().strip())
        self.assertEqual(summary["event"], "render-preparation")
        self.assertEqual(summary["details"]["failureType"], "RuntimeError")

    def test_prime_render_rejects_oversized_buffer_before_allocation(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready = []
        class FakeOutput:
            buffersize = 96001
            currentpadding = 0
            def play(self, _samples): raise AssertionError("oversized buffer must be rejected before allocation/write")
        with self.assertRaisesRegex(RuntimeError, "buffersize is outside the safe sample-rate bound"):
            audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: ready.append(True), trace=trace)
        self.assertEqual(ready, [])

    def test_prime_render_rejects_nan_or_out_of_range_padding(self):
        for padding in (float("nan"), 5):
            with self.subTest(padding=padding):
                trace = audio_helper.SyntheticRelayTrace(enabled=True)
                ready = []
                class FakeOutput:
                    buffersize = 4
                    currentpadding = padding
                    def play(self, _samples): raise AssertionError("invalid initial padding must be rejected before write")
                with self.assertRaisesRegex(RuntimeError, "invalid output buffersize/currentpadding value"):
                    audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                        process_stopped=lambda: False, owned_processes_running=lambda: True,
                        emit_ready=lambda: ready.append(True), trace=trace)
                self.assertEqual(ready, [])

    def test_prime_render_stop_or_owned_exit_before_ready_fails_closed(self):
        for stop_requested, owned_alive, expected in (
            (True, True, "stopped before READY"),
            (False, False, "owned process exited"),
        ):
            with self.subTest(expected=expected):
                trace = audio_helper.SyntheticRelayTrace(enabled=True)
                ready = []
                class FakeOutput:
                    buffersize = 2
                    currentpadding = 0
                    def play(self, _samples): raise AssertionError("must check ownership before writing")
                with self.assertRaisesRegex(RuntimeError, expected):
                    audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                        process_stopped=lambda: stop_requested, owned_processes_running=lambda: owned_alive,
                        emit_ready=lambda: ready.append(True), trace=trace)
                self.assertEqual(ready, [])

    def test_prime_render_stop_during_padding_poll_does_not_open_ready_gate(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready = []
        stop_checks = 0
        class FakeOutput:
            buffersize = 2
            currentpadding = 1
            def play(self, samples): self.samples = samples
        def stop_requested():
            nonlocal stop_checks
            stop_checks += 1
            return stop_checks > 1
        with self.assertRaisesRegex(RuntimeError, "stopped before READY"):
            audio_helper.prepare_pipe_render(FakeOutput(), 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=stop_requested, owned_processes_running=lambda: True,
                emit_ready=lambda: ready.append(True), trace=trace)
        self.assertEqual(ready, [])

    def test_delay_only_rejects_out_of_range_before_ready(self):
        ready = []
        with self.assertRaisesRegex(ValueError, "delay-only-ms must be 0..2000"):
            audio_helper.prepare_pipe_render(object(), 48000, mode="delay-only", delay_only_ms=2001,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: ready.append(True), trace=audio_helper.SyntheticRelayTrace(enabled=True))
        self.assertEqual(ready, [])

    def test_delay_only_waits_at_ready_gate_and_default_remains_immediate(self):
        class FakeClock:
            now = 0.0
            def monotonic(self): return self.now
            def sleep(self, seconds): self.now += seconds
        clock = FakeClock()
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        ready_times = []
        result = audio_helper.prepare_pipe_render(object(), 48000, mode="delay-only", delay_only_ms=25,
            process_stopped=lambda: False, owned_processes_running=lambda: True,
            emit_ready=lambda: ready_times.append(clock.monotonic()), trace=trace,
            monotonic=clock.monotonic, sleeper=clock.sleep)
        self.assertAlmostEqual(result["durationMs"], 25.0)
        self.assertGreaterEqual(ready_times[0], 0.025)
        self.assertEqual(result["paddingResult"], "not-observed-delay-control")
        self.assertEqual(trace.data["framesReceived"], 0)
        default_ready = []
        no_trace = audio_helper.SyntheticRelayTrace(enabled=False)
        default_stderr = io.StringIO()
        with contextlib.redirect_stderr(default_stderr):
            audio_helper.prepare_pipe_render(object(), 48000, mode=None, delay_only_ms=None,
                process_stopped=lambda: self.fail("default path must not inspect experiment callbacks"),
                owned_processes_running=lambda: self.fail("default path must not inspect processes"),
                emit_ready=lambda: default_ready.append(True), trace=no_trace)
        self.assertEqual(default_ready, [True])
        self.assertEqual(default_stderr.getvalue(), "")

    def test_render_experiment_requires_synthetic_trace_and_excludes_modes(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=False)
        with self.assertRaisesRegex(RuntimeError, "require STUDYSUB_AUDIO_TRACE=synthetic"):
            audio_helper.prepare_pipe_render(object(), 48000, mode="prime-render", delay_only_ms=None,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: None, trace=trace)
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        with self.assertRaisesRegex(ValueError, "mutually exclusive"):
            audio_helper.prepare_pipe_render(object(), 48000, mode="prime-render", delay_only_ms=10,
                process_stopped=lambda: False, owned_processes_running=lambda: True,
                emit_ready=lambda: None, trace=trace)

    def test_failed_host_write_keeps_attempted_frame_phase_counts_and_timestamps(self):
        metrics = SessionTransportDiagnostics()
        frame = metrics.prepare(7, 9600)
        metrics.submission_started(frame)
        metrics.fail("host-stdio-write", BrokenPipeError("fixture detail must not enter evidence"))
        snapshot = json.loads(json.dumps(metrics.data))
        self.assertEqual(snapshot["status"], "failed")
        self.assertEqual(snapshot["lastRequestId"], 7)
        self.assertEqual(snapshot["framesPrepared"], 1)
        self.assertEqual(snapshot["framesSubmittedToHostStdin"], 0)
        self.assertEqual(snapshot["framesAcknowledgedAfterHostWrite"], 0)
        self.assertEqual(snapshot["bytesPrepared"], 9600)
        self.assertEqual(snapshot["peakFrameBytes"], 9600)
        self.assertEqual(snapshot["frames"][0]["phase"], "host-stdio-write")
        self.assertFalse(snapshot["frames"][0]["submittedToHostStdin"])
        self.assertFalse(snapshot["frames"][0]["acknowledgedAfterHostWrite"])
        self.assertIn("host-stdio-write", snapshot["frames"][0]["stageTimesUtc"])
        self.assertNotIn("fixture detail", json.dumps(snapshot))

    def test_ack_counters_require_completed_host_write_and_support_multiple_frames(self):
        metrics = SessionTransportDiagnostics()
        for request_id, size in ((0, 9600), (1, 128)):
            frame = metrics.prepare(request_id, size)
            metrics.submission_started(frame)
            metrics.submitted(frame)
            metrics.acknowledgement_wait_started(frame)
            metrics.acknowledgement_received(frame)
            metrics.acknowledged(frame)
        metrics.complete()
        self.assertEqual(metrics.data["framesSubmittedToHostStdin"], 2)
        self.assertEqual(metrics.data["framesAcknowledgedAfterHostWrite"], 2)
        self.assertEqual(metrics.data["bytesSubmittedToHostStdin"], 9728)
        self.assertEqual(metrics.data["bytesAcknowledgedAfterHostWrite"], 9728)
        self.assertEqual(metrics.data["peakFrameBytes"], 9600)
        self.assertTrue(metrics.data["allFramesAcknowledgedAfterHostWrite"])
        self.assertTrue(metrics.data["finishedAtUtc"])

    def test_native_host_stage_type_and_hresult_survive_probe_failure_report(self):
        class NativeHostError(RuntimeError):
            host_error = {
                "phase": "audio-pipe-pcm-payload",
                "exceptionType": "System.IO.IOException",
                "hresult": -2147024664,
                "error": "safe generic error",
            }

        metrics = SessionTransportDiagnostics()
        frame = metrics.prepare(19, 64)
        metrics.submission_started(frame)
        metrics.submitted(frame)
        metrics.acknowledgement_wait_started(frame)
        metrics.fail("await-host-ack", NativeHostError("Native Host reported a pipe failure."))
        self.assertEqual(metrics.data["hostError"], {
            "phase": "audio-pipe-pcm-payload",
            "exceptionType": "System.IO.IOException",
            "hresult": -2147024664,
        })
        self.assertEqual(metrics.data["errorType"], "System.IO.IOException")
        self.assertEqual(metrics.data["errorHresult"], -2147024664)

    def test_synthetic_helper_trace_counts_frames_and_play_return_only(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)

        class FakePlayer:
            def play(self, _samples):
                self.calls = getattr(self, "calls", 0) + 1

        output = FakePlayer()
        with patch.object(audio_helper, "play_pipe_samples_exact"):
            audio_helper.play_pipe_frame(output, object(), trace, 32)
        trace.record_control_bytes(4)
        trace.record_peek_failure("audio", 109)
        trace.record_process_waits(["parent"], [258])
        trace.finish("control-pipe-closed-or-signaled", 3)

        self.assertEqual(trace.data["framesReceived"], 1)
        self.assertEqual(trace.data["frameBytesReceived"], 32)
        self.assertEqual(trace.data["playCallsReturned"], 1)
        self.assertEqual(trace.data["playBytesReturned"], 32)
        self.assertEqual(trace.data["controlBytesRead"], 4)
        self.assertEqual(trace.data["peekFailures"][0], {"stream": "audio", "win32Error": 109})
        self.assertEqual(trace.data["ownedProcessWaitResults"][0]["result"], 258)
        self.assertEqual(trace.data["pipeBufferRemainingBytes"], 3)

    def test_helper_peek_failure_reads_last_error_immediately_and_summarizes(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)
        calls = []

        class FakeKernel:
            def PeekNamedPipe(self, *_args):
                calls.append("peek")
                return 0

        def last_error():
            calls.append("get-last-error")
            return 109

        self.assertIsNone(audio_helper.peek_pipe_available(FakeKernel(), 123, trace, "control", last_error))
        self.assertEqual(calls, ["peek", "get-last-error"])
        trace.record_exception("control-pipe-peek", BrokenPipeError())
        trace.finish("unused", 0)
        output = io.StringIO()
        with contextlib.redirect_stderr(output): trace.emit()
        summary = json.loads(output.getvalue())
        self.assertEqual(summary["component"], "audio-helper")
        self.assertEqual(summary["event"], "exit-summary")
        self.assertEqual(summary["peekFailures"], [{"stream": "control", "win32Error": 109}])
        self.assertEqual(summary["exceptionType"], "BrokenPipeError")
        self.assertEqual(summary["exceptionPhase"], "control-pipe-peek")
        self.assertIn("exceptionDescription", summary)

    def test_helper_play_failure_is_received_but_not_counted_as_returned(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=True)

        class FailingPlayer:
            def play(self, _samples):
                raise OSError("device fixture error")

        with patch.object(audio_helper, "play_pipe_samples_exact", side_effect=OSError("device fixture error")):
            with self.assertRaises(OSError): audio_helper.play_pipe_frame(FailingPlayer(), object(), trace, 48)
        self.assertEqual(trace.data["framesReceived"], 1)
        self.assertEqual(trace.data["playCallsReturned"], 0)

    def test_helper_trace_is_silent_when_disabled(self):
        trace = audio_helper.SyntheticRelayTrace(enabled=False)
        output = io.StringIO()
        with contextlib.redirect_stderr(output):
            trace.emit()
        self.assertEqual(output.getvalue(), "")

    def test_helper_trace_switch_requires_synthetic_value(self):
        with patch.dict("os.environ", {"STUDYSUB_AUDIO_TRACE": "synthetic"}):
            self.assertTrue(audio_helper.SyntheticRelayTrace().enabled)
        with patch.dict("os.environ", {"STUDYSUB_AUDIO_TRACE": "1"}):
            self.assertFalse(audio_helper.SyntheticRelayTrace().enabled)


if __name__ == "__main__": unittest.main()
