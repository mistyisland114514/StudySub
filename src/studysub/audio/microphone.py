"""Physical microphone capture using SoundCard/WASAPI."""

from .soundcard_source import SoundCardSource


class MicrophoneSource(SoundCardSource):
    """Capture from a physical microphone, excluding loopback devices."""

    include_loopback = False
    expected_loopback = False