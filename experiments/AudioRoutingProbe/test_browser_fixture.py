"""Loopback HTTP checks only; no browser, sound device, or microphone opens."""
import http.client
import tempfile
import sys
import threading
import unittest
import wave
from pathlib import Path
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parent))
import browser_fixture


class BrowserFixtureTests(unittest.TestCase):
    def setUp(self):
        self.server, self.url = browser_fixture.make_server(b"synthetic-test-only")
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.path = urlsplit(self.url).path

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()

    def request(self, path, host=None, method="GET"):
        conn = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=2)
        conn.request(method, path, headers={} if host is None else {"Host": host})
        response = conn.getresponse()
        result = response.status, dict(response.getheaders()), response.read()
        conn.close()
        return result

    def test_explicit_page_without_autoplay_or_microphone(self):
        status, headers, body = self.request(self.path)
        self.assertEqual(status, 200)
        self.assertNotIn(b"autoplay", body)
        self.assertEqual(headers["Permissions-Policy"], "microphone=(), camera=()")
        self.assertIn("frame-ancestors 'none'", headers["Content-Security-Policy"])
        self.assertEqual(headers["Cache-Control"], "no-store")

    def test_only_fixed_assets_are_served(self):
        prefix = self.path.rsplit("/", 1)[0] + "/"
        self.assertEqual(self.request(prefix + "target.wav")[2], b"synthetic-test-only")
        self.assertEqual(self.request(prefix + "probe.js")[0], 200)
        for path in ("/", "/target.wav", "/../AGENTS.md", prefix + "../AGENTS.md", self.path + "?file=private"):
            with self.subTest(path=path):
                self.assertEqual(self.request(path)[0], 404)

    def test_rejects_foreign_host(self):
        self.assertEqual(self.request(self.path, "untrusted.example")[0], 403)

    def test_url_is_unique_for_each_server(self):
        other, url = browser_fixture.make_server(b"synthetic-test-only")
        try:
            self.assertNotEqual(urlsplit(self.url).path, urlsplit(url).path)
        finally:
            other.server_close()

    def test_fixed_audio_validation(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent) as folder:
            path = Path(folder) / "target.wav"
            with wave.open(str(path), "wb") as wav:
                wav.setnchannels(1)
                wav.setsampwidth(2)
                wav.setframerate(16000)
                wav.writeframes(b"\0" * 320)
            valid = path.read_bytes()
            self.assertEqual(browser_fixture.read_audio(path), valid)
            path.write_bytes(valid[:-2])
            with self.assertRaisesRegex(ValueError, "truncated"):
                browser_fixture.read_audio(path)
            path.write_bytes(b"\0" * (browser_fixture.MAX_BYTES + 1))
            with self.assertRaisesRegex(ValueError, "oversized"):
                browser_fixture.read_audio(path)

    def test_managed_audio_gate_requires_audio_get(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()
        calls = []
        armed = [False]
        def gate():
            calls.append("audio-request")
            return armed[0]
        self.server, self.url = browser_fixture.make_server(b"synthetic-test-only", gate)
        self.path = urlsplit(self.url).path
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        target = self.path.rsplit("/", 1)[0] + "/target.wav"
        self.assertEqual(self.request(self.path)[0], 200)
        self.assertEqual(self.request(target, method="HEAD")[0], 200)
        self.assertEqual(calls, [])
        self.assertEqual(self.request(target)[0], 503)
        armed[0] = True
        self.assertEqual(self.request(target)[2], b"synthetic-test-only")
        self.assertEqual(len(calls), 2)


if __name__ == "__main__":
    unittest.main()
