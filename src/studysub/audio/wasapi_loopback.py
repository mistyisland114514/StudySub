"""Windows WASAPI render-loopback capture using SoundCard's public API."""

from .soundcard_source import SoundCardSource


class WasapiLoopbackSource(SoundCardSource):
    """Capture the mixed audio currently played by a render endpoint."""

    include_loopback = True
    expected_loopback = True