# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Mixed Chinese/English spacing and spelled-acronym normalization."""

from __future__ import annotations

import re
from typing import Match

_EN_IN_ZH_PATTERN = re.compile(
    r"""(?ix)
    ([\u4e00-\u9fa5])?
    (
        [a-z0-9+#]
        [a-z0-9\s'.,!+#/_:@%&?-]*
        [a-z0-9+#%]
        |
        [a-z0-9]
    )
    ([\u4e00-\u9fa5])?
"""
)

# Preserve standalone technical tokens such as C++, C#, and TCP/IP without over-merging.
_SPELLED_ACRONYM = re.compile(r"(?<![\w+#/])[A-Z](?: [A-Z]){2,}(?![\w+#/])")


def _merge_parts(words: list[str]) -> str:
    """Merge fragmented letter/digit tokens emitted by ASR.

    - All single-character tokens or digits -> concatenate ("C O M F Y" -> "COMFY").
    - Single letter + alpha-leading word -> join ("F P16" -> "FP16").
    - Three or more standalone uppercase letters in a sentence -> join ("C R D monitors" -> "CRD monitors").
    """
    if len(words) <= 1:
        return words[0] if words else ""
    if all(len(w) == 1 or w.isdigit() for w in words):
        return "".join(words)
    if len(words) == 2 and len(words[0]) == 1 and words[0].isalpha() and words[1][0].isalpha():
        return words[0] + words[1]
    return _SPELLED_ACRONYM.sub(lambda m: m[0].replace(" ", ""), " ".join(words))


def _replacer(match: Match[str]) -> str:
    left, raw, right = (match.group(i) or "" for i in (1, 2, 3))
    center = _merge_parts(raw.strip().split())
    has_alpha = bool(re.search(r"[a-zA-Z]", center))

    if left and has_alpha:
        left += " "
    if right and has_alpha:
        right = " " + right

    return f"{left}{center}{right}"


def adjust_space(text: str) -> str:
    """Insert spaces between Chinese and Latin text and merge spelled-out uppercase acronyms."""
    for _ in range(3):
        new_text = _EN_IN_ZH_PATTERN.sub(_replacer, text)
        if new_text == text:
            break
        text = new_text
    return text
