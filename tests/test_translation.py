from threading import Event

import pytest

from studysub.translation import LocalTranslator, TranslationService


def test_missing_local_model_has_actionable_error(tmp_path) -> None:
    with pytest.raises(FileNotFoundError, match="本地英译中模型未安装"):
        LocalTranslator(tmp_path)


def test_background_translation_is_bounded_and_preserves_order_and_context() -> None:
    entered, release = Event(), Event()

    class FakeTranslator:
        def translate(self, text):
            entered.set()
            assert release.wait(2)
            return "中文：" + text

    service = TranslationService(FakeTranslator, capacity=1)
    try:
        assert service.submit("session-one", "first")
        assert entered.wait(2)
        assert service.submit("session-two", "second")
        assert not service.submit("overflow", "third")
        release.set()
        assert service.wait_idle(2)
        results = service.drain()
        assert [(item.key, item.source, item.text) for item in results] == [
            ("session-one", "first", "中文：first"), ("session-two", "second", "中文：second")
        ]
    finally:
        release.set()
        service.close()
    assert not service.submit("closed", "ignored")


def test_translation_failure_is_reported_without_killing_subsequent_jobs() -> None:
    class FakeTranslator:
        def translate(self, text):
            if text == "bad":
                raise RuntimeError("sample failure")
            return "成功"

    service = TranslationService(FakeTranslator)
    try:
        service.submit(1, "bad")
        service.submit(2, "good")
        assert service.wait_idle(2)
        failed, passed = service.drain()
        assert failed.error == "sample failure"
        assert passed.text == "成功"
    finally:
        service.close()
