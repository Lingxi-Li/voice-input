# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Exact-parity Chinese/English post-processing pipeline with dual output variants."""

from __future__ import annotations

import logging
import re
import time
from dataclasses import dataclass
from pathlib import Path

from ..config import PostprocessConfig
from ..text_merger import merge_by_text
from .chinese_itn import chinese_to_num
from .format_tools import adjust_space
from .hotword import PhonemeCorrector, RuleCorrector
from .zhconv import convert as zhconv_convert

logger = logging.getLogger(__name__)

# Matches a single CJK character, an ASCII word, or an Arabic integer as one semantic unit.
_SEMANTIC_UNIT_RE = re.compile(
    r"[\u4e00-\u9fff\u3400-\u4dbf\uf900-\ufaff]"
    r"|[a-zA-Z]+"
    r"|\d+"
)


@dataclass(frozen=True)
class PostprocessResult:
    """Dual post-processed text variants and processing duration."""

    text_normal: str
    text_stripped: str
    elapsed_sec: float


def count_semantic_units(text: str) -> int:
    """Count semantic units: CJK char = 1, Latin word = 1, number run = 1."""
    return len(_SEMANTIC_UNIT_RE.findall(text))


def strip_trailing_punc(
    text: str,
    trash_punc: str = "，。,.",
    trash_punc_thresh: int = 8,
    *,
    force_strip: bool = False,
) -> str:
    """Strip at most one trailing punctuation char in trash_punc, preserving standalone punctuation."""
    if not text or not trash_punc:
        return text

    if not force_strip and trash_punc_thresh > 0 and count_semantic_units(text) > trash_punc_thresh:
        return text

    return re.sub(f"(?<=.)[{re.escape(trash_punc)}]$", "", text)


def merge_segment_text(prev_text: str, raw_segment_text: str) -> str:
    """Clean a raw ASR segment (strip @@, collapse whitespace) and merge into prev_text."""
    segment_text = raw_segment_text.replace("@@", "").strip()
    segment_text = re.sub(r"\s+", " ", segment_text)
    return merge_by_text(prev_text, segment_text)


class PostProcessor:
    """Runs the exact production post-processing sequence and produces dual text variants."""

    def __init__(self, config: PostprocessConfig, *, load_files: bool = True) -> None:
        self.config = config
        self.phoneme_corrector = PhonemeCorrector(
            threshold=config.hot_thresh,
            similar_threshold=config.hot_similar,
        )
        self.rule_corrector = RuleCorrector()
        if load_files:
            self.reload_wordlists()

    @staticmethod
    def _read_wordlist_file(path: Path, *, strict: bool) -> str:
        if not path.is_file():
            if strict:
                raise FileNotFoundError(f"Wordlist file not found: {path}")
            logger.warning("Wordlist file not found, using empty list: %s", path)
            return ""
        return path.read_text(encoding="utf-8")

    def reload_wordlists(self, *, strict: bool = False) -> tuple[int, int]:
        """Reload hot.txt and hot-rule.txt from disk atomically without restarting the ASR model."""
        hot_text = self._read_wordlist_file(self.config.hot_path, strict=strict)
        rule_text = self._read_wordlist_file(self.config.hot_rule_path, strict=strict)
        # Validate and compile regex rules first so any syntax error preserves both previous wordlists.
        new_patterns, new_compiled = self.rule_corrector.parse_and_compile(rule_text, strict=strict)
        hot_count = self.phoneme_corrector.update_hotwords(hot_text)
        rule_count = self.rule_corrector.apply_compiled(new_patterns, new_compiled)
        logger.info("Reloaded wordlists (hotwords=%d, rules=%d)", hot_count, rule_count)
        return hot_count, rule_count

    def update_wordlists_from_text(self, hot_text: str = "", rule_text: str = "", *, strict: bool = True) -> tuple[int, int]:
        """Update hotwords and regex rules directly from in-memory strings (useful for tests)."""
        new_patterns, new_compiled = self.rule_corrector.parse_and_compile(rule_text, strict=strict)
        hot_count = self.phoneme_corrector.update_hotwords(hot_text)
        rule_count = self.rule_corrector.apply_compiled(new_patterns, new_compiled)
        return hot_count, rule_count

    def process(self, merged_text: str) -> PostprocessResult:
        """Apply final formatting, zhconv, phoneme RAG, dual punctuation strip, and regex rules."""
        t0 = time.perf_counter()
        if not merged_text:
            return PostprocessResult(text_normal="", text_stripped="", elapsed_sec=time.perf_counter() - t0)

        text = merged_text

        # 1. Chinese ITN (numerals)
        if self.config.format_num:
            try:
                text = chinese_to_num(text)
            except Exception as exc:
                logger.warning("Chinese ITN failed (%s)", type(exc).__name__)

        # 2. CJK-Latin spacing and uppercase acronym merging
        if self.config.format_spell:
            text = adjust_space(text)

        # 3. Simplified Chinese normalization (zhconv)
        if self.config.traditional_convert:
            try:
                text = zhconv_convert(text, self.config.traditional_locale)
            except Exception as exc:
                logger.warning("zhconv conversion failed (%s)", type(exc).__name__)

        # 4. Phoneme RAG hotword replacement
        if self.config.hot_enabled:
            text = self.phoneme_corrector.correct(text, k=10).text

        # 5. Dual trailing-punctuation fork (preserving standalone single punctuation)
        text_normal = strip_trailing_punc(
            text,
            self.config.trash_punc,
            self.config.trash_punc_thresh,
            force_strip=False,
        )
        text_stripped = strip_trailing_punc(
            text,
            self.config.trash_punc,
            self.config.trash_punc_thresh,
            force_strip=True,
        )

        # 6. Regex rule substitution (hot-rule.txt)
        if self.config.hot_rule_enabled:
            text_normal = self.rule_corrector.substitute(text_normal)
            text_stripped = self.rule_corrector.substitute(text_stripped)

        return PostprocessResult(
            text_normal=text_normal,
            text_stripped=text_stripped,
            elapsed_sec=time.perf_counter() - t0,
        )

    def warmup(self) -> float:
        """Warm up zhconv dictionary, pypinyin tables, ITN patterns, and FastRAG."""
        t0 = time.perf_counter()
        _ = self.process("測試一下二十三個API。")
        elapsed = time.perf_counter() - t0
        logger.info("Completed post-processing warmup in %.1f ms", elapsed * 1000.0)
        return elapsed
