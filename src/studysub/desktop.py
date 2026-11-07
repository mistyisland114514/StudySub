"""Windows desktop UI for local lecture audio transcription."""

from __future__ import annotations

import sys
from copy import deepcopy
from datetime import datetime, timezone
from pathlib import Path

import numpy as np
from PySide6.QtCore import QSettings, QStandardPaths, Qt, QThread, QTimer, Signal
from PySide6.QtGui import QFont, QIcon, QKeySequence, QShortcut
from PySide6.QtWidgets import (
    QApplication,
    QComboBox,
    QCheckBox,
    QDialog,
    QFrame,
    QFileDialog,
    QHBoxLayout,
    QLabel,
    QListWidget,
    QMainWindow,
    QMessageBox,
    QPushButton,
    QProgressBar,
    QStackedWidget,
    QTableWidget,
    QTableWidgetItem,
    QTextBrowser,
    QVBoxLayout,
    QWidget,
)

from .asr import RecognitionEvent, sherpa_factory
from .audio import AudioSource, MicrophoneSource, ProcessLoopbackSource, WasapiLoopbackSource
from .desktop_audio import pcm16_mono
from .resources import model_directory, translation_model_directory
from .transcript import TranscriptSegment, TranscriptSession, export_session
from .translation import LocalTranslator, TranslationResult, TranslationService


def _capture_source_options(source_type: type[AudioSource], device_id: str) -> dict[str, object]:
    """Use the stronger first channel for physical stereo microphones."""
    options: dict[str, object] = {"device_id": device_id, "sample_rate": 48_000, "block_size": 2_048}
    if issubclass(source_type, MicrophoneSource):
        # The tested Intel microphone array has one channel about 10x quieter;
        # averaging both attenuates speech. The first channel carried the clear signal.
        options["channels"] = [0]
    return options


class RecognitionWorker(QThread):
    """Capture and transcribe audio away from the Qt user interface thread."""

    status_changed = Signal(str)
    recognition_event = Signal(object)
    level_changed = Signal(float)
    failed = Signal(str)

    def __init__(self, source_type: type[AudioSource], device_id: str, model_dir: Path) -> None:
        super().__init__()
        self._source_type = source_type
        self._device_id = device_id
        self._model_dir = model_dir

    def run(self) -> None:
        source: AudioSource | None = None
        recognizer = None
        try:
            source = self._source_type(**_capture_source_options(self._source_type, self._device_id))
            source.start()
            self.status_changed.emit("正在加载识别模型…")
            recognizer = sherpa_factory(self._model_dir)()
            self.status_changed.emit("正在识别 · 音频仅在本机处理")
            while not self.isInterruptionRequested():
                chunk = source.read()
                pcm16 = pcm16_mono(chunk.samples)
                block = np.frombuffer(pcm16, dtype="<i2").astype(np.float32) / 32768.0
                self.level_changed.emit(float(np.sqrt(np.mean(np.square(block, dtype=np.float64)))))
                for event in recognizer.accept_pcm16(pcm16, chunk.sample_rate):
                    self.recognition_event.emit(event)
            for event in recognizer.finish():
                self.recognition_event.emit(event)
        except Exception as exc:
            self.failed.emit(str(exc))
        finally:
            if source is not None:
                try:
                    source.stop()
                except Exception as exc:
                    self.failed.emit(f"音频设备释放失败：{exc}")
            if recognizer is not None:
                try:
                    recognizer.close()
                except Exception as exc:
                    self.failed.emit(f"识别资源释放失败：{exc}")


class TranscriptExportWorker(QThread):
    """Format and save a transcript away from the UI thread."""

    succeeded = Signal(str)
    failed = Signal(str)

    def __init__(self, path: str, format_name: str, session: TranscriptSession) -> None:
        super().__init__()
        self._path = path
        self._format_name = format_name
        self._session = session

    def run(self) -> None:
        try:
            content = export_session(self._session, self._format_name)
            Path(self._path).write_text(content, encoding="utf-8")
        except Exception as exc:
            self.failed.emit(str(exc))
        else:
            self.succeeded.emit(self._path)


class StudySubWindow(QMainWindow):
    def __init__(self) -> None:
        super().__init__()
        self.setWindowTitle("StudySub · 课堂字幕")
        if getattr(sys, "frozen", False):
            icon_root = Path(getattr(sys, "_MEIPASS", Path(sys.executable).resolve().parent))
            icon_path = icon_root / "studysub.ico"
        else:
            icon_path = Path(__file__).resolve().parents[2] / "packaging" / "assets" / "studysub.ico"
        if icon_path.is_file():
            self.setWindowIcon(QIcon(str(icon_path)))
        self.setMinimumSize(900, 620)
        self.resize(1080, 720)
        self._worker: RecognitionWorker | None = None
        self._source_types: dict[str, type[AudioSource]] = {}
        self._final_segments: list[str] = []
        self._transcript_sessions: list[TranscriptSession] = []
        self._active_session: TranscriptSession | None = None
        self._live_segments: list[TranscriptSegment] = []
        self._partial_text = ""
        self._translation_jobs: set[tuple[int, str]] = set()
        self._translation_backfill = None
        self._translator = TranslationService(lambda: LocalTranslator(translation_model_directory()))
        self._export_worker: TranscriptExportWorker | None = None
        self._current_partial_visible = False
        self._suppress_current_segment = False
        self._worker_failed = False
        self._elapsed_seconds = 0
        self._elapsed_timer = QTimer(self)
        self._elapsed_timer.setInterval(1_000)
        self._elapsed_timer.timeout.connect(self._update_elapsed_time)

        self.setStyleSheet(STYLE_SHEET)
        shell = QWidget()
        shell_layout = QHBoxLayout(shell)
        shell_layout.setContentsMargins(0, 0, 0, 0)
        shell_layout.setSpacing(0)
        shell_layout.addWidget(self._make_sidebar())
        shell_layout.addWidget(self._make_content(), 1)
        self.setCentralWidget(shell)
        self._refresh_devices()
        self._translation_timer = QTimer(self)
        self._translation_timer.setInterval(100)
        self._translation_timer.timeout.connect(self._poll_translations)
        self._translation_timer.start()

    def _make_sidebar(self) -> QWidget:
        sidebar = QFrame()
        sidebar.setObjectName("sidebar")
        sidebar.setFixedWidth(220)
        layout = QVBoxLayout(sidebar)
        layout.setContentsMargins(22, 28, 18, 22)
        layout.setSpacing(10)

        brand = QHBoxLayout()
        mark = QLabel("S")
        mark.setObjectName("brandMark")
        mark.setAlignment(Qt.AlignmentFlag.AlignCenter)
        mark.setFixedSize(38, 38)
        brand.addWidget(mark)
        name = QLabel("StudySub")
        name.setObjectName("brandName")
        brand.addWidget(name)
        brand.addStretch(1)
        layout.addLayout(brand)
        layout.addSpacing(34)

        nav_caption = QPushButton("◉   实时字幕")
        nav_caption.setObjectName("navActive")
        nav_caption.setEnabled(False)
        layout.addWidget(nav_caption)
        self._settings_button = QPushButton("⚙   设置")
        self._settings_button.setObjectName("navButton")
        self._settings_button.clicked.connect(lambda: self._pages.setCurrentIndex(1))
        layout.addWidget(self._settings_button)
        self._history_button = QPushButton("▤   历史与导出")
        self._history_button.setObjectName("navButton")
        self._history_button.clicked.connect(self._show_history)
        layout.addWidget(self._history_button)
        layout.addStretch(1)

        privacy_card = QFrame()
        privacy_card.setObjectName("privacyCard")
        privacy_layout = QVBoxLayout(privacy_card)
        privacy_layout.setContentsMargins(12, 13, 12, 13)
        privacy_layout.setSpacing(5)
        privacy_title = QLabel("◈  本地隐私")
        privacy_title.setObjectName("privacyTitle")
        privacy_detail = QLabel("课堂声音只在这台电脑处理，不录音、不上传。")
        privacy_detail.setObjectName("privacyText")
        privacy_detail.setWordWrap(True)
        privacy_layout.addWidget(privacy_title)
        privacy_layout.addWidget(privacy_detail)
        layout.addWidget(privacy_card)

        version = QLabel("StudySub · 本机模式")
        version.setObjectName("sidebarFooter")
        layout.addWidget(version)
        return sidebar

    def _make_content(self) -> QWidget:
        content = QWidget()
        content.setObjectName("content")
        layout = QVBoxLayout(content)
        layout.setContentsMargins(34, 28, 34, 26)
        layout.setSpacing(20)

        header = QHBoxLayout()
        titles = QVBoxLayout()
        eyebrow = QLabel("专注听课，字幕随行")
        eyebrow.setObjectName("eyebrow")
        self._title = QLabel("课堂字幕")
        self._title.setObjectName("pageTitle")
        self._subtitle = QLabel("选择音频来源，StudySub 会在本机实时转写英语内容。")
        self._subtitle.setObjectName("pageSubtitle")
        titles.addWidget(eyebrow)
        titles.addWidget(self._title)
        titles.addWidget(self._subtitle)
        header.addLayout(titles)
        header.addStretch(1)
        self._model_badge = QLabel("●  本地模型就绪" if self._model_is_ready() else "●  缺少本地模型")
        self._model_badge.setObjectName("readyBadge" if self._model_is_ready() else "warningBadge")
        header.addWidget(self._model_badge, 0, Qt.AlignmentFlag.AlignTop)
        layout.addLayout(header)

        self._pages = QStackedWidget()
        self._pages.addWidget(self._make_caption_page())
        self._pages.addWidget(self._make_settings_page())
        self._pages.addWidget(self._make_history_page())
        layout.addWidget(self._pages, 1)
        return content

    def _make_caption_page(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(16)

        controls = QFrame()
        controls.setObjectName("card")
        controls_layout = QHBoxLayout(controls)
        controls_layout.setContentsMargins(20, 15, 20, 15)
        controls_layout.setSpacing(12)

        source_column = QVBoxLayout()
        source_label = QLabel("音频来源")
        source_label.setObjectName("fieldLabel")
        self._source_combo = QComboBox()
        self._source_combo.addItem("电脑正在播放的声音", "loopback")
        self._source_combo.addItem("麦克风", "microphone")
        self._source_combo.addItem("指定应用", "process")
        self._source_combo.setItemData(
            self._source_combo.count() - 1,
            "只捕获所选应用及其子进程；浏览器标签页不能单独区分。",
            Qt.ItemDataRole.ToolTipRole,
        )
        self._source_combo.currentIndexChanged.connect(self._refresh_devices)
        source_column.addWidget(source_label)
        source_column.addWidget(self._source_combo)
        controls_layout.addLayout(source_column, 3)

        device_column = QVBoxLayout()
        device_label = QLabel("设备")
        device_label.setObjectName("fieldLabel")
        self._device_combo = QComboBox()
        device_column.addWidget(device_label)
        device_column.addWidget(self._device_combo)
        controls_layout.addLayout(device_column, 4)

        self._refresh_button = QPushButton("刷新")
        self._refresh_button.setObjectName("refreshButton")
        self._refresh_button.clicked.connect(self._refresh_devices)
        controls_layout.addWidget(self._refresh_button, 0, Qt.AlignmentFlag.AlignBottom)

        self._start_button = QPushButton("开始识别")
        self._start_button.setObjectName("primaryButton")
        self._start_button.clicked.connect(self._start_recognition)
        controls_layout.addWidget(self._start_button, 0, Qt.AlignmentFlag.AlignBottom)

        self._stop_button = QPushButton("停止")
        self._stop_button.setObjectName("secondaryButton")
        self._stop_button.setEnabled(False)
        self._stop_button.clicked.connect(self._stop_recognition)
        controls_layout.addWidget(self._stop_button, 0, Qt.AlignmentFlag.AlignBottom)
        layout.addWidget(controls)

        state_row = QHBoxLayout()
        self._status_dot = QLabel("●")
        self._status_dot.setObjectName("statusDot")
        self._status = QLabel("准备就绪")
        self._status.setObjectName("statusText")
        state_row.addWidget(self._status_dot)
        state_row.addWidget(self._status)
        state_row.addStretch(1)
        self._timer = QLabel("00:00")
        self._timer.setObjectName("timer")
        state_row.addWidget(self._timer)
        layout.addLayout(state_row)

        transcript_card = QFrame()
        transcript_card.setObjectName("card")
        transcript_layout = QVBoxLayout(transcript_card)
        transcript_layout.setContentsMargins(23, 20, 23, 18)
        transcript_layout.setSpacing(12)
        transcript_header = QHBoxLayout()
        transcript_title = QLabel("实时转写")
        transcript_title.setObjectName("sectionTitle")
        language_tag = QLabel("EN / 中")
        language_tag.setObjectName("languageTag")
        self._session_source = QLabel("音源：尚未开始")
        self._session_source.setObjectName("footnote")
        self._clear_transcript_button = QPushButton("清空历史")
        self._clear_transcript_button.setObjectName("secondaryButton")
        self._clear_transcript_button.setToolTip("清除本次识别已显示的转写内容；不会停止音频采集")
        self._clear_transcript_button.clicked.connect(self._clear_transcript)
        transcript_header.addWidget(transcript_title)
        transcript_header.addStretch(1)
        transcript_header.addWidget(self._session_source)
        transcript_header.addWidget(self._clear_transcript_button)
        transcript_header.addWidget(language_tag)
        transcript_layout.addLayout(transcript_header)

        self._transcript = QTextBrowser()
        self._transcript.setObjectName("transcript")
        self._transcript.setOpenExternalLinks(False)
        self._transcript.setPlaceholderText("开始识别后，课堂英语内容会显示在这里。")
        self._copy_transcript_button = QPushButton("复制文本")
        self._copy_transcript_button.setObjectName("secondaryButton")
        self._copy_transcript_button.setToolTip("复制选中的文字；未选择时复制全部实时转写")
        self._copy_transcript_button.clicked.connect(self._copy_transcript)
        transcript_header.insertWidget(transcript_header.count() - 1, self._copy_transcript_button)
        self._copy_shortcut = QShortcut(QKeySequence.StandardKey.Copy, self._transcript)
        self._copy_shortcut.setContext(Qt.ShortcutContext.WidgetWithChildrenShortcut)
        self._copy_shortcut.activated.connect(self._copy_transcript)
        transcript_layout.addWidget(self._transcript, 1)

        self._level = QProgressBar()
        self._level.setObjectName("levelMeter")
        self._level.setRange(0, 100)
        self._level.setTextVisible(False)
        self._level.setFixedHeight(5)
        self._level.setValue(0)
        transcript_layout.addWidget(self._level)
        layout.addWidget(transcript_card, 1)

        self._translation_enabled = QCheckBox("本地英译中 · 句段结束后显示中文")
        self._translation_enabled.setChecked(True)
        self._translation_enabled.toggled.connect(self._on_translation_toggled)
        layout.addWidget(self._translation_enabled)
        self._translation_status = QLabel("翻译仅在本机运行；识别错误和专业词译法可在历史中校订。")
        self._translation_status.setObjectName("footnote")
        layout.addWidget(self._translation_status)
        return page

    def _make_history_page(self) -> QWidget:
        page = QWidget()
        layout = QHBoxLayout(page)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(14)
        sessions_card = QFrame()
        sessions_card.setObjectName("card")
        sessions_layout = QVBoxLayout(sessions_card)
        sessions_layout.addWidget(QLabel("本次运行中的会话"))
        self._history_list = QListWidget()
        self._history_list.currentRowChanged.connect(self._show_session)
        sessions_layout.addWidget(self._history_list, 1)
        self._delete_session_button = QPushButton("删除所选会话")
        self._delete_session_button.setObjectName("secondaryButton")
        self._delete_session_button.clicked.connect(self._delete_selected_session)
        sessions_layout.addWidget(self._delete_session_button)
        layout.addWidget(sessions_card, 1)

        transcript_card = QFrame()
        transcript_card.setObjectName("card")
        transcript_layout = QVBoxLayout(transcript_card)
        self._history_session_title = QLabel("选择一个会话查看和校订")
        self._history_session_title.setObjectName("sectionTitle")
        transcript_layout.addWidget(self._history_session_title)
        self._history_table = QTableWidget(0, 4)
        self._history_table.setHorizontalHeaderLabels(["时间", "ASR 原文", "英文校订", "中文译文（可编辑）"])
        self._history_table.horizontalHeader().setStretchLastSection(True)
        self._history_table.setColumnWidth(0, 95)
        self._history_table.setColumnWidth(1, 230)
        self._history_table.setWordWrap(True)
        self._history_table.itemChanged.connect(self._on_history_item_changed)
        transcript_layout.addWidget(self._history_table, 1)
        self._translate_session_button = QPushButton("补全所选会话中文")
        self._translate_session_button.setObjectName("secondaryButton")
        self._translate_session_button.clicked.connect(self._translate_selected_session)
        transcript_layout.addWidget(self._translate_session_button)
        export_row = QHBoxLayout()
        self._export_txt_button = QPushButton("导出所选 TXT")
        self._export_md_button = QPushButton("导出所选 Markdown")
        self._export_subtitle_button = QPushButton("导出所选 SRT/VTT")
        self._export_json_button = QPushButton("保存所选会话 JSON")
        self._export_buttons = [self._export_txt_button, self._export_md_button, self._export_subtitle_button, self._export_json_button]
        for button in self._export_buttons:
            button.setObjectName("secondaryButton")
            export_row.addWidget(button)
        self._export_txt_button.clicked.connect(lambda: self._export_selected("txt"))
        self._export_md_button.clicked.connect(lambda: self._export_selected("md"))
        self._export_subtitle_button.clicked.connect(self._choose_subtitle_export)
        self._export_json_button.clicked.connect(lambda: self._export_selected("json"))
        transcript_layout.addLayout(export_row)
        privacy_note = QLabel("历史仅在内存中。导出包含当时已完成的中文；请先等待翻译完成。关闭应用会清除未导出的会话。")
        privacy_note.setWordWrap(True)
        privacy_note.setObjectName("footnote")
        transcript_layout.addWidget(privacy_note)
        layout.addWidget(transcript_card, 3)
        return page

    def _show_history(self) -> None:
        self._pages.setCurrentIndex(2)
        self._refresh_history_list()

    def _refresh_history_list(self) -> None:
        selected = self._history_list.currentRow()
        self._history_list.blockSignals(True)
        self._history_list.clear()
        for session in self._transcript_sessions:
            stamp = session.started_at.astimezone().strftime("%Y-%m-%d %H:%M")
            self._history_list.addItem(f"{stamp} · {session.source_label} · {len(session.segments)} 句")
        self._history_list.blockSignals(False)
        if self._transcript_sessions:
            row = min(max(selected, 0), len(self._transcript_sessions) - 1)
            self._history_list.setCurrentRow(row)
        else:
            self._show_session(-1)

    def _show_session(self, row: int) -> None:
        session = self._transcript_sessions[row] if 0 <= row < len(self._transcript_sessions) else None
        self._history_table.setRowCount(0)
        if session is None:
            self._history_session_title.setText("选择一个会话查看和校订")
            return
        self._history_session_title.setText(f"{session.source_label} · {len(session.segments)} 句")
        self._history_table.blockSignals(True)
        for segment in session.segments:
            row_index = self._history_table.rowCount()
            self._history_table.insertRow(row_index)
            self._history_table.setItem(row_index, 0, QTableWidgetItem(self._format_segment_time(segment.start_seconds)))
            original = QTableWidgetItem(segment.original_text)
            original.setFlags(original.flags() & ~Qt.ItemFlag.ItemIsEditable)
            self._history_table.setItem(row_index, 1, original)
            self._history_table.setItem(row_index, 2, QTableWidgetItem(segment.text))
            self._history_table.setItem(row_index, 3, QTableWidgetItem(segment.translation))
        self._history_table.blockSignals(False)

    def _on_history_item_changed(self, item: QTableWidgetItem) -> None:
        if item.column() not in (2, 3):
            return
        row = self._history_list.currentRow()
        if 0 <= row < len(self._transcript_sessions) and item.row() < len(self._transcript_sessions[row].segments):
            segment = self._transcript_sessions[row].segments[item.row()]
            if item.column() == 2:
                segment.edited_text = None if item.text() == segment.original_text else item.text()
                segment.translated_text = None
                segment.edited_translation = None
                segment.translation_source = None
                self._queue_translation(self._transcript_sessions[row], segment)
                self._history_table.blockSignals(True)
                self._history_table.item(item.row(), 3).setText("")
                self._history_table.blockSignals(False)
            else:
                segment.edited_translation = item.text()
                segment.translation_source = segment.text
            self._render_live_transcript()

    def _queue_translation(self, session: TranscriptSession, segment: TranscriptSegment) -> None:
        key = (id(segment), segment.text)
        if not self._translation_enabled.isChecked() or not segment.text.strip() or key in self._translation_jobs:
            return
        if self._translator.submit((session, segment), segment.text):
            self._translation_jobs.add(key)
            self._translation_status.setText(f"本地翻译中 · 待完成 {len(self._translation_jobs)} 句")
        else:
            self._translation_status.setText("翻译队列已满；英文识别继续，可稍后在历史中补全中文。")

    def _poll_translations(self) -> None:
        for result in self._translator.drain():
            self._accept_translation(result)
        if self._translation_backfill is not None:
            session, segments = self._translation_backfill
            if not any(item is session for item in self._transcript_sessions):
                self._translation_backfill = None
                return
            while len(self._translation_jobs) < 8:
                segment = next(segments, None)
                if segment is None:
                    self._translation_backfill = None
                    break
                if not segment.translation:
                    self._queue_translation(session, segment)

    def _accept_translation(self, result: TranslationResult) -> None:
        if result.key is None:
            self._translation_preview_button.setEnabled(True)
            self._translation_preview.setText(
                "示例翻译失败：" + result.error if result.error else result.source + "\n\n" + result.text
            )
            return
        session, segment = result.key
        self._translation_jobs.discard((id(segment), result.source))
        if not any(item is session for item in self._transcript_sessions):
            if not self._translation_jobs:
                self._translation_status.setText("翻译队列已清空")
            return
        if not any(item is segment for item in session.segments) or segment.text != result.source:
            if not self._translation_jobs:
                self._translation_status.setText("旧句段翻译已忽略；当前文本保持不变")
            return
        if result.error:
            self._translation_status.setText("中文翻译失败：" + result.error)
            return
        segment.translated_text = result.text
        segment.translation_source = result.source
        self._translation_status.setText(
            f"本地翻译中 · 待完成 {len(self._translation_jobs)} 句" if self._translation_jobs else "中文已更新 · 可在历史中校订并双语导出"
        )
        self._render_live_transcript()
        if self._selected_session() is session:
            for row, item in enumerate(session.segments):
                if item is segment:
                    cell = self._history_table.item(row, 3)
                    if cell is not None:
                        self._history_table.blockSignals(True)
                        cell.setText(segment.translation)
                        self._history_table.blockSignals(False)
                    break

    def _on_translation_toggled(self, enabled: bool) -> None:
        self._render_live_transcript()
        self._translation_status.setText("英译中已开启，后续完整句段会自动翻译。" if enabled else "英译中已暂停；英文识别继续。")

    def _translate_selected_session(self) -> None:
        session = self._selected_session()
        if session is None:
            return
        self._translation_enabled.setChecked(True)
        self._translation_backfill = (session, iter(session.segments))
        self._poll_translations()

    @staticmethod
    def _format_segment_time(seconds: float) -> str:
        total = max(0, int(seconds))
        return f"{total // 3600:02}:{(total % 3600) // 60:02}:{total % 60:02}"

    def _selected_session(self) -> TranscriptSession | None:
        row = self._history_list.currentRow()
        return self._transcript_sessions[row] if 0 <= row < len(self._transcript_sessions) else None

    def _delete_selected_session(self) -> None:
        row = self._history_list.currentRow()
        if 0 <= row < len(self._transcript_sessions):
            if self._transcript_sessions[row] is self._active_session and self._worker is not None and self._worker.isRunning():
                self._status.setText("请先停止当前识别，再删除这个会话")
                return
            removed = self._transcript_sessions.pop(row)
            if removed is self._active_session:
                self._active_session = None
                self._final_segments.clear()
                self._live_segments.clear()
                self._partial_text = ""
                self._transcript.clear()
            self._refresh_history_list()

    def _choose_subtitle_export(self) -> None:
        session = self._selected_session()
        if session is None:
            return
        dialog = QFileDialog(
            self,
            "导出字幕",
            self._export_path("studysub-subtitles.srt"),
            "SRT 字幕 (*.srt);;WebVTT 字幕 (*.vtt)",
        )
        dialog.setAcceptMode(QFileDialog.AcceptMode.AcceptSave)
        dialog.setFileMode(QFileDialog.FileMode.AnyFile)
        dialog.setDefaultSuffix("srt")
        if dialog.exec() != QDialog.DialogCode.Accepted:
            return
        path = dialog.selectedFiles()[0]
        self._remember_export_directory(path)
        selected_filter = dialog.selectedNameFilter()
        if path:
            fmt = "vtt" if selected_filter.startswith("WebVTT") or path.lower().endswith(".vtt") else "srt"
            expected_suffix = f".{fmt}"
            if Path(path).suffix.lower() != expected_suffix:
                path = str(Path(path).with_suffix(expected_suffix))
            self._write_export(path, fmt, session)

    def _export_selected(self, fmt: str) -> None:
        session = self._selected_session()
        if session is None:
            return
        suffix = fmt
        dialog = QFileDialog(
            self,
            "导出转写",
            self._export_path(f"studysub-transcript.{suffix}"),
            f"{suffix.upper()} 文件 (*.{suffix})",
        )
        dialog.setAcceptMode(QFileDialog.AcceptMode.AcceptSave)
        dialog.setFileMode(QFileDialog.FileMode.AnyFile)
        dialog.setDefaultSuffix(suffix)
        if dialog.exec() == QDialog.DialogCode.Accepted and dialog.selectedFiles():
            path = dialog.selectedFiles()[0]
            self._remember_export_directory(path)
            expected_suffix = f".{suffix}"
            if Path(path).suffix.lower() != expected_suffix:
                path = str(Path(path).with_suffix(expected_suffix))
            self._write_export(path, fmt, session)

    @staticmethod
    def _export_settings() -> QSettings:
        return QSettings(QSettings.Format.NativeFormat, QSettings.Scope.UserScope, "StudySub", "StudySub")

    def _export_path(self, filename: str) -> str:
        settings = self._export_settings()
        previous = settings.value("export_directory", "", str)
        if previous and Path(previous).is_dir():
            directory = Path(previous)
        else:
            directory = Path(QStandardPaths.writableLocation(QStandardPaths.StandardLocation.DesktopLocation))
        return str(directory / filename)

    def _remember_export_directory(self, path: str) -> None:
        if path:
            self._export_settings().setValue("export_directory", str(Path(path).parent))

    def _copy_transcript(self) -> None:
        cursor = self._transcript.textCursor()
        text = (
            cursor.selectedText().replace("\u2029", "\n")
            if cursor.hasSelection()
            else self._transcript.toPlainText()
        )
        if text:
            QApplication.clipboard().setText(text)
            self._status.setText("转写文本已复制到剪贴板")

    def _write_export(self, path: str, fmt: str, session: TranscriptSession) -> None:
        if self._export_worker is not None and self._export_worker.isRunning():
            return
        self._status.setText("正在准备导出…")
        for button in self._export_buttons:
            button.setEnabled(False)
        self._export_worker = TranscriptExportWorker(path, fmt, deepcopy(session))
        self._export_worker.succeeded.connect(self._on_export_succeeded)
        self._export_worker.failed.connect(self._on_export_failed)
        self._export_worker.finished.connect(self._finish_export)
        self._export_worker.start()

    def _on_export_succeeded(self, path: str) -> None:
        self._status.setText(f"导出完成：{path}")

    def _on_export_failed(self, message: str) -> None:
        self._status.setText(f"导出失败：{message}")
        QMessageBox.critical(self, "导出失败", message)

    def _finish_export(self) -> None:
        for button in self._export_buttons:
            button.setEnabled(True)
        self._export_worker = None

    def _make_settings_page(self) -> QWidget:
        page = QFrame()
        page.setObjectName("card")
        layout = QVBoxLayout(page)
        layout.setContentsMargins(24, 22, 24, 22)
        heading = QLabel("设置")
        heading.setObjectName("sectionTitle")
        details = QLabel(
            "本地识别模型：英语流式 Zipformer（int8）\n"
            "模型文件夹：" + str(model_directory()) + "\n\n"
            "本地翻译：Argos / OPUS-MT 英译中（CPU int8）\n"
            "翻译只在句段结束后生成，专业术语可能需要人工校订。\n"
            "模型署名：Jörg Tiedemann、Santhosh Thottingal · CC BY 4.0\n\n"
            "浏览器扩展可从 Edge 侧栏启动相同的本地识别核心。\n"
            "扩展需要安装 Native Messaging 组件；在安装向导完成前，\n"
            "请勿手动更改注册表。"
        )
        details.setObjectName("settingsText")
        details.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse)
        details.setWordWrap(True)
        back = QPushButton("返回实时字幕")
        back.setObjectName("secondaryButton")
        back.setFixedWidth(150)
        back.clicked.connect(lambda: self._pages.setCurrentIndex(0))
        layout.addWidget(heading)
        layout.addSpacing(14)
        layout.addWidget(details)
        self._translation_preview_button = QPushButton("试译示例（无需录音）")
        self._translation_preview_button.setObjectName("secondaryButton")
        self._translation_preview_button.clicked.connect(self._preview_translation)
        layout.addWidget(self._translation_preview_button, 0, Qt.AlignmentFlag.AlignLeft)
        self._translation_preview = QLabel("点击后会在本机翻译一条固定的英文示例，检查翻译组件是否就绪。")
        self._translation_preview.setWordWrap(True)
        self._translation_preview.setTextFormat(Qt.TextFormat.PlainText)
        self._translation_preview.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse)
        layout.addWidget(self._translation_preview)
        layout.addStretch(1)
        layout.addWidget(back, 0, Qt.AlignmentFlag.AlignLeft)
        return page

    def _preview_translation(self) -> None:
        source = "A neural network learns patterns from training data."
        if self._translator.submit(None, source):
            self._translation_preview_button.setEnabled(False)
            self._translation_preview.setText("正在本机加载翻译模型并试译…")
        else:
            self._translation_preview.setText("翻译队列繁忙，请稍后重试。")

    def _model_is_ready(self) -> bool:
        root = model_directory()
        return all(
            (root / filename).is_file()
            for filename in (
                "encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
                "decoder-epoch-99-avg-1-chunk-16-left-128.onnx",
                "joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx",
                "tokens.txt",
            )
        )

    def _refresh_devices(self) -> None:
        if not hasattr(self, "_device_combo"):
            return
        source_key = self._source_combo.currentData()
        source_type = {
            "loopback": WasapiLoopbackSource,
            "microphone": MicrophoneSource,
            "process": ProcessLoopbackSource,
        }.get(source_key, MicrophoneSource)
        self._device_combo.clear()
        try:
            devices = source_type.list_devices()
        except Exception as exc:
            self._status.setText(f"读取音频设备失败：{exc}")
            return
        self._source_types = {source_key: source_type}
        for device in devices:
            label = f"{device.name}  ·  {device.channels} 声道"
            self._device_combo.addItem(label, device.id)
        if not devices:
            self._device_combo.addItem("没有找到可用设备", None)

    def _start_recognition(self) -> None:
        if self._worker is not None and self._worker.isRunning():
            return
        if not self._model_is_ready():
            QMessageBox.warning(self, "缺少识别模型", f"没有找到模型文件：\n{model_directory()}")
            return
        source_key = self._source_combo.currentData()
        device_id = self._device_combo.currentData()
        source_type = self._source_types.get(source_key)
        if source_type is None or device_id is None:
            QMessageBox.information(self, "没有可用设备", "请刷新并选择一个可用的音频设备。")
            return
        if self._active_session is not None and self._active_session.ended_at is None:
            self._active_session.ended_at = datetime.now(timezone.utc)
        self._final_segments.clear()
        self._live_segments.clear()
        self._partial_text = ""
        self._current_partial_visible = False
        self._suppress_current_segment = False
        self._worker_failed = False
        self._elapsed_seconds = 0
        self._timer.setText("00:00")
        self._transcript.clear()
        source_label = {
            "loopback": "系统混音",
            "microphone": "麦克风",
            "process": "指定应用",
        }.get(source_key, "音频")
        full_source_label = f"{source_label} · {self._device_combo.currentText()}"
        self._session_source.setText(f"音源：{full_source_label}")
        self._active_session = TranscriptSession(source_label=full_source_label)
        self._transcript_sessions.append(self._active_session)
        self._worker = RecognitionWorker(source_type, device_id, model_directory())
        self._worker.status_changed.connect(self._status.setText)
        self._worker.recognition_event.connect(self._on_recognition_event)
        self._worker.level_changed.connect(self._on_level_changed)
        self._worker.failed.connect(self._on_worker_error)
        self._worker.finished.connect(self._on_worker_finished)
        self._source_combo.setEnabled(False)
        self._device_combo.setEnabled(False)
        self._refresh_button.setEnabled(False)
        self._start_button.setEnabled(False)
        self._stop_button.setEnabled(True)
        self._status.setText("正在启动音频设备…")
        self._status_dot.setObjectName("statusDotActive")
        self._status_dot.style().unpolish(self._status_dot)
        self._status_dot.style().polish(self._status_dot)
        self._worker.start()
        self._elapsed_timer.start()

    def _stop_recognition(self) -> None:
        if self._worker is not None and self._worker.isRunning():
            self._status.setText("正在收尾并释放音频设备…")
            self._stop_button.setEnabled(False)
            self._worker.requestInterruption()

    def _on_recognition_event(self, event: RecognitionEvent) -> None:
        if event.kind == "partial":
            self._current_partial_visible = True
            if self._suppress_current_segment:
                return
            self._partial_text = event.text
        else:
            self._current_partial_visible = False
            if self._suppress_current_segment:
                self._suppress_current_segment = False
                return
            self._final_segments.append(event.text)
            self._partial_text = ""
            if self._active_session is not None:
                segment = self._active_session.add_segment(event.start_seconds, event.end_seconds, event.text)
                self._queue_translation(self._active_session, segment)
            else:
                segment = TranscriptSegment(event.start_seconds, event.end_seconds, event.text)
            self._live_segments.append(segment)
            self._live_segments = self._live_segments[-100:]
            self._final_segments = self._final_segments[-100:]
        self._render_live_transcript()

    def _render_live_transcript(self) -> None:
        rows = [item.bilingual_text if self._translation_enabled.isChecked() else item.text for item in self._live_segments]
        if self._partial_text:
            rows.append(self._partial_text)
        current_cursor = self._transcript.textCursor()
        selection = (current_cursor.position(), current_cursor.anchor()) if current_cursor.hasSelection() else None
        self._transcript.setPlainText("\n\n".join(rows))
        cursor = self._transcript.textCursor()
        if selection:
            limit = max(0, self._transcript.document().characterCount() - 1)
            cursor.setPosition(min(selection[1], limit))
            cursor.setPosition(min(selection[0], limit), cursor.MoveMode.KeepAnchor)
        else:
            cursor.movePosition(cursor.MoveOperation.End)
        self._transcript.setTextCursor(cursor)

    def _clear_transcript(self) -> None:
        self._final_segments.clear()
        self._live_segments.clear()
        self._partial_text = ""
        if self._active_session is not None:
            self._active_session.segments.clear()
        self._transcript.clear()
        self._suppress_current_segment = self._current_partial_visible
        if self._suppress_current_segment:
            self._status.setText("历史已清空；当前这句结束后会显示新内容")

    def _on_level_changed(self, value: float) -> None:
        self._level.setValue(min(100, round(value * 180)))

    def _on_worker_error(self, message: str) -> None:
        self._worker_failed = True
        self._status.setText(message)
        self._status_dot.setObjectName("statusDotError")
        self._status_dot.style().unpolish(self._status_dot)
        self._status_dot.style().polish(self._status_dot)

    def _on_worker_finished(self) -> None:
        self._elapsed_timer.stop()
        self._source_combo.setEnabled(True)
        self._device_combo.setEnabled(True)
        self._refresh_button.setEnabled(True)
        self._start_button.setEnabled(True)
        self._stop_button.setEnabled(False)
        if not self._worker_failed:
            self._status.setText("识别已停止，音频设备已释放")
            self._status_dot.setObjectName("statusDot")
        if self._active_session is not None:
            self._active_session.ended_at = datetime.now(timezone.utc)
        self._status_dot.style().unpolish(self._status_dot)
        self._status_dot.style().polish(self._status_dot)
        self._worker = None

    def _update_elapsed_time(self) -> None:
        self._elapsed_seconds += 1
        minutes, seconds = divmod(self._elapsed_seconds, 60)
        self._timer.setText(f"{minutes:02d}:{seconds:02d}")

    def closeEvent(self, event) -> None:  # noqa: N802 - Qt API name
        self._translation_timer.stop()
        self._translator.close()
        if self._worker is not None and self._worker.isRunning():
            self._worker.requestInterruption()
            self._worker.wait()
        if self._export_worker is not None and self._export_worker.isRunning():
            self._export_worker.wait()
        event.accept()


STYLE_SHEET = """
QMainWindow { background: #f4f6f5; }
#sidebar { background: #152c2b; color: #e9f3ef; }
#brandMark { background: #36a786; color: white; border-radius: 12px; font-size: 21px; font-weight: 700; }
#brandName { color: #f3faf7; font-size: 18px; font-weight: 700; letter-spacing: 0.3px; }
#navButton, #navActive { min-height: 42px; border: 0; border-radius: 10px; text-align: left; padding-left: 13px; font-size: 13px; }
#navButton { background: transparent; color: #bdcec7; }
#navButton:hover { background: #203c39; color: #ffffff; }
#navActive { background: #244d45; color: #b6f0d7; font-weight: 650; }
#privacyCard { background: #1d3935; border: 1px solid #315650; border-radius: 12px; }
#privacyTitle { color: #9ee1c7; font-size: 12px; font-weight: 700; }
#privacyText { color: #c5d9d1; font-size: 11px; }
#sidebarFooter { color: #829d94; font-size: 10px; padding-top: 10px; }
#content { background: #f4f6f5; }
#eyebrow { color: #318d70; font-size: 12px; font-weight: 650; }
#pageTitle { color: #1b302c; font-size: 27px; font-weight: 750; }
#pageSubtitle { color: #74827d; font-size: 12px; }
#readyBadge, #warningBadge { border-radius: 12px; padding: 7px 11px; font-size: 11px; font-weight: 650; }
#readyBadge { color: #28785f; background: #e1f2e9; }
#warningBadge { color: #a05b16; background: #fff0d6; }
#card { background: #ffffff; border: 1px solid #e2e8e4; border-radius: 16px; }
#fieldLabel { color: #697971; font-size: 11px; font-weight: 650; }
QComboBox { min-height: 36px; background: #f7f9f7; border: 1px solid #dce5df; border-radius: 8px; padding: 0 10px; color: #253b34; }
QComboBox::drop-down { border: 0; width: 25px; }
QComboBox QAbstractItemView { background: #ffffff; selection-background-color: #e2f1e9; color: #253b34; }
#primaryButton, #secondaryButton, #refreshButton { min-height: 38px; border-radius: 9px; padding: 0 15px; font-size: 12px; font-weight: 700; }
#primaryButton { background: #238765; color: #ffffff; border: 1px solid #238765; }
#primaryButton:hover:enabled { background: #1a7555; }
#secondaryButton { background: #f1f5f2; color: #355149; border: 1px solid #dce6df; }
#secondaryButton:hover:enabled { background: #e6eee9; }
#secondaryButton:pressed:enabled { background: #d5e2d9; border-color: #aac0b1; padding-top: 2px; }
#refreshButton { background: #f1f5f2; color: #355149; border: 1px solid #d2dfd6; }
#refreshButton:hover:enabled { background: #e1eee6; border-color: #a8c2b1; }
#refreshButton:pressed:enabled { background: #cbded1; border-color: #83a891; padding-top: 2px; }
QPushButton:disabled { color: #9aa7a1; background: #e8ede9; border-color: #e0e6e2; }
#statusDot { color: #92a49b; font-size: 14px; }
#statusDotActive { color: #2ca47c; font-size: 14px; }
#statusDotError { color: #c54b46; font-size: 14px; }
#statusText { color: #62746c; font-size: 11px; }
#timer { color: #50645b; font-family: Consolas, monospace; font-size: 12px; }
#sectionTitle { color: #233a32; font-size: 15px; font-weight: 700; }
#languageTag { color: #42876d; background: #e9f5ee; border-radius: 9px; padding: 5px 9px; font-size: 10px; font-weight: 700; }
#transcript { background: #ffffff; border: 0; color: #283a33; font-size: 16px; selection-background-color: #cceadd; }
#transcript:focus { outline: none; }
#levelMeter { border: 0; border-radius: 2px; background: #edf2ef; }
#levelMeter::chunk { border-radius: 2px; background: #39a881; }
#footnote { color: #94a29b; font-size: 10px; }
#settingsText { color: #62736c; font-size: 12px; line-height: 1.5; }
QMessageBox { background: #f7f9f7; }
QMessageBox QLabel { color: #263a33; }
"""


def main() -> None:
    app = QApplication(sys.argv)
    app.setApplicationName("StudySub")
    app.setFont(QFont("Segoe UI", 10))
    window = StudySubWindow()
    window.show()
    raise SystemExit(app.exec())
