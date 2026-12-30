"""Qwen3-ASR-1.7B local inference engine (ONNX CPU Encoder + llama.cpp Vulkan Decoder)."""

from .engine import Qwen3ASREngine
from .schema import ASREngineConfig, DecodeResult

__all__ = ["ASREngineConfig", "DecodeResult", "Qwen3ASREngine"]
