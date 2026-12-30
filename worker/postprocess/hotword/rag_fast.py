# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Integer phoneme encoder used by FastRAG."""

from __future__ import annotations

from collections import defaultdict
from typing import Dict, List

from .algo_calc import SIMILAR_PHONEMES


class PhonemeEncoder:
    """Maps phoneme strings to compact positive integer codes."""

    def __init__(self) -> None:
        self.phoneme_to_code: Dict[str, int] = {}
        self.code_to_phoneme: Dict[int, str] = {}
        self.next_code = 1  # 0 reserved

    def encode(self, phoneme: str) -> int:
        if phoneme not in self.phoneme_to_code:
            self.phoneme_to_code[phoneme] = self.next_code
            self.code_to_phoneme[self.next_code] = phoneme
            self.next_code += 1
        return self.phoneme_to_code[phoneme]

    def encode_sequence(self, phonemes: List[str]) -> List[int]:
        return [self.encode(p) for p in phonemes]

    def get_similar_codes(self, code: int) -> List[int]:
        if not hasattr(self, "_sim_map"):
            self._sim_map: dict[int, list[int]] = defaultdict(list)
            for s_set in SIMILAR_PHONEMES:
                codes = [self.phoneme_to_code[p] for p in s_set if p in self.phoneme_to_code]
                for c1 in codes:
                    for c2 in codes:
                        if c1 != c2:
                            self._sim_map[c1].append(c2)
        return self._sim_map.get(code, [])
