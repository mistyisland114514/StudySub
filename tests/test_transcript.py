from __future__ import annotations

from datetime import datetime, timezone
import json

from studysub.transcript import TranscriptSession, export_session


def make_session() -> TranscriptSession:
    session = TranscriptSession("指定应用 · Cloud Music.exe · PID 10524", datetime(2026, 10, 21, tzinfo=timezone.utc))
    session.add_segment(1.25, 2.75, "Original phrase")
    session.segments[0].edited_text = "Corrected phrase"
    return session


def test_text_and_markdown_export_use_edits_and_timestamps() -> None:
    session = make_session()

    plain = export_session(session, "txt")
    markdown = export_session(session, "md")

    assert "[00:00:01.250] Corrected phrase" in plain
    assert "Original phrase" not in plain
    assert "**00:00:01.250** Corrected phrase" in markdown
    assert "Cloud Music.exe" in markdown


def test_json_preserves_original_and_edited_values() -> None:
    data = json.loads(export_session(make_session(), "json"))

    assert data["segments"][0]["original_text"] == "Original phrase"
    assert data["segments"][0]["edited_text"] == "Corrected phrase"


def test_srt_and_vtt_have_standard_timestamp_delimiters() -> None:
    session = make_session()

    assert "00:00:01,250 --> 00:00:02,750" in export_session(session, "srt")
    assert "WEBVTT" in export_session(session, "vtt")
    assert "00:00:01.250 --> 00:00:02.750" in export_session(session, "vtt")


def test_all_exports_include_current_chinese_and_preserve_manual_correction() -> None:
    session = make_session()
    item = session.segments[0]
    item.translated_text = "自动译文"
    item.edited_translation = "校订后的译文"
    item.translation_source = item.text
    for fmt in ("txt", "md", "srt", "vtt"):
        output = export_session(session, fmt)
        assert "Corrected phrase" in output
        assert "校订后的译文" in output
    data = json.loads(export_session(session, "json"))
    assert data["schema_version"] == 2
    assert data["segments"][0]["translated_text"] == "自动译文"
    assert data["segments"][0]["edited_translation"] == "校订后的译文"


def test_export_does_not_pair_stale_translation_with_changed_english() -> None:
    session = make_session()
    item = session.segments[0]
    item.translated_text = "旧译文"
    item.translation_source = item.text
    item.edited_text = "A new sentence"
    assert "旧译文" not in export_session(session, "srt")
