"""The pipe relay must release exactly the frames provided by the browser."""
import importlib.util
from pathlib import Path
from unittest.mock import patch

import numpy as np
import soundcard.mediafoundation as mediafoundation

spec = importlib.util.spec_from_file_location("relay_under_test", Path(__file__).resolve().parents[1] / "desktop" / "audio_helper.py")
relay = importlib.util.module_from_spec(spec)
spec.loader.exec_module(relay)


def test_exact_frames_across_partial_and_multiple_buffers():
    class Output:
        channelmap = [0, 1]
        def __init__(self):
            self.available = iter([0, 4, 16, 5, 5])
            self.requested = []
            self.released = []
            self.copied = []
        def _render_available_frames(self): return next(self.available)
        def _render_buffer(self, count):
            self.requested.append(count)
            return [bytearray(count * 8)]
        def _render_release(self, count): self.released.append(count)

    class Ffi:
        def memmove(self, dest, src, length):
            assert len(dest) == length
            output.copied.append(length // 8)

    output = Output()
    with patch.object(mediafoundation, "_ffi", Ffi()), patch.object(relay.time, "sleep"):
        relay.play_pipe_samples_exact(output, np.zeros((10, 2), dtype=np.float32))
        relay.play_pipe_samples_exact(output, np.zeros((10, 2), dtype=np.float32))
    assert output.requested == [4, 6, 5, 5]
    assert output.released == output.requested == output.copied
    assert sum(output.released) == 20
