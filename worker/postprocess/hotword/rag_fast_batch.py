# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""RapidFuzz batch-accelerated phoneme candidate retriever with mask-stripping."""

from __future__ import annotations

import logging
import time
from typing import Dict, List, Tuple

import rapidfuzz.distance.OSA as _OSA
import rapidfuzz.fuzz as _fuzz
import rapidfuzz.process as _process

from .algo_phoneme import Phoneme
from .rag_fast import PhonemeEncoder

logger = logging.getLogger(__name__)


class FastRAG:
    """Two-stage RapidFuzz coarse retriever supporting multi-occurrence matches."""

    def __init__(self, threshold: float = 0.6) -> None:
        self.threshold = threshold
        self.encoder = PhonemeEncoder()
        self.hotwords: Dict[Tuple[str, Tuple[int, ...]], List[int]] = {}
        self.hotword_count = 0

    def add_hotwords(self, hotwords: Dict[str, List[List[Phoneme]]]) -> None:
        for hw, phoneme_lists in hotwords.items():
            for phonemes in phoneme_lists:
                if phonemes:
                    phoneme_strs = [p.value for p in phonemes]
                    codes = self.encoder.encode_sequence(phoneme_strs)
                    self.hotwords[(hw, tuple(codes))] = codes
                    self.hotword_count += 1

    def search(self, input_phonemes: List[Phoneme], top_k: int = 0) -> List[Tuple[str, float, int]]:
        """Retrieve candidate (hotword, score, approx_end_idx) tuples."""
        if not input_phonemes or not self.hotwords:
            return []

        phoneme_strs = [p.value for p in input_phonemes]
        input_list = self.encoder.encode_sequence(phoneme_strs)
        pr_cutoff = self.threshold * 100

        t1 = time.perf_counter()
        matches = _process.extract(
            input_list,
            self.hotwords,
            scorer=_fuzz.partial_ratio,
            score_cutoff=pr_cutoff,
            limit=None,
        )
        step1_ms = (time.perf_counter() - t1) * 1000.0

        t2 = time.perf_counter()
        results: list[tuple[str, float, int]] = []
        for _match_val, _score, key in matches:
            hw, hw_tuple = key
            hw_list = list(hw_tuple)
            hw_len = len(hw_list)
            osa_cutoff = int(hw_len * (1 - self.threshold))

            remaining_input = list(input_list)
            while True:
                alignment = _fuzz.partial_ratio_alignment(
                    remaining_input, hw_list, score_cutoff=pr_cutoff
                )
                if alignment is None:
                    break
                if any(remaining_input[idx] == -1 for idx in range(alignment.src_start, alignment.src_end)):
                    break

                aligned = input_list[alignment.src_start : alignment.src_end]
                dist = _OSA.distance(aligned, hw_list, score_cutoff=osa_cutoff)
                if dist <= osa_cutoff:
                    score = 1.0 - (dist / hw_len)
                    end_pos = alignment.src_start + hw_len
                    results.append((hw, round(score, 3), end_pos))

                for idx in range(alignment.src_start, alignment.src_end):
                    remaining_input[idx] = -1

        final: dict[tuple[str, int], tuple[float, int]] = {}
        for hw, score, end_pos in results:
            dedup_key = (hw, end_pos)
            if dedup_key not in final or score > final[dedup_key][0]:
                final[dedup_key] = (score, end_pos)

        ordered = [(hw, score, end_pos) for (hw, _), (score, end_pos) in final.items()]
        ordered.sort(key=lambda x: x[1], reverse=True)
        step2_ms = (time.perf_counter() - t2) * 1000.0

        logger.debug(
            "FastRAG.search: extract=%.2fms (candidates=%d), align=%.2fms (matches=%d)",
            step1_ms,
            len(matches),
            step2_ms,
            len(ordered),
        )

        return ordered if top_k <= 0 else ordered[:top_k]
