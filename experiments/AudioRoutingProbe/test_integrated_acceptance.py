"""Verify acceptance rejects incomplete ASR, untranslated rows and distractors."""
import json
from pathlib import Path
import tempfile
import unittest
import zipfile
from xml.sax.saxutils import escape
from integrated_acceptance import verify_exports


class AcceptanceEvidenceTests(unittest.TestCase):
    def fixture(self, folder, *, source=None, translation="神经网络从训练数据学习。"):
        rows = [{"SourceOriginal": source or "A neural network learns. The derivative describes change. Only the selected application is recognized.",
                 "TranslationOriginal": translation}]
        (folder / "browser-test.json").write_text(json.dumps({"Records": rows}), encoding="utf-8")
        for extension in ("md", "txt", "csv"):
            (folder / ("browser-test." + extension)).write_text("Synthetic source and translated content.\n", encoding="utf-8")
        with zipfile.ZipFile(folder / "browser-test.docx", "w") as word:
            word.writestr("word/document.xml", "<document>" + escape(rows[0]["SourceOriginal"] + translation) + "</document>")

    def test_complete_translation_and_word_content_pass(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as name:
            folder = Path(name); self.fixture(folder)
            self.assertTrue(verify_exports(folder)["wordContentVerified"])

    def test_incomplete_start_distractor_or_untranslated_rows_fail(self):
        for source, translation in (
            ("work learns. The derivative describes. The selected application is recognized.", "译文"),
            ("neural network derivative selected application purple elephants", "译文"),
            (None, ""),
        ):
            with self.subTest(source=source), tempfile.TemporaryDirectory(dir=Path(__file__).parent) as name:
                folder = Path(name); self.fixture(folder, source=source, translation=translation)
                with self.assertRaises(RuntimeError): verify_exports(folder)

    def test_word_missing_translation_fails(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as name:
            folder = Path(name); self.fixture(folder)
            with zipfile.ZipFile(folder / "browser-test.docx", "w") as word:
                word.writestr("word/document.xml", "<document>Wrong exported content</document>")
            with self.assertRaisesRegex(RuntimeError, "Word export lacks"): verify_exports(folder)


if __name__ == "__main__": unittest.main()
