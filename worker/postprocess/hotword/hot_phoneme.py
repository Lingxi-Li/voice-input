# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Two-stage phoneme RAG hotword corrector with aliases and context blacklists."""

from __future__ import annotations

import logging
import re
import threading
import time
from typing import Dict, List, NamedTuple, Optional, Set, Tuple

from .algo_calc import fuzzy_substring_search_constrained
from .algo_phoneme import Phoneme, get_phoneme_info
from .rag_fast_batch import FastRAG

logger = logging.getLogger(__name__)

_TOKEN_PATTERN = re.compile(r"[\u4e00-\u9fa5]|[a-zA-Z]+|[0-9]+")


class MatchResult(NamedTuple):
    start: int
    end: int
    score: float
    hotword: str


class CorrectionResult(NamedTuple):
    text: str
    matches: List[Tuple[str, str, float]]
    similars: List[Tuple[str, str, float]]


class PhonemeCorrector:
    """Two-stage phoneme corrector: RapidFuzz coarse retrieval + constrained DP refinement."""

    def __init__(self, threshold: float = 0.85, similar_threshold: Optional[float] = 0.6) -> None:
        self.threshold = threshold
        self.similar_threshold = similar_threshold if similar_threshold is not None else threshold - 0.2

        self.hotwords: Dict[str, List[List[Phoneme]]] = {}
        self.blacklists: Dict[str, Set[str]] = {}
        self._coarse_threshold = min(self.threshold, self.similar_threshold) - 0.1
        self.fast_rag = FastRAG(threshold=self._coarse_threshold)
        self._lock = threading.Lock()

    def update_hotwords(self, hotword_text: str) -> int:
        """Reload hotword definitions (target | alias1 | alias2 ~~~ black1 | black2)."""
        start_time = time.perf_counter()

        lines = [
            line.strip()
            for line in hotword_text.splitlines()
            if line.strip() and not line.strip().startswith("#")
        ]

        new_hotwords: Dict[str, List[List[Phoneme]]] = {}
        new_blacklists: Dict[str, Set[str]] = {}

        for line in lines:
            if "~~~" in line:
                hotword_part, blacklist_part = line.split("~~~", 1)
            else:
                hotword_part, blacklist_part = line, ""

            parts = [p.strip() for p in hotword_part.split("|") if p.strip()]
            if not parts:
                continue
            target = parts[0]

            phoneme_lists: list[list[Phoneme]] = []
            for part in parts:
                phons = get_phoneme_info(part)
                if phons:
                    phoneme_lists.append(phons)

            blacklist_words = {p.strip() for p in blacklist_part.split("|") if p.strip()}
            if phoneme_lists:
                new_hotwords[target] = phoneme_lists
                new_blacklists[target] = blacklist_words

        new_rag = FastRAG(threshold=self._coarse_threshold)
        new_rag.add_hotwords(new_hotwords)

        with self._lock:
            self.hotwords = new_hotwords
            self.blacklists = new_blacklists
            self.fast_rag = new_rag

        logger.info(
            "Loaded %d phoneme hotwords in %.1f ms",
            len(new_hotwords),
            (time.perf_counter() - start_time) * 1000.0,
        )
        return len(new_hotwords)

    def _find_matches(
        self,
        text: str,
        fast_results: List[Tuple[str, float, int]],
        input_processed: List[Tuple],
    ) -> Tuple[List[MatchResult], List[Tuple[str, str, float]]]:
        matches: list[MatchResult] = []
        similars: list[tuple[str, str, float]] = []

        seen_targets: dict[str, list[int]] = {}
        for hw, _fast_score, approx_end_idx in fast_results:
            positions = seen_targets.setdefault(hw, [])
            if not any(abs(approx_end_idx - p) < 5 for p in positions):
                positions.append(approx_end_idx)

        search_threshold = self._coarse_threshold

        for hw, approx_end_indices in seen_targets.items():
            for approx_end_idx in approx_end_indices:
                for hw_phonemes in self.hotwords[hw]:
                    hw_compare = [p.info[:5] for p in hw_phonemes]

                    window_size = len(hw_compare) + 10
                    window_start = max(0, approx_end_idx - window_size)
                    window_end = min(len(input_processed), approx_end_idx + 5)
                    local_input = input_processed[window_start:window_end]

                    found_segments = fuzzy_substring_search_constrained(
                        hw_compare, local_input, threshold=search_threshold
                    )
                    for score, start_phon_idx, end_phon_idx in found_segments:
                        global_start_idx = window_start + start_phon_idx
                        global_end_idx = window_start + end_phon_idx
                        char_start = input_processed[global_start_idx][5]
                        char_end = input_processed[global_end_idx - 1][6]

                        res = MatchResult(char_start, char_end, score, hw)
                        origin_val = text[char_start:char_end]

                        if score >= self.threshold:
                            matches.append(res)
                        if score >= self.similar_threshold:
                            similars.append((origin_val, hw, score))

        final_similars: list[tuple[str, str, float]] = []
        seen_hw: set[str] = set()
        similars.sort(key=lambda x: (x[2], len(x[1])), reverse=True)
        for origin, hw, score in similars:
            if hw not in seen_hw:
                final_similars.append((origin, hw, score))
                seen_hw.add(hw)

        return matches, final_similars

    def _tokenize_semantic_words(self, text: str) -> List[Tuple[str, int, int]]:
        return [(m.group(), m.start(), m.end()) for m in _TOKEN_PATTERN.finditer(text)]

    def _is_blacklisted(
        self,
        text: str,
        m: MatchResult,
        tokens: List[Tuple[str, int, int]],
        window: int,
    ) -> bool:
        hw_blacklist = self.blacklists.get(m.hotword, set())
        if not hw_blacklist:
            return False

        matched_token_indices = [
            idx
            for idx, (_t_val, t_start, t_end) in enumerate(tokens)
            if not (t_end <= m.start or t_start >= m.end)
        ]

        if matched_token_indices:
            t_start_idx = min(matched_token_indices)
            t_end_idx = max(matched_token_indices)
            win_start_token = max(0, t_start_idx - window)
            win_end_token = min(len(tokens), t_end_idx + 1 + window)
            win_start = tokens[win_start_token][1]
            win_end = tokens[win_end_token - 1][2]
        else:
            win_start = max(0, m.start - window)
            win_end = min(len(text), m.end + window)

        context_lower = text[win_start:win_end].lower()
        return any(b_word.lower() in context_lower for b_word in hw_blacklist)

    def _resolve_and_replace(
        self,
        text: str,
        matches: List[MatchResult],
        window: int,
    ) -> Tuple[str, List[Tuple[str, str, float]]]:
        matches.sort(key=lambda x: (x.score, x.end - x.start), reverse=True)

        final_matches: list[MatchResult] = []
        occupied_ranges: list[tuple[int, int]] = []
        tokens = self._tokenize_semantic_words(text)
        blocked_count = 0

        for m in matches:
            if m.score < self.threshold:
                continue

            if self._is_blacklisted(text, m, tokens, window):
                blocked_count += 1
                continue

            if any(not (m.end <= r_start or m.start >= r_end) for r_start, r_end in occupied_ranges):
                continue

            if text[m.start : m.end] != m.hotword:
                final_matches.append(m)
            occupied_ranges.append((m.start, m.end))

        if blocked_count:
            logger.debug("Skipped %d candidate hotword match(es) due to blacklist", blocked_count)

        final_matches.sort(key=lambda x: x.start, reverse=True)
        result_list = list(text)
        for m in final_matches:
            result_list[m.start : m.end] = list(m.hotword)

        return "".join(result_list), [(text[m.start : m.end], m.hotword, m.score) for m in final_matches]

    def correct(self, text: str, k: int = 10, blacklist_window: int = 5) -> CorrectionResult:
        """Apply phoneme-based hotword replacement to text."""
        if not text:
            return CorrectionResult(text=text, matches=[], similars=[])

        with self._lock:
            if not self.hotwords:
                return CorrectionResult(text=text, matches=[], similars=[])

            input_phonemes = get_phoneme_info(text)
            if not input_phonemes:
                return CorrectionResult(text=text, matches=[], similars=[])

            fast_results = self.fast_rag.search(input_phonemes, top_k=0)
            input_processed = [p.info for p in input_phonemes]
            matches, similars = self._find_matches(text, fast_results, input_processed)
            new_text, final_hw_info = self._resolve_and_replace(text, matches, blacklist_window)

        return CorrectionResult(text=new_text, matches=final_hw_info, similars=similars[:k])
