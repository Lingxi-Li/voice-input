# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""High-level Qwen3-ASR-1.7B segment transcription adapter."""

from __future__ import annotations

import logging
import time
from typing import Optional

import numpy as np

from ..constants import AudioFormat
from .asr import QwenASRInternalEngine
from .language import get_qwen_language
from .schema import ASREngineConfig

logger = logging.getLogger(__name__)


class Qwen3ASREngine:
    """Adapter exposing segment-level transcription, warmup, and teardown."""

    def __init__(self, config: ASREngineConfig) -> None:
        self.config = config
        t0 = time.perf_counter()
        self._engine = QwenASRInternalEngine(config)
        self.load_sec = time.perf_counter() - t0
        logger.info("Loaded Qwen3-ASR-1.7B in %.2fs", self.load_sec)

    def transcribe_segment(
        self,
        samples: np.ndarray,
        *,
        context: Optional[str] = None,
        language: Optional[str] = None,
        temperature: float = 0.0,
    ) -> str:
        """Transcribe a single 16 kHz mono float32 audio segment."""
        audio = np.asarray(samples, dtype=np.float32)
        if audio.size < AudioFormat.MIN_SEGMENT_SAMPLES:
            return ""

        max_samples = int(self.config.chunk_size * AudioFormat.SAMPLE_RATE)
        if audio.size > max_samples:
            audio = audio[:max_samples]

        audio_embd, _enc_time = self._engine.encoder.encode(audio)
        mapped_lang = get_qwen_language(language) if language else None
        full_embd, expect_language_header = self._engine.build_prompt_embd(
            audio_embd=audio_embd,
            prefix_text="",
            context=context,
            language=mapped_lang,
        )
        decode_res = self._engine.safe_decode(
            full_embd,
            expect_language_header=expect_language_header,
            temperature=temperature,
        )
        return decode_res.text

    def warmup(self, duration_sec: float = 1.5) -> float:
        """Run a short silent clip through both ONNX Encoder and Vulkan Decoder."""
        t0 = time.perf_counter()
        silent = np.zeros(int(AudioFormat.SAMPLE_RATE * duration_sec), dtype=np.float32)
        _ = self.transcribe_segment(silent, context="", language="auto", temperature=0.0)
        elapsed = time.perf_counter() - t0
        logger.info("Completed ASR warmup (%.1fs silence) in %.2fs", duration_sec, elapsed)
        return elapsed

    def shutdown(self) -> None:
        self._engine.shutdown()
