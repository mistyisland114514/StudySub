"""Offline English-Chinese translation with a bounded background work queue."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from queue import Empty, Full, Queue
from threading import Event, Lock, Thread
from typing import Protocol


class Translator(Protocol):
    def translate(self, text: str) -> str: ...


class LocalTranslator:
    """Load the reviewed Argos/OPUS-MT package without network or user caches."""

    def __init__(self, model_dir: Path) -> None:
        required = ("sentencepiece.model", "model/model.bin", "model/config.json", "model/shared_vocabulary.json")
        if not all((model_dir / name).is_file() for name in required):
            raise FileNotFoundError("本地英译中模型未安装，请使用包含翻译模型的 StudySub 完整文件夹。")
        try:
            import ctranslate2
            import sentencepiece
        except ImportError as exc:
            raise RuntimeError("本地翻译依赖缺失，请安装 local-translation 依赖或使用完整桌面版。") from exc
        self._tokenizer = sentencepiece.SentencePieceProcessor(model_file=str(model_dir / "sentencepiece.model"))
        self._engine = ctranslate2.Translator(
            str(model_dir / "model"), device="cpu", compute_type="int8", inter_threads=1, intra_threads=2,
        )

    def translate(self, text: str) -> str:
        text = text.strip()
        if not text:
            return ""
        if len(text) > 8_000:
            raise ValueError("单个翻译句段过长，请分段校订后重试。")
        tokens = self._tokenizer.encode(text, out_type=str)
        # Preserve all input tokens while bounding each decoder request.
        batches = [tokens[index:index + 256] for index in range(0, len(tokens), 256)]
        outputs = self._engine.translate_batch(
            batches, beam_size=2, max_decoding_length=384, replace_unknowns=True, length_penalty=0.2,
        )
        translated = "".join(self._tokenizer.decode(output.hypotheses[0]) for output in outputs).replace("▁", " ").strip()
        if not translated:
            raise RuntimeError("翻译模型未生成文本，请校订英文后重试。")
        return translated


@dataclass(frozen=True)
class TranslationResult:
    key: object
    source: str
    text: str = ""
    error: str = ""


class TranslationService:
    """One lazy CPU worker. Translation cannot block audio capture or the UI."""

    def __init__(self, factory: Callable[[], Translator], on_result: Callable[[TranslationResult], None] | None = None,
                 capacity: int = 32) -> None:
        self._factory = factory
        self._on_result = on_result
        self._jobs: Queue[tuple[object, str]] = Queue(maxsize=capacity)
        self._results: Queue[TranslationResult] = Queue(maxsize=capacity * 2 + 2)
        self._closed = Event()
        self._idle = Event()
        self._idle.set()
        self._lock = Lock()
        self._thread: Thread | None = None

    def submit(self, key: object, text: str) -> bool:
        with self._lock:
            if self._closed.is_set():
                return False
            try:
                self._jobs.put_nowait((key, text))
            except Full:
                return False
            self._idle.clear()
            if self._thread is None:
                self._thread = Thread(target=self._run, daemon=True, name="StudySub-local-translation")
                self._thread.start()
            return True

    def _run(self) -> None:
        translator = None
        load_error = ""
        while not self._closed.is_set():
            try:
                key, source = self._jobs.get(timeout=0.1)
            except Empty:
                continue
            try:
                if translator is None and not load_error:
                    try:
                        translator = self._factory()
                    except Exception as exc:
                        load_error = str(exc)
                if load_error:
                    result = TranslationResult(key, source, error=load_error)
                else:
                    result = TranslationResult(key, source, text=translator.translate(source))
            except Exception as exc:
                result = TranslationResult(key, source, error=str(exc))
            if not self._closed.is_set():
                if self._on_result is not None:
                    try:
                        self._on_result(result)
                    except Exception:
                        self._closed.set()
                else:
                    while not self._closed.is_set():
                        try:
                            self._results.put(result, timeout=0.1)
                            break
                        except Full:
                            continue
            self._jobs.task_done()
            with self._lock:
                if self._jobs.unfinished_tasks == 0:
                    self._idle.set()

    def drain(self) -> list[TranslationResult]:
        results = []
        while True:
            try:
                results.append(self._results.get_nowait())
            except Empty:
                return results

    def wait_idle(self, timeout: float) -> bool:
        return self._idle.wait(timeout)

    def close(self) -> None:
        self._closed.set()
        while True:
            try:
                self._jobs.get_nowait()
                self._jobs.task_done()
            except Empty:
                break
        if self._thread is not None:
            self._thread.join(timeout=2)
        self.drain()
