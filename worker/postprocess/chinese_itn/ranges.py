# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Range expression parser for Chinese numerals (e.g., 300~500, 15~16)."""

from __future__ import annotations

from .mappings import _sorted_units, unit_mapping, value_mapper
from .sequence_parser import _BASIC_NUMERIC_TYPES, parse_tokens, tokenize

_ALLOWED_RANGE_TYPES = _BASIC_NUMERIC_TYPES - {"DOT"}


def _strip_physical_unit(text: str) -> tuple[str, str]:
    stripped_text = text
    mapped_unit = ""
    for unit_cn in _sorted_units:
        if text.endswith(unit_cn):
            stripped_text = text[: -len(unit_cn)]
            mapped_unit = unit_mapping.get(unit_cn)
            if mapped_unit is None:
                mapped_unit = unit_cn
            break
    return stripped_text, mapped_unit


def parse_range(text: str) -> str | None:
    """Parse a Chinese range expression into '<start>~<end><unit>', or None if not a range."""
    if "点" in text:
        return None

    stripped_text, mapped_unit = _strip_physical_unit(text)
    if not stripped_text:
        return None

    tokens = tokenize(stripped_text)
    if not tokens:
        return None
    if not all(t.type in _ALLOWED_RANGE_TYPES for t in tokens):
        return None

    runs = []
    current_run = []
    start_idx = -1
    for idx, token in enumerate(tokens):
        if token.type == "DIGIT":
            if not current_run:
                start_idx = idx
            current_run.append(token)
        else:
            if current_run:
                runs.append((start_idx, idx, current_run))
                current_run = []
    if current_run:
        runs.append((start_idx, len(tokens), current_run))

    len2_runs = [run for run in runs if len(run[2]) == 2]
    large_runs = [run for run in runs if len(run[2]) > 2]
    if len(len2_runs) != 1 or len(large_runs) > 0:
        return None

    core_start_idx, core_end_idx, core_tokens = len2_runs[0]
    v1, v2 = core_tokens[0].value, core_tokens[1].value
    if not (v1 < v2 and (v2 - v1 == 1 or (v1 == 3 and v2 == 5))):
        return None

    base_tokens = tokens[:core_start_idx]
    suffix_tokens = tokens[core_end_idx:]

    if not base_tokens:
        if not suffix_tokens:
            return f"{v1}~{v2}{mapped_unit}"

        unit_token = suffix_tokens[0]
        if unit_token.type not in ("TEN", "HUNDRED", "THOUSAND", "TEN_THOUSAND", "HUNDRED_MILLION"):
            return None

        suffix_unit_tokens = suffix_tokens[1:]
        if not all(t.type in ("TEN_THOUSAND", "HUNDRED_MILLION") for t in suffix_unit_tokens):
            return None

        unit = unit_token.char
        suffix_unit = "".join(t.char for t in suffix_unit_tokens)

        if unit == "十":
            return f"{v1 * 10}~{v2 * 10}{suffix_unit}{mapped_unit}"
        if unit in ("万", "亿"):
            return f"{v1}~{v2}{unit}{suffix_unit}{mapped_unit}"
        if unit == "千" and suffix_unit:
            return f"{v1}~{v2}{unit}{suffix_unit}{mapped_unit}"
        mult = unit_token.value
        return f"{v1 * mult}~{v2 * mult}{suffix_unit}{mapped_unit}"

    base_str = "".join(t.char for t in base_tokens)
    try:
        base_vals = parse_tokens(base_tokens)
        if not base_vals or len(base_vals) != 1:
            return None
        base_value = int(base_vals[0])
    except Exception:
        return None

    if suffix_tokens and suffix_tokens[0].type == "TEN":
        suffix_unit_tokens = suffix_tokens[1:]
        if not all(t.type in ("TEN_THOUSAND", "HUNDRED_MILLION") for t in suffix_unit_tokens):
            return None
        multiplier = 10
        suffix_str = "".join(t.char for t in suffix_unit_tokens)
    else:
        if not all(t.type in ("TEN_THOUSAND", "HUNDRED_MILLION") for t in suffix_tokens):
            return None
        last_char = base_str[-1]
        if last_char not in value_mapper:
            return None
        multiplier = value_mapper.get(last_char, 10) // 10
        suffix_str = "".join(t.char for t in suffix_tokens)

    val1 = base_value + v1 * multiplier
    val2 = base_value + v2 * multiplier
    return f"{val1}~{val2}{suffix_str}{mapped_unit}"


def is_range_expression(text: str) -> bool:
    return parse_range(text) is not None


def convert_range_expression(text: str) -> str:
    res = parse_range(text)
    return res if res is not None else text
