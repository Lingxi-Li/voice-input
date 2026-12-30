# MIT License
#
# Copyright (c) 2026 Haujet Zhao (CapsWriter-Offline port, commit 124aa3f)
# Original zhconv library: https://github.com/gumblex/zhconv (MIT License)
"""Chinese Simplified/Traditional conversion based on MediaWiki conversion tables."""

from .zhconv import convert, loaddict

__all__ = ["convert", "loaddict"]
