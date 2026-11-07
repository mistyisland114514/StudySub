"""In-memory transcript sessions and explicit local export formats."""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timezone
import json


@dataclass
class TranscriptSegment:
    start_seconds: float
    end_seconds: float
    original_text: str
    edited_text: str | None = None
    translated_text: str | None = None
    edited_translation: str | None = None
    translation_source: str | None = None

    @property
    def text(self) -> str:
        return self.edited_text if self.edited_text is not None else self.original_text

    @property
    def translation(self) -> str:
        if self.translation_source != self.text:
            return ""
        return self.edited_translation if self.edited_translation is not None else self.translated_text or ""

    @property
    def bilingual_text(self) -> str:
        return self.text + ("\n" + self.translation if self.translation else "")


@dataclass
class TranscriptSession:
    source_label: str
    started_at: datetime = field(default_factory=lambda: datetime.now(timezone.utc))
    ended_at: datetime | None = None
    segments: list[TranscriptSegment] = field(default_factory=list)

    def add_segment(self, start: float, end: float, text: str) -> TranscriptSegment:
        segment = TranscriptSegment(start, end, text)
        self.segments.append(segment)
        return segment


def _timestamp(seconds: float, *, comma: bool = False) -> str:
    total_ms = max(0, round(seconds * 1000))
    hours, remainder = divmod(total_ms, 3_600_000)
    minutes, remainder = divmod(remainder, 60_000)
    secs, millis = divmod(remainder, 1000)
    separator = "," if comma else "."
    return f"{hours:02}:{minutes:02}:{secs:02}{separator}{millis:03}"


def export_session(session: TranscriptSession, format_name: str) -> str:
    """Format a session without modifying it; JSON preserves original and edited text."""
    fmt = format_name.lower().lstrip(".")
    if fmt == "json":
        return json.dumps(
            {
                "source": session.source_label,
                "schema_version": 2,
                "started_at": session.started_at.isoformat(),
                "ended_at": session.ended_at.isoformat() if session.ended_at else None,
                "segments": [
                    {
                        "start_seconds": item.start_seconds,
                        "end_seconds": item.end_seconds,
                        "original_text": item.original_text,
                        "edited_text": item.edited_text,
                        "translated_text": item.translated_text,
                        "edited_translation": item.edited_translation,
                        "translation_source": item.translation_source,
                    }
                    for item in session.segments
                ],
            },
            ensure_ascii=False,
            indent=2,
        )

    header = f"StudySub transcript\nSource: {session.source_label}\nStarted: {session.started_at.astimezone().isoformat()}\n"
    if fmt == "txt":
        rows = [header.rstrip(), ""]
        rows.extend(f"[{_timestamp(item.start_seconds)}] {item.bilingual_text}" for item in session.segments if item.text.strip())
        return "\n".join(rows) + "\n"
    if fmt in {"md", "markdown"}:
        rows = ["# StudySub transcript", "", f"- Source: {session.source_label}", f"- Started: {session.started_at.astimezone().isoformat()}", "", "## Transcript", ""]
        rows.extend(f"- **{_timestamp(item.start_seconds)}** {item.text}" + (f"\n  {item.translation}" if item.translation else "") for item in session.segments if item.text.strip())
        return "\n".join(rows) + "\n"
    if fmt in {"srt", "vtt"}:
        rows = ["WEBVTT", ""] if fmt == "vtt" else []
        visible_segments = [item for item in session.segments if item.text.strip()]
        for index, item in enumerate(visible_segments, start=1):
            start = _timestamp(item.start_seconds, comma=fmt == "srt")
            end = _timestamp(max(item.start_seconds, item.end_seconds), comma=fmt == "srt")
            rows.extend(([str(index)] if fmt == "srt" else []) + [f"{start} --> {end}", item.bilingual_text, ""])
        return "\n".join(rows) + "\n"
    raise ValueError(f"Unsupported transcript export format: {format_name}")
