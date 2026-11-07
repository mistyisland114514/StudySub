"""Offline CLI validation for the timing-control leg; never starts the app."""
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("extension_native_acceptance.py")


class PreAudioDelayArgumentsTests(unittest.TestCase):
    def invoke(self, *options):
        scratch = ROOT / "build" / "audio-routing"
        scratch.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="pre-audio-delay-test-", dir=scratch) as temp:
            app_dir = Path(temp) / "app"
            (app_dir / "data").mkdir(parents=True)
            return subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "--app-dir",
                    str(app_dir),
                    "--identity-probe",
                    str(Path(temp) / "probe.exe"),
                    *options,
                ],
                cwd=ROOT,
                text=True,
                capture_output=True,
                timeout=15,
                check=False,
            )

    def test_delay_out_of_range_is_rejected_before_app_checks(self):
        result = self.invoke("--pre-audio-delay-ms", "2001")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("pre-audio-delay-ms must be 0..2000", result.stderr)

    def test_delay_and_cable_observer_are_mutually_exclusive(self):
        result = self.invoke("--pre-audio-delay-ms", "1010", "--observe-cable")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("--observe-cable and --pre-audio-delay-ms are mutually exclusive", result.stderr)

    def test_valid_delay_reaches_fresh_directory_guard_without_launching(self):
        result = self.invoke("--pre-audio-delay-ms", "1010")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Fresh app directory required", result.stderr)
        self.assertNotIn("pre-audio-delay-ms must be", result.stderr)

    def test_prime_render_flag_is_accepted_but_does_not_launch_app(self):
        result = self.invoke("--render-experiment", "prime-render")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Fresh app directory required", result.stderr)
        self.assertNotIn("unrecognized arguments", result.stderr)

    def test_delay_only_requires_a_bounded_delay(self):
        valid = self.invoke("--render-experiment", "delay-only", "--render-delay-ms", "1010")
        self.assertIn("Fresh app directory required", valid.stderr)
        invalid = self.invoke("--render-experiment", "delay-only", "--render-delay-ms", "2001")
        self.assertIn("delay-only requires render-delay-ms in 0..2000", invalid.stderr)

    def test_render_delay_without_mode_and_observer_combination_are_rejected(self):
        no_mode = self.invoke("--render-delay-ms", "1010")
        self.assertIn("render-delay-ms requires --render-experiment delay-only", no_mode.stderr)
        observer = self.invoke("--render-experiment", "prime-render", "--observe-cable")
        self.assertIn("--observe-cable and --render-experiment are mutually exclusive", observer.stderr)


if __name__ == "__main__":
    unittest.main()
