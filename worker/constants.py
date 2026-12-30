# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Core audio format and punctuation constants."""

from __future__ import annotations


class AudioFormat:
    """16 kHz mono float32 PCM format constants."""

    SAMPLE_RATE: int = 16000
    BYTES_PER_SAMPLE: int = 4
    CHANNELS: int = 1
    BYTES_PER_SECOND: int = SAMPLE_RATE * BYTES_PER_SAMPLE * CHANNELS  # 64000
    MIN_SEGMENT_SAMPLES: int = 1600  # 0.1s at 16 kHz

    @classmethod
    def seconds_to_bytes(cls, seconds: float) -> int:
        return int(round(seconds * cls.SAMPLE_RATE)) * cls.BYTES_PER_SAMPLE

    @classmethod
    def bytes_to_seconds(cls, byte_count: int) -> float:
        return byte_count / cls.BYTES_PER_SECOND


class Punctuation:
    """Chinese and English punctuation characters used in segment overlap merging."""

    ALL: str = '，。！？；：、「」『』（）《》【】[]{},.!?;:"\''
