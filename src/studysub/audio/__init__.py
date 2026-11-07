"""Audio capture sources for the StudySub prototype."""

from .base import AudioChunk, AudioDeviceInfo, AudioSource
from .microphone import MicrophoneSource
from .process_loopback import ProcessLoopbackSource
from .wasapi_loopback import WasapiLoopbackSource

__all__ = [
    "AudioChunk",
    "AudioDeviceInfo",
    "AudioSource",
    "MicrophoneSource",
    "ProcessLoopbackSource",
    "WasapiLoopbackSource",
]
