"""Small, deterministic sentence-case restoration for the uppercase English model."""

from __future__ import annotations

import re


_SPECIAL_CASES = {
    "ai": "AI",
    "api": "API",
    "apis": "APIs",
    "asr": "ASR",
    "cpu": "CPU",
    "css": "CSS",
    "ct": "CT",
    "dna": "DNA",
    "ecg": "ECG",
    "eeg": "EEG",
    "eu": "EU",
    "gpu": "GPU",
    "hiv": "HIV",
    "html": "HTML",
    "http": "HTTP",
    "https": "HTTPS",
    "llm": "LLM",
    "llms": "LLMs",
    "mit": "MIT",
    "mri": "MRI",
    "nasa": "NASA",
    "nlp": "NLP",
    "nus": "NUS",
    "pdf": "PDF",
    "phd": "PhD",
    "ram": "RAM",
    "rna": "RNA",
    "sql": "SQL",
    "stem": "STEM",
    "tts": "TTS",
    "ui": "UI",
    "uk": "UK",
    "un": "UN",
    "unesco": "UNESCO",
    "url": "URL",
    "urls": "URLs",
    "usa": "USA",
    "usb": "USB",
    "ux": "UX",
    "xml": "XML",
    "canvas": "Canvas",
    "chatgpt": "ChatGPT",
    "javascript": "JavaScript",
    "openai": "OpenAI",
    "python": "Python",
    "youtube": "YouTube",
}
_SPECIAL_CASE_PATTERN = re.compile(
    r"(?<![A-Za-z0-9])(" + "|".join(sorted(map(re.escape, _SPECIAL_CASES), key=len, reverse=True)) + r")(?![A-Za-z0-9])",
    re.IGNORECASE,
)


def restore_english_case(text: str) -> str:
    """Convert uppercase ASR text to sentence case and restore known names/acronyms.

    This is deliberately a local formatting heuristic; it does not identify
    arbitrary people, places, or specialized terms.
    """
    text = text.lower()
    text = re.sub(r"(^|[.!?]\s+)([a-z])", lambda match: match.group(1) + match.group(2).upper(), text)
    text = re.sub(r"\bi\b", "I", text)
    return _SPECIAL_CASE_PATTERN.sub(lambda match: _SPECIAL_CASES[match.group(0).lower()], text)
