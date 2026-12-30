# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Text-overlap segment merging algorithm without timestamps."""

from __future__ import annotations

import difflib
import logging

from .constants import Punctuation

logger = logging.getLogger(__name__)


def merge_by_text(prev_text: str, new_text: str) -> str:
    """Merge consecutive ASR segment strings by aligning overlapping tail and head text."""
    if not prev_text:
        return new_text
    if not new_text:
        return prev_text

    # 1. Strip boundary punctuation so punctuation differences do not disrupt matching.
    prev_clean = prev_text.rstrip(Punctuation.ALL)

    new_start = 0
    while new_start < len(new_text) and new_text[new_start] in Punctuation.ALL:
        new_start += 1
    new_clean = new_text[new_start:]

    if not prev_clean or not new_clean:
        return prev_text + new_text

    # 2. Search within the last 100 chars of prev and first 100 chars of new.
    tail = prev_clean[-100:]
    head = new_clean[:100]

    best = _find_best_overlap(tail, head)
    if best is None:
        logger.debug("Text merge: no overlap found, concatenating directly")
        return prev_text + new_text

    match_pos_in_tail, match_pos_in_head, match_len = best

    # 3. Join at the matched region, keeping prev up through the overlap and continuing new after it.
    keep_prev_len = len(prev_clean) - len(tail) + match_pos_in_tail + match_len
    skip_new_len = match_pos_in_head + match_len

    res_prev = prev_clean[:keep_prev_len]
    res_new = new_text[new_start + skip_new_len :]

    logger.debug(
        "Text merge succeeded: match_len=%d, skipped_new_chars=%d",
        match_len,
        skip_new_len,
    )
    return res_prev + res_new


def _find_best_overlap(tail: str, head: str) -> tuple[int, int, int] | None:
    """Find the best overlap alignment constrained to the rear of tail and front of head."""
    min_match = 2

    sm = difflib.SequenceMatcher(None, tail, head, autojunk=False)
    matches = sm.get_matching_blocks()

    tail_end_threshold = len(tail) // 4 * 3
    head_start_threshold = len(head) // 4

    candidates = [
        (a, b, size)
        for a, b, size in matches
        if size >= min_match and a + size > tail_end_threshold and b <= head_start_threshold
    ]
    if not candidates:
        return None

    def score(item: tuple[int, int, int]) -> int:
        a, b, size = item
        return size * size + a - b

    return max(candidates, key=score)
