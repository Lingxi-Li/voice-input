# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Language identifier mapping for Qwen3-ASR."""

from __future__ import annotations

QWEN_ASR_LANGUAGES: dict[str, str | None] = {
    "auto": None,
    "chinese": "Chinese",
    "english": "English",
    "cantonese": "Cantonese",
    "japanese": "Japanese",
    "korean": "Korean",
    "arabic": "Arabic",
    "german": "German",
    "french": "French",
    "spanish": "Spanish",
    "portuguese": "Portuguese",
    "indonesian": "Indonesian",
    "italian": "Italian",
    "russian": "Russian",
    "thai": "Thai",
    "vietnamese": "Vietnamese",
    "turkish": "Turkish",
    "hindi": "Hindi",
    "malay": "Malay",
    "dutch": "Dutch",
    "swedish": "Swedish",
    "danish": "Danish",
    "finnish": "Finnish",
    "polish": "Polish",
    "czech": "Czech",
    "filipino": "Filipino",
    "persian": "Persian",
    "greek": "Greek",
    "romanian": "Romanian",
    "hungarian": "Hungarian",
    "macedonian": "Macedonian",
}


def get_qwen_language(unified_code: str | None) -> str | None:
    """Convert a unified lowercase language code into Qwen3-ASR's language prompt label."""
    if not unified_code:
        return None
    return QWEN_ASR_LANGUAGES.get(unified_code.strip().lower())
