from __future__ import annotations

import os

import pytest

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import Qt
from PySide6.QtWidgets import QApplication

from studysub.asr import RecognitionEvent
from studysub.audio.microphone import MicrophoneSource
from studysub.audio.process_loopback import ProcessLoopbackSource
from studysub.desktop import StudySubWindow, _capture_source_options


_APP: QApplication | None = None


@pytest.fixture
def window(monkeypatch: pytest.MonkeyPatch) -> StudySubWindow:
    global _APP
    _APP = QApplication.instance() or QApplication([])
    monkeypatch.setattr(StudySubWindow, "_refresh_devices", lambda self: None)
    monkeypatch.setattr(StudySubWindow, "_model_is_ready", lambda self: False)
    class FakeTranslationService:
        def __init__(self, _factory):
            self.jobs = []
        def submit(self, key, text):
            self.jobs.append((key, text))
            return True
        def drain(self):
            return []
        def close(self):
            pass
    monkeypatch.setattr("studysub.desktop.TranslationService", FakeTranslationService)
    instance = StudySubWindow()
    yield instance
    instance.close()


def test_audio_source_selector_includes_process_capture(window: StudySubWindow) -> None:
    options = {
        window._source_combo.itemData(index)
        for index in range(window._source_combo.count())
    }
    assert options == {"loopback", "microphone", "process"}


def test_main_window_has_studysub_application_icon(window: StudySubWindow) -> None:
    assert not window.windowIcon().isNull()


def test_microphone_capture_uses_single_stronger_channel() -> None:
    options = _capture_source_options(MicrophoneSource, "mic-id")
    assert options == {"device_id": "mic-id", "sample_rate": 48_000, "block_size": 2_048, "channels": [0]}


def test_loopback_capture_keeps_default_channel_mix() -> None:
    options = _capture_source_options(ProcessLoopbackSource, "pid")
    assert "channels" not in options


def test_refresh_button_has_distinct_hover_and_pressed_styles(window: StudySubWindow) -> None:
    assert window._refresh_button.objectName() == "refreshButton"
    stylesheet = window.styleSheet()
    assert "#refreshButton:hover:enabled" in stylesheet
    assert "#refreshButton:pressed:enabled" in stylesheet


def test_start_forwards_selected_application_pid_to_worker(
    window: StudySubWindow, monkeypatch: pytest.MonkeyPatch
) -> None:
    class Signal:
        def connect(self, _slot) -> None:
            pass

    class FakeWorker:
        def __init__(self, source_type, device_id, _model_dir) -> None:
            self.source_type = source_type
            self.device_id = device_id
            self.status_changed = Signal()
            self.recognition_event = Signal()
            self.level_changed = Signal()
            self.failed = Signal()
            self.finished = Signal()

        def start(self) -> None:
            pass

        def isRunning(self) -> bool:
            return False

    monkeypatch.setattr(window, "_model_is_ready", lambda: True)
    monkeypatch.setattr("studysub.desktop.RecognitionWorker", FakeWorker)
    window._source_combo.setCurrentIndex(2)
    window._device_combo.addItem("Cloud Music.exe · PID 10524", "10524")
    window._source_types = {"process": ProcessLoopbackSource}

    window._start_recognition()

    assert isinstance(window._worker, FakeWorker)
    assert window._worker.source_type is ProcessLoopbackSource
    assert window._worker.device_id == "10524"
    assert "Cloud Music.exe · PID 10524" in window._session_source.text()
    window._on_recognition_event(RecognitionEvent("final", "captured phrase", 0.5, 1.0))
    assert window._active_session is not None
    assert window._active_session.segments[0].original_text == "captured phrase"


def test_clear_history_clears_final_text_without_stopping_recognition(window: StudySubWindow) -> None:
    window._on_recognition_event(RecognitionEvent("final", "first phrase", 0, 1))
    assert window._final_segments == ["first phrase"]

    window._clear_transcript_button.click()

    assert window._final_segments == []
    assert window._transcript.toPlainText() == ""
    window._on_recognition_event(RecognitionEvent("final", "next phrase", 1, 2))
    assert window._transcript.toPlainText() == "next phrase"


def test_clear_during_partial_discards_only_that_segment(window: StudySubWindow) -> None:
    window._on_recognition_event(RecognitionEvent("final", "old phrase", 0, 1))
    window._on_recognition_event(RecognitionEvent("partial", "current phrase", 1, 2))

    window._clear_transcript()
    window._on_recognition_event(RecognitionEvent("partial", "current phrase updated", 1, 3))
    window._on_recognition_event(RecognitionEvent("final", "current phrase updated", 1, 4))
    assert window._transcript.toPlainText() == ""

    window._on_recognition_event(RecognitionEvent("partial", "new phrase", 4, 5))
    window._on_recognition_event(RecognitionEvent("final", "new phrase", 4, 6))
    assert window._transcript.toPlainText() == "new phrase"


def test_finalized_transcript_remains_bounded_to_one_hundred_segments(window: StudySubWindow) -> None:
    for index in range(105):
        text = f"segment {index}"
        window._on_recognition_event(RecognitionEvent("final", text, index, index + 1))

    assert len(window._final_segments) == 100
    assert window._final_segments[0] == "segment 5"
    assert "segment 4" not in window._transcript.toPlainText().splitlines()


def test_history_keeps_full_session_and_original_text_when_corrected(window: StudySubWindow) -> None:
    from studysub.transcript import TranscriptSession

    session = TranscriptSession("指定应用 · Cloud Music.exe · PID 10524")
    session.add_segment(1.0, 2.0, "ASR original")
    window._transcript_sessions.append(session)
    window._refresh_history_list()
    original = window._history_table.item(0, 1)
    assert not (original.flags() & Qt.ItemFlag.ItemIsEditable)

    window._history_table.item(0, 2).setText("corrected text")

    assert session.segments[0].original_text == "ASR original"
    assert session.segments[0].edited_text == "corrected text"
    assert window._selected_session() is session


def test_json_export_worker_writes_editable_session_without_blocking_ui(
    window: StudySubWindow, tmp_path
) -> None:
    import json

    from studysub.transcript import TranscriptSession

    session = TranscriptSession("麦克风 · Microphone")
    session.add_segment(0.0, 1.0, "recognized sentence")
    output = tmp_path / "lecture.json"

    window._write_export(str(output), "json", session)
    assert window._export_worker is not None
    window._export_worker.wait(5_000)
    QApplication.processEvents()

    assert json.loads(output.read_text(encoding="utf-8"))["segments"][0]["original_text"] == "recognized sentence"
    assert window._export_worker is None


def test_live_transcript_copy_button_copies_selected_text_or_all_text(window: StudySubWindow) -> None:
    from PySide6.QtWidgets import QApplication

    window._transcript.setPlainText("Hello English test\nI'm 12 years old")
    cursor = window._transcript.textCursor()
    cursor.movePosition(cursor.MoveOperation.Start)
    cursor.movePosition(cursor.MoveOperation.Right, cursor.MoveMode.KeepAnchor, 5)
    window._transcript.setTextCursor(cursor)
    window._copy_transcript_button.click()
    assert QApplication.clipboard().text() == "Hello"

    window._transcript.moveCursor(window._transcript.textCursor().MoveOperation.End)
    window._copy_transcript_button.click()
    assert QApplication.clipboard().text() == "Hello English test\nI'm 12 years old"


def test_export_directory_is_remembered_in_app_settings(window: StudySubWindow, tmp_path, monkeypatch) -> None:
    from PySide6.QtCore import QSettings

    settings_file = tmp_path / "studysub.ini"
    monkeypatch.setattr(
        StudySubWindow,
        "_export_settings",
        staticmethod(lambda: QSettings(str(settings_file), QSettings.Format.IniFormat)),
    )
    window._remember_export_directory(str(tmp_path / "lecture.txt"))
    assert window._export_path("next.txt") == str(tmp_path / "next.txt")


def test_late_translation_does_not_restore_cleared_or_edited_text(window: StudySubWindow) -> None:
    from studysub.transcript import TranscriptSession
    from studysub.translation import TranslationResult

    session = TranscriptSession("synthetic sample")
    window._active_session = session
    window._transcript_sessions.append(session)
    window._on_recognition_event(RecognitionEvent("final", "Hello", 0, 1))
    segment = session.segments[0]
    window._clear_transcript()
    window._accept_translation(TranslationResult((session, segment), "Hello", "你好"))
    assert window._transcript.toPlainText() == ""
    window._on_recognition_event(RecognitionEvent("final", "New phrase", 1, 2))
    segment = session.segments[0]
    segment.edited_text = "Changed phrase"
    window._accept_translation(TranslationResult((session, segment), "New phrase", "过时译文"))
    assert segment.translation == ""


def test_chinese_edit_is_preserved_when_background_translation_finishes(window: StudySubWindow) -> None:
    from studysub.transcript import TranscriptSession
    from studysub.translation import TranslationResult

    session = TranscriptSession("synthetic sample")
    window._active_session = session
    window._transcript_sessions.append(session)
    window._on_recognition_event(RecognitionEvent("final", "Hello", 0, 1))
    window._refresh_history_list()
    window._history_table.item(0, 3).setText("用户校订")
    segment = session.segments[0]
    window._accept_translation(TranslationResult((session, segment), "Hello", "自动译文"))
    assert segment.translation == "用户校订"
    assert "用户校订" in window._transcript.toPlainText()
