"""Strict normalized-text checks for the fixed synthetic acceptance fixture."""
from __future__ import annotations

import re
from typing import Any


EXPECTED_SENTENCES = (
    "A neural network learns patterns from training data.",
    "The derivative describes how a function changes.",
    "In this experiment, only the selected application should be recognized.",
)


def _words(value: str) -> list[str]:
    return re.findall(r"[a-z0-9]+", value.casefold())


def check_session_records(records: list[dict[str, Any]]) -> dict[str, Any]:
    """Return complete source/translation gate results for one saved session."""
    source = " ".join(str(row.get("SourceOriginal", "")) for row in records)
    tokens = _words(source)
    sentences = [_words(sentence) for sentence in EXPECTED_SENTENCES]

    def contains(phrase: list[str]) -> bool:
        return any(tokens[index:index + len(phrase)] == phrase for index in range(len(tokens) - len(phrase) + 1))

    sentence_complete = [contains(sentence) for sentence in sentences]
    all_translated = bool(records) and all(
        any("\u4e00" <= char <= "\u9fff" for char in str(row.get("TranslationOriginal", "")))
        for row in records
    )
    return {
        "recordCount": len(records),
        "sentenceComplete": sentence_complete,
        "sourceComplete": len(records) >= 3 and all(sentence_complete),
        "allTranslated": all_translated,
    }
