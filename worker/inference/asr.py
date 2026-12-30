# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Qwen3-ASR-1.7B ONNX Encoder + llama.cpp GGUF Decoder inference core."""

from __future__ import annotations

import codecs
import logging
import os
import time
from collections import deque
from typing import Optional

import numpy as np

from . import llama
from .encoder import QwenAudioEncoder
from .schema import ASREngineConfig, DecodeResult

logger = logging.getLogger(__name__)


class QwenASRInternalEngine:
    """Resident Qwen3-ASR inference engine (no file transcription or forced aligner)."""

    def __init__(self, config: ASREngineConfig) -> None:
        self.config = config
        self._closed = False

        llm_gguf = os.path.join(config.model_dir, config.llm_fn)
        frontend_path = os.path.join(config.model_dir, config.encoder_frontend_fn)
        backend_path = os.path.join(config.model_dir, config.encoder_backend_fn)

        # 1. Initialize ONNX audio encoder (warmup deferred to explicit full-pipeline warmup).
        self.encoder = QwenAudioEncoder(
            frontend_path=frontend_path,
            backend_path=backend_path,
            onnx_provider=config.onnx_provider,
            dml_pad_to=config.dml_pad_to,
            warmup_encoder=False,
        )

        # 2. Initialize llama.cpp runtime and load GGUF decoder onto Vulkan GPU.
        llama.init(config.llama_bin_dir)
        self.model = llama.LlamaModel(llm_gguf, use_gpu=config.llm_use_gpu)
        self.embedding_table = llama.get_token_embeddings_gguf(llm_gguf)
        self.ctx = llama.LlamaContext(self.model, n_ctx=config.n_ctx, n_batch=4096, embeddings=False)

        # Cache special token IDs.
        self.ID_IM_START = self.model.token_to_id("<|im_start|>")
        self.ID_IM_END = self.model.token_to_id("<|im_end|>")
        self.ID_AUDIO_START = self.model.token_to_id("<|audio_start|>")
        self.ID_AUDIO_END = self.model.token_to_id("<|audio_end|>")
        self.ID_ASR_TEXT = self.model.token_to_id("<asr_text>")

        # Chinese intra-sentence punctuation logit bias (exact upstream marks).
        self.punctuation_bias: dict[int, float] = {}
        if config.punctuation_logit_bias:
            for mark in "，、；：":
                tokens = self.model.tokenize(mark)
                if len(tokens) != 1 or self.model.token_to_piece(tokens[0]) != mark:
                    logger.warning("Skipping punctuation bias for multi-token mark")
                    continue
                self.punctuation_bias[tokens[0]] = config.punctuation_logit_bias
            logger.info(
                "Configured punctuation logit bias=%.2f (%d tokens)",
                config.punctuation_logit_bias,
                len(self.punctuation_bias),
            )

    def build_prompt_embd(
        self,
        audio_embd: np.ndarray,
        prefix_text: str,
        context: Optional[str],
        language: Optional[str],
    ) -> np.ndarray:
        """Build the concatenated prompt + audio embedding matrix for Qwen3-ASR."""
        tk = self.model.tokenize

        prefix_str = f"system\n{context or 'You are a helpful assistant.'}"
        prefix_tokens = (
            [self.ID_IM_START]
            + tk(prefix_str)
            + [self.ID_IM_END]
            + [self.ID_IM_START]
            + tk("user\n")
            + [self.ID_AUDIO_START]
        )

        suffix_head = "assistant\n"
        if language:
            suffix_head += f"language {language}"

        suffix_tokens = (
            [self.ID_AUDIO_END, self.ID_IM_END, self.ID_IM_START]
            + tk(suffix_head)
            + [self.ID_ASR_TEXT]
            + tk(prefix_text)
        )

        n_pre = len(prefix_tokens)
        n_aud = audio_embd.shape[0]
        n_suf = len(suffix_tokens)

        total_embd = np.zeros((n_pre + n_aud + n_suf, self.model.n_embd), dtype=np.float32)
        total_embd[:n_pre] = self.embedding_table[prefix_tokens]
        total_embd[n_pre : n_pre + n_aud] = audio_embd
        total_embd[n_pre + n_aud :] = self.embedding_table[suffix_tokens]
        return total_embd

    def _decode(
        self,
        full_embd: np.ndarray,
        rollback_num: int = 5,
        is_last_chunk: bool = True,
        temperature: float = 0.0,
    ) -> DecodeResult:
        """Run a single prefill + autoregressive token generation pass."""
        result = DecodeResult()
        total_len = full_embd.shape[0]

        # 4-plane M-RoPE position buffer expected by Qwen3-ASR in llama.cpp.
        pos_base = np.arange(0, total_len, dtype=np.int32)
        pos_arr = np.concatenate([pos_base, pos_base, pos_base, np.zeros(total_len, dtype=np.int32)])
        batch = llama.LlamaBatch(max(total_len * 4, 8192), self.model.n_embd, 1)

        sampler: llama.LlamaSampler | None = None
        try:
            batch.set_embd(full_embd, pos=pos_arr)

            self.ctx.clear_kv_cache()
            t_pre_start = time.perf_counter()
            decode_rc = self.ctx.decode(batch)
            prefill_time = time.perf_counter() - t_pre_start
            if decode_rc != 0:
                raise RuntimeError(f"llama_decode prefill failed with code {decode_rc}")

            t_gen_start = time.perf_counter()
            n_gen_tokens = 0
            display_queue: deque[int] = deque()
            stable_tokens: list[int] = []
            stable_text_acc = ""
            text_decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")

            seed = int(np.random.randint(0, 2**31 - 1))
            sampler = llama.LlamaSampler(
                temperature=temperature,
                seed=seed,
                logit_bias=self.punctuation_bias,
                n_vocab=llama.llama_vocab_n_tokens(self.model.vocab),
            )

            last_sampled_token = sampler.sample(self.ctx.ptr)
            for _ in range(512):
                if last_sampled_token in (self.model.eos_token, self.ID_IM_END):
                    break

                tok_rc = self.ctx.decode_token(last_sampled_token)
                if tok_rc != 0:
                    raise RuntimeError(f"llama_decode token step failed with code {tok_rc}")

                display_queue.append(last_sampled_token)
                if len(display_queue) > rollback_num:
                    ready_token = display_queue.popleft()
                    stable_tokens.append(ready_token)
                    piece = text_decoder.decode(self.model.token_to_bytes(ready_token))
                    if piece:
                        stable_text_acc += piece

                # Repetition-loop circuit breaker (matches upstream threshold exactly).
                if len(stable_tokens) > 15 and len(set(stable_tokens[-15:])) <= 3:
                    result.is_aborted = True
                    break

                last_sampled_token = sampler.sample(self.ctx.ptr)
                n_gen_tokens += 1

            gen_time = time.perf_counter() - t_gen_start

            if is_last_chunk and not result.is_aborted:
                while display_queue:
                    tok = display_queue.popleft()
                    stable_tokens.append(tok)
                    piece = text_decoder.decode(self.model.token_to_bytes(tok))
                    if piece:
                        stable_text_acc += piece
                final_piece = text_decoder.decode(b"", final=True)
                if final_piece:
                    stable_text_acc += final_piece

            result.text = stable_text_acc
            result.stable_tokens = stable_tokens
            result.t_prefill = prefill_time
            result.t_generate = gen_time
            result.n_prefill = total_len
            result.n_generate = n_gen_tokens
            return result
        finally:
            if sampler is not None:
                sampler.free()
            batch.close()

    def safe_decode(
        self,
        full_embd: np.ndarray,
        rollback_num: int = 5,
        is_last_chunk: bool = True,
        temperature: float = 0.0,
    ) -> DecodeResult:
        """Decode with up to 4 repetition-abort retries incrementing temperature by +0.3."""
        res = DecodeResult()
        current_temp = temperature
        for attempt in range(4):
            res = self._decode(
                full_embd,
                rollback_num=rollback_num,
                is_last_chunk=is_last_chunk,
                temperature=current_temp,
            )
            if not res.is_aborted:
                break
            current_temp += 0.3
            logger.warning(
                "Repetition loop detected on decode attempt %d/4; retrying with temperature=%.1f",
                attempt + 1,
                current_temp,
            )
        if res.is_aborted:
            raise RuntimeError("ASR decoding aborted due to repetition loop after 4 attempts")
        return res

    def shutdown(self) -> None:
        """Release llama.cpp context/model, GGUF memmap, ONNX sessions, and backend cleanly."""
        if self._closed:
            return
        self._closed = True
        logger.info("Shutting down Qwen3-ASR engine resources")
        try:
            self.ctx.close()
        except Exception as exc:
            logger.warning("Failed to close llama context: %s", exc)
        try:
            self.model.close()
        except Exception as exc:
            logger.warning("Failed to close llama model: %s", exc)
        try:
            self.embedding_table.close()
        except Exception as exc:
            logger.warning("Failed to close GGUF embedding table: %s", exc)
        try:
            self.encoder.close()
        except Exception as exc:
            logger.warning("Failed to close ONNX encoder: %s", exc)
        llama.shutdown_backend()
