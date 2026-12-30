# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Phoneme RAG hotword substitution and regex rule replacement."""

from .hot_phoneme import CorrectionResult, PhonemeCorrector
from .hot_rule import RuleCorrector

__all__ = ["CorrectionResult", "PhonemeCorrector", "RuleCorrector"]
