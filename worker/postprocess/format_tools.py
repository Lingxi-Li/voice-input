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

# Preserve standalone technical tokens such as C++, C#, and TCP/IP without over-merging,
# while allowing digit-prefixed acronyms such as "3A S R" -> "3ASR" after Chinese ITN.
_SPELLED_ACRONYM = re.compile(r"(?<![A-Za-z_+#/])[A-Z](?: [A-Z]){2,}(?![\w+#/])")
# Inline uppercase+digit technical tokens such as "F P16" -> "FP16" and "F P 32" -> "FP32"
# (excluding adjacent digit pairs such as "A P I 12 34" or 3+ letter codes like "H T T P 404").
_INLINE_UPPER_ALNUM = re.compile(r"(?<![\w+#/])[A-Z] [A-Z]\d+[A-Z0-9]*(?![\w+#/])")
_INLINE_UPPER_PAIR_DIGITS = re.compile(r"(?<![\w+#/])[A-Z] [A-Z] \d+(?![\w+#/]| \d)")


def _is_single_upper(token: str) -> bool:
    return len(token) == 1 and token.isascii() and token.isupper()


def _is_ascii_digits(token: str) -> bool:
    return bool(token) and token.isascii() and token.isdigit()


def _is_upper_alnum(token: str) -> bool:
    return (
        bool(token)
        and token.isascii()
        and token[0].isupper()
        and all(ch.isupper() or ch.isdigit() for ch in token)
    )


def _merge_parts(words: list[str]) -> str:
    """Merge fragmented uppercase acronyms and uppercase+digit tech tokens emitted by ASR.

    - Spelled-out uppercase letters with optional non-adjacent digit tokens
      -> concatenate ("C O M F Y" -> "COMFY", "A P I" -> "API", "F P 32" -> "FP32").
    - Single uppercase letter + uppercase/digit token -> join ("F P16" -> "FP16").
    - Inline uppercase acronyms and uppercase+digit tech tokens in longer spans
      -> join ("C R D monitors" -> "CRD monitors", "use F P16 and F P 32" -> "use FP16 and FP32",
      "A P I 12 34" -> "API 12 34").
    - Separate all-digit sequences ("12 34", "1 2 3"), lowercase words ("a test", "a 1"),
      and standalone "I" followed by ordinary words ("I am", "I think") are never merged.
    """
    if len(words) <= 1:
        return words[0] if words else ""

    if all(_is_single_upper(w) or _is_ascii_digits(w) for w in words):
        has_upper = any(_is_single_upper(w) for w in words)
        has_adjacent_digits = any(
            _is_ascii_digits(words[i]) and _is_ascii_digits(words[i + 1])
            for i in range(len(words) - 1)
        )
        if has_upper and not has_adjacent_digits:
            return "".join(words)

    if len(words) == 2 and _is_single_upper(words[0]) and _is_upper_alnum(words[1]):
        return words[0] + words[1]

    joined = " ".join(words)
    joined = _SPELLED_ACRONYM.sub(lambda m: m[0].replace(" ", ""), joined)
    joined = _INLINE_UPPER_ALNUM.sub(lambda m: m[0].replace(" ", ""), joined)
    joined = _INLINE_UPPER_PAIR_DIGITS.sub(lambda m: m[0].replace(" ", ""), joined)
    return joined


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
