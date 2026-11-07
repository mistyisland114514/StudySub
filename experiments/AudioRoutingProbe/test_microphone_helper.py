"""Microphone selection and conversion tests. Never open any audio device."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import numpy as np
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "desktop"))
import audio_helper as helper


class MicrophoneHelperTests(unittest.TestCase):
    def devices(self):
        return [SimpleNamespace(id="physical", name="Microphone array", channels=2, isloopback=False, recorder=Mock()),
                SimpleNamespace(id="virtual", name="CABLE Output", channels=2, isloopback=False, recorder=Mock()),
                SimpleNamespace(id="loop", name="Speakers", channels=2, isloopback=True, recorder=Mock())]

    def test_inputs_enumerates_metadata_without_opening_a_stream(self):
        devices = self.devices()
        soundcard = SimpleNamespace(all_microphones=lambda **kw: devices, default_microphone=lambda: devices[0])
        output = io.StringIO()
        with patch.dict(sys.modules, {"soundcard": soundcard}), patch.object(sys, "argv", ["helper", "inputs"]), redirect_stdout(output):
            self.assertEqual(helper.main(), 0)
        self.assertEqual([d["id"] for d in json.loads(output.getvalue())["inputs"]], ["physical"])
        for device in devices: device.recorder.assert_not_called()

    def test_device_selection_is_exact_and_does_not_fall_back_or_feedback(self):
        devices = self.devices()
        soundcard = SimpleNamespace(all_microphones=lambda **kw: devices)
        self.assertIs(helper.select_microphone(soundcard, "physical"), devices[0])
        for identifier in ("missing", "virtual", "loop"):
            with self.assertRaises(RuntimeError): helper.select_microphone(soundcard, identifier)
        devices[0].channels = 1
        with self.assertRaisesRegex(RuntimeError, "单声道"): helper.select_microphone(soundcard, "physical")
        for device in devices: device.recorder.assert_not_called()

    def test_downmix_preserves_quiet_level_and_clips_only_out_of_range_values(self):
        result = helper.microphone_stereo(np.array([[.001, .001], [2., 2.], [-2., -2.]], dtype=np.float32))
        np.testing.assert_allclose(result, [[.001, .001], [1, 1], [-1, -1]])
        self.assertEqual(result.dtype, np.float32)

    def test_rejects_invalid_or_oversized_capture_blocks(self):
        for samples in ([], [1, 2], np.zeros((0, 2)), np.zeros((1, 0)), [[float("nan"), 0]], np.zeros((9601, 2))):
            with self.subTest(shape=np.asarray(samples).shape), self.assertRaises(RuntimeError): helper.microphone_stereo(samples)


if __name__ == "__main__": unittest.main()
