"""Manual M1 audio capture and inspection CLI."""

from __future__ import annotations

import argparse
import logging
import math
import os
import sys
import tempfile
import time
import wave
from pathlib import Path
from typing import Iterable

import numpy as np

from .audio import AudioChunk, AudioSource, MicrophoneSource, WasapiLoopbackSource

logger = logging.getLogger("studysub")
MAX_CAPTURE_DURATION = 3 * 60 * 60


def configure_logging(verbose: bool = False) -> None:
    logging.basicConfig(
        level=logging.DEBUG if verbose else logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
    )


def source_class(source_name: str) -> type[AudioSource]:
    return MicrophoneSource if source_name == "microphone" else WasapiLoopbackSource


def rms(samples: np.ndarray) -> float:
    if samples.size == 0:
        return 0.0
    return float(np.sqrt(np.mean(np.square(samples, dtype=np.float64))))


class _WavStreamWriter:
    def __init__(self, path: Path) -> None:
        self.path = path
        self._wav_file: wave.Wave_write | None = None
        self._temporary_path: Path | None = None
        self._sample_rate: int | None = None
        self._channel_count: int | None = None
        self.frame_count = 0

    def write(self, chunk: AudioChunk) -> None:
        sample_rate = chunk.sample_rate
        if (
            not isinstance(sample_rate, int)
            or isinstance(sample_rate, bool)
            or sample_rate <= 0
        ):
            raise ValueError("Audio chunks must have a positive integer sample rate.")
        samples = np.asarray(chunk.samples)
        if samples.ndim == 1:
            samples = samples[:, np.newaxis]
        if samples.ndim != 2 or samples.shape[0] == 0 or samples.shape[1] == 0:
            raise ValueError("Audio chunks must contain non-empty one- or two-dimensional samples.")
        if not np.issubdtype(samples.dtype, np.number) or np.issubdtype(samples.dtype, np.complexfloating):
            raise ValueError("Audio chunks must contain real numeric samples.")
        if not np.all(np.isfinite(samples)):
            raise ValueError("Audio chunks must contain only finite samples.")
        channel_count = samples.shape[1]
        if self._sample_rate is not None and sample_rate != self._sample_rate:
            raise ValueError("All audio chunks must have the same sample rate.")
        if self._channel_count is not None and channel_count != self._channel_count:
            raise ValueError("All audio chunks must have the same channel count.")
        if self._wav_file is None:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            descriptor, temporary_path = tempfile.mkstemp(
                prefix=f".{self.path.name}.",
                suffix=".tmp",
                dir=self.path.parent,
            )
            os.close(descriptor)
            self._temporary_path = Path(temporary_path)
            self._wav_file = wave.open(str(self._temporary_path), "wb")
            self._wav_file.setnchannels(1)
            self._wav_file.setsampwidth(2)
            self._wav_file.setframerate(sample_rate)
            self._sample_rate = sample_rate
            self._channel_count = channel_count
        mono = np.mean(samples, axis=1, dtype=np.float64)
        np.clip(mono, -1.0, 1.0, out=mono)
        np.multiply(mono, 32767.0, out=mono)
        pcm16 = mono.astype("<i2")
        self._wav_file.writeframesraw(pcm16.tobytes())
        self.frame_count += samples.shape[0]

    def close(self) -> None:
        if self._wav_file is not None:
            self._wav_file.close()
            self._wav_file = None

    def commit(self) -> None:
        self.close()
        if self.frame_count == 0 or self._temporary_path is None:
            raise ValueError("Cannot write an empty WAV recording.")
        self._temporary_path.replace(self.path)
        self._temporary_path = None

    def abort(self) -> None:
        self.close()
        if self._temporary_path is not None:
            self._temporary_path.unlink(missing_ok=True)
            self._temporary_path = None


def write_wav(path: Path, chunks: Iterable[AudioChunk]) -> None:
    writer = _WavStreamWriter(path)
    try:
        for chunk in chunks:
            writer.write(chunk)
        writer.commit()
    except BaseException:
        writer.abort()
        raise


def print_devices(source_type: type[AudioSource]) -> None:
    for index, device in enumerate(source_type.list_devices()):
        line = f"[{index}] name={device.name!r} channels={device.channels} id={device.id}"
        encoding = getattr(sys.stdout, "encoding", None)
        if encoding:
            line = line.encode(encoding, errors="backslashreplace").decode(encoding)
        print(line)


def selected_device_id(source_type: type[AudioSource], index: int | None) -> str | None:
    if index is None:
        return None
    if index < 0:
        raise ValueError(f"Device index {index} is out of range.")
    devices = source_type.list_devices()
    try:
        return devices[index].id
    except IndexError as exc:
        raise ValueError(f"Device index {index} is out of range.") from exc


def positive_int(value: str) -> int:
    parsed = int(value)
    if parsed <= 0:
        raise argparse.ArgumentTypeError("value must be a positive integer")
    return parsed


def positive_duration(value: str) -> float:
    parsed = float(value)
    if not math.isfinite(parsed) or parsed <= 0:
        raise argparse.ArgumentTypeError("duration must be a finite positive number")
    if parsed > MAX_CAPTURE_DURATION:
        raise argparse.ArgumentTypeError("duration must not exceed 3 hours")
    return parsed


def capture(args: argparse.Namespace) -> None:
    source_type = source_class(args.source)
    device_id = selected_device_id(source_type, args.device)
    source = source_type(device_id=device_id, sample_rate=args.sample_rate, block_size=args.block_size)
    wav_writer = _WavStreamWriter(Path(args.wav)) if args.wav else None
    deadline = time.monotonic() + args.duration
    try:
        source.start()
        print(f"Capturing {args.source} for {args.duration:.1f}s. Press Ctrl+C to stop early.")
        while time.monotonic() < deadline:
            chunk = source.read()
            print(f"RMS={rms(chunk.samples):.6f} frames={chunk.frame_count}", flush=True)
            if wav_writer is not None:
                wav_writer.write(chunk)
    except KeyboardInterrupt:
        print("Capture interrupted.")
    except BaseException:
        if wav_writer is not None:
            wav_writer.abort()
        raise
    finally:
        try:
            source.stop()
        except BaseException:
            if wav_writer is not None:
                wav_writer.abort()
            raise
    if wav_writer is not None:
        try:
            wav_writer.commit()
        except BaseException:
            wav_writer.abort()
            raise
        print(f"Saved WAV: {args.wav}")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="StudySub M1 Windows audio capture prototype")
    parser.add_argument("--verbose", action="store_true")
    subparsers = parser.add_subparsers(dest="command", required=True)

    list_parser = subparsers.add_parser("list", help="list available capture devices")
    list_parser.add_argument("source", choices=["microphone", "loopback"])

    capture_parser = subparsers.add_parser("capture", help="capture audio and print RMS")
    capture_parser.add_argument("source", choices=["microphone", "loopback"])
    capture_parser.add_argument("--device", type=int, help="device index from the list command")
    capture_parser.add_argument("--duration", type=positive_duration, default=10.0)
    capture_parser.add_argument("--sample-rate", type=positive_int, default=48_000)
    capture_parser.add_argument("--block-size", type=positive_int, default=2_048)
    capture_parser.add_argument("--wav", type=str, help="optional output WAV path")
    return parser


def main() -> None:
    parser = build_parser()
    args = parser.parse_args()
    configure_logging(args.verbose)
    if args.command == "list":
        print_devices(source_class(args.source))
    else:
        capture(args)


if __name__ == "__main__":
    main()