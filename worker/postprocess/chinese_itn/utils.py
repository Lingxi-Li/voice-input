# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Unit stripping and pure-digit conversion helpers for Chinese ITN."""

from __future__ import annotations

import re

from .mappings import common_units, num_mapper, unit_mapping

_UNIT_PATTERN = re.compile(rf"({common_units})$")
_LETTER_PATTERN = re.compile(r"[a-zA-Z]+$")


def strip_unit(original: str) -> tuple[str, str]:
    """Strip a trailing physical unit (if any) and apply its canonical mapping."""
    match = _UNIT_PATTERN.search(original)

    if match:
        unit_cn = match.group(1)
        stripped = original[: match.start()]
        mapped_unit = unit_mapping.get(unit_cn)
        unit = mapped_unit if mapped_unit is not None else unit_cn
    else:
        stripped = original
        unit = ""

    if not unit and stripped:
        letter_match = _LETTER_PATTERN.search(stripped)
        if letter_match:
            unit = letter_match.group()
            stripped = stripped[: letter_match.start()]

    return stripped.strip(), unit


def convert_pure_num(original: str, strict: bool = False) -> str:
    """Convert a pure Chinese digit sequence into Arabic digits."""
    stripped, unit = strip_unit(original)
    if stripped == "一" and not strict:
        return original
    converted = [num_mapper[c] for c in stripped]
    return "".join(converted) + unit
