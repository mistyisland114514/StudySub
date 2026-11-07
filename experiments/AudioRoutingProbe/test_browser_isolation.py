"""Offline owned-browser argument and in-memory signal comparison checks."""
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from browser_isolation import signal_match
from owned_edge import browser_args


class BrowserIsolationTests(unittest.TestCase):
    def test_fresh_profile_is_explicit_without_security_bypass(self):
        exe = (Path.cwd() / "msedge.exe").resolve()
        profile = (Path.cwd() / "build/audio-routing/edge-owned-test").resolve()
        args = browser_args(exe, profile, "http://127.0.0.1:1234/session/browser-fixture.html")
        self.assertEqual(args[1], f"--user-data-dir={profile}")
        self.assertNotIn("--no-sandbox", args)
        self.assertNotIn("--disable-web-security", args)

    def test_browser_rejects_external_or_unexpected_page(self):
        exe = (Path.cwd() / "msedge.exe").resolve()
        profile = Path.cwd()
        for url in ("https://example.com/browser-fixture.html", "http://localhost:1234/browser-fixture.html",
                    "http://127.0.0.1:1234/private", "http://user@127.0.0.1:1234/browser-fixture.html",
                    "http://127.0.0.1:1234/browser-fixture.html?private=1"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                browser_args(exe, profile, url)

    def test_synthetic_autoplay_is_opt_in_and_does_not_allow_external_pages(self):
        exe = (Path.cwd() / "msedge.exe").resolve()
        profile = Path.cwd().resolve()
        local = "http://127.0.0.1:1234/session/browser-fixture.html"
        self.assertNotIn("--autoplay-policy=no-user-gesture-required", browser_args(exe, profile, local))
        self.assertIn("--autoplay-policy=no-user-gesture-required", browser_args(exe, profile, local, synthetic_autoplay=True))
        with self.assertRaises(ValueError):
            browser_args(exe, profile, "https://example.com/browser-fixture.html", synthetic_autoplay=True)

    def test_match_detects_delay_and_gain(self):
        reference = np.random.default_rng(10).normal(size=1000)
        recording = np.r_[np.zeros(200), reference * 0.4, np.zeros(300)]
        result = signal_match(recording, reference)
        self.assertAlmostEqual(result["correlation"], 1, places=5)
        self.assertAlmostEqual(result["gain"], 0.4, places=5)
        self.assertEqual(result["offset_seconds"], 0.0125)

    def test_unrelated_signal_is_not_a_match(self):
        rng = np.random.default_rng(11)
        self.assertLess(signal_match(rng.normal(size=5000), rng.normal(size=2000))["correlation"], 0.15)

    def test_rejects_truncated_silent_or_invalid_signal(self):
        for recorded, reference in (([1, 2], [1, 2, 3]), ([1, 2, 3], [0, 0]),
                                    ([1, float("nan"), 3], [1, 2]), ([[1, 2]], [1, 2])):
            with self.subTest(recorded=recorded), self.assertRaises(ValueError):
                signal_match(recorded, reference)


if __name__ == "__main__":
    unittest.main()
