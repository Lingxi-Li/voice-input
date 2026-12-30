# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Mapping tables and static dictionary loaders for Chinese ITN."""

from __future__ import annotations

import json
import re
from pathlib import Path

_current_dir = Path(__file__).resolve().parent
_units_path = _current_dir / "resources" / "units.json"
_idioms_path = _current_dir / "resources" / "idioms.json"

try:
    with open(_units_path, "r", encoding="utf-8") as _f:
        unit_mapping: dict[str, str | None] = json.load(_f)
except Exception:
    unit_mapping = {}

try:
    with open(_idioms_path, "r", encoding="utf-8") as _f:
        idioms: list[str] = json.load(_f)
except Exception:
    idioms = []

_sorted_units = sorted(unit_mapping.keys(), key=len, reverse=True)
common_units = "|".join(f"{re.escape(u)}" for u in _sorted_units)

num_mapper = {
    "零": "0",
    "一": "1",
    "幺": "1",
    "二": "2",
    "两": "2",
    "三": "3",
    "四": "4",
    "五": "5",
    "六": "6",
    "七": "7",
    "八": "8",
    "九": "9",
    "点": ".",
}

value_mapper = {
    "零": 0,
    "一": 1,
    "幺": 1,
    "二": 2,
    "两": 2,
    "三": 3,
    "四": 4,
    "五": 5,
    "六": 6,
    "七": 7,
    "八": 8,
    "九": 9,
    "十": 10,
    "百": 100,
    "千": 1000,
    "万": 10000,
    "亿": 100000000,
}

# Skip ambiguous expressions containing the approximate quantifier character.
fuzzy_regex = re.compile(r"几")
