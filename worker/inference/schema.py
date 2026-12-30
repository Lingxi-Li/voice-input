# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Configuration and decode result dataclasses for Qwen3-ASR inference."""

from __future__ import annotations

from dataclasses import dataclass, field


@dataclass
class DecodeResult:
    """Output of a single LLM decoding pass."""

    text: str = ""
    stable_tokens: list[int] = field(default_factory=list)
    t_prefill: float = 0.0
    t_generate: float = 0.0
    n_prefill: int = 0
    n_generate: int = 0
    is_aborted: bool = False
    is_truncated: bool = False


@dataclass
class ASREngineConfig:
    """Configuration for the Qwen3-ASR-1.7B engine."""

    model_dir: str
    llama_bin_dir: str
    encoder_frontend_fn: str = "qwen3_asr_encoder_frontend.onnx"
    encoder_backend_fn: str = "qwen3_asr_encoder_backend.onnx"
    llm_fn: str = "qwen3_asr_llm.gguf"
    onnx_provider: str = "CPU"
    llm_use_gpu: bool = True
    dml_pad_to: int = 30
    n_ctx: int = 2048
    chunk_size: float = 80.0
    punctuation_logit_bias: float = -2.5
    verbose: bool = False
