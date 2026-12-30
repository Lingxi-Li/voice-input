# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Chinese Inverse Text Normalization (ITN): Chinese numerals to Arabic numerals."""

from .replacer import chinese_to_num

__all__ = ["chinese_to_num"]
