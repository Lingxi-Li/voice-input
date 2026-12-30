# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Qwen3-ASR-1.7B ONNX Encoder + llama.cpp GGUF Decoder inference core."""

from __future__ import annotations

import codecs
import logging
import os
import re
import time
from collections.abc import Callable, Sequence
from typing import Optional

import numpy as np

from . import llama
from .encoder import QwenAudioEncoder
from .schema import ASREngineConfig, DecodeResult

logger = logging.getLogger(__name__)

_BARE_LANGUAGE_HEADER_RE = re.compile(r"^\s*language\s+[A-Za-z0-9_-]+\s*$")
_MAX_NEW_TOKENS_CAP = 1024
_RETRY_SAMPLING_STEPS: tuple[tuple[float, int, float], ...] = (
    (0.2, 40, 0.85),
    (0.4, 40, 0.85),
    (0.6, 40, 0.85),
)


def resolve_single_token(model, token_text: str) -> int:
    """Resolve a required special or structural token to a single valid non-negative ID."""
    tokens = model.tokenize(token_text, add_special=False, parse_special=True)
    if len(tokens) != 1 or tokens[0] < 0:
        raise RuntimeError(
            f"Required token {token_text!r} must resolve to a single non-negative token ID, got {tokens!r}"
        )
    return int(tokens[0])


def decode_tokens_to_text(tokens: Sequence[int], token_to_bytes: Callable[[int], bytes]) -> str:
    """Decode a sequence of token IDs into UTF-8 text without corrupting split multi-byte characters."""
    if not tokens:
        return ""
    decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
    parts: list[str] = []
    for tok in tokens:
        piece = decoder.decode(token_to_bytes(tok))
        if piece:
            parts.append(piece)
    final_piece = decoder.decode(b"", final=True)
    if final_piece:
        parts.append(final_piece)
    return "".join(parts)


def parse_asr_output_tokens(
    tokens: Sequence[int],
    *,
    asr_text_token_id: int,
    expect_language_header: bool,
    token_to_bytes: Callable[[int], bytes],
) -> tuple[str, list[int]]:
    """Strip Qwen3-ASR auto-language header tokens cleanly before segment merging.

    When expect_language_header is True:
    - Split at the first <asr_text> token and decode everything after it (so
      'language None<asr_text>' -> '' while 'language None<asr_text>text' -> 'text').
    - If <asr_text> is absent, return '' for bare 'language <tag>' outputs and otherwise
      preserve the decoded text with a privacy-safe warning.
    When expect_language_header is False, return the decoded transcript verbatim.
    """
    token_list = list(tokens)
    if not expect_language_header:
        return decode_tokens_to_text(token_list, token_to_bytes), token_list

    try:
        split_idx = token_list.index(asr_text_token_id)
    except ValueError:
        decoded = decode_tokens_to_text(token_list, token_to_bytes)
        if not decoded or _BARE_LANGUAGE_HEADER_RE.match(decoded):
            return "", []
        logger.warning(
            "Auto-language ASR output lacked <asr_text> delimiter (tokens=%d); preserving decoded fallback",
            len(token_list),
        )
        return decoded, token_list

    transcript_tokens = token_list[split_idx + 1 :]
    return decode_tokens_to_text(transcript_tokens, token_to_bytes), transcript_tokens


def _has_repetition_loop(tokens: Sequence[int]) -> bool:
    """Detect degenerate short-token loops (15+ tokens, <= 3 unique) or 4..16 token phrases repeated >= 4x."""
    n = len(tokens)
    if n >= 15 and len(set(tokens[-15:])) <= 3:
        return True
    for k in range(4, 17):
        if n < k * 4:
            break
        phrase = tokens[n - k : n]
        if (
            tokens[n - 2 * k : n - k] == phrase
            and tokens[n - 3 * k : n - 2 * k] == phrase
            and tokens[n - 4 * k : n - 3 * k] == phrase
        ):
            return True
    return False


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
        self.ctx = llama.LlamaContext(
            self.model,
            n_ctx=config.n_ctx,
            n_batch=min(4096, config.n_ctx),
            embeddings=False,
        )

        # Strictly validate all required ChatML and Qwen3-ASR special/structural tokens.
        self.ID_IM_START = resolve_single_token(self.model, "<|im_start|>")
        self.ID_IM_END = resolve_single_token(self.model, "<|im_end|>")
        self.ID_ENDOFTEXT = resolve_single_token(self.model, "<|endoftext|>")
        self.ID_AUDIO_START = resolve_single_token(self.model, "<|audio_start|>")
        self.ID_AUDIO_END = resolve_single_token(self.model, "<|audio_end|>")
        self.ID_ASR_TEXT = resolve_single_token(self.model, "<asr_text>")
        self.ID_NEWLINE = resolve_single_token(self.model, "\n")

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

    def build_prompt_tokens(
        self,
        prefix_text: str,
        context: Optional[str],
        language: Optional[str],
    ) -> tuple[list[int], list[int], bool]:
        """Build official Qwen3-ASR ChatML prefix/suffix tokens and header expectation flag."""
        def tk(text: str) -> list[int]:
            return self.model.tokenize(text, add_special=False, parse_special=False)

        prefix_tokens = (
            [self.ID_IM_START]
            + tk(f"system\n{context or ''}")
            + [self.ID_IM_END, self.ID_NEWLINE, self.ID_IM_START]
            + tk("user\n")
            + [self.ID_AUDIO_START]
        )

        if language:
            expect_language_header = False
            suffix_tokens = (
                [self.ID_AUDIO_END, self.ID_IM_END, self.ID_NEWLINE, self.ID_IM_START]
                + tk(f"assistant\nlanguage {language}")
                + [self.ID_ASR_TEXT]
                + (tk(prefix_text) if prefix_text else [])
            )
        else:
            if prefix_text:
                raise ValueError("prefix_text requires an explicit language")
            expect_language_header = True
            suffix_tokens = (
                [self.ID_AUDIO_END, self.ID_IM_END, self.ID_NEWLINE, self.ID_IM_START]
                + tk("assistant\n")
            )

        return prefix_tokens, suffix_tokens, expect_language_header

    def build_prompt_embd(
        self,
        audio_embd: np.ndarray,
        prefix_text: str,
        context: Optional[str],
        language: Optional[str],
    ) -> tuple[np.ndarray, bool]:
        """Build the concatenated prompt + audio embedding matrix and expect_language_header flag."""
        prefix_tokens, suffix_tokens, expect_language_header = self.build_prompt_tokens(
            prefix_text=prefix_text,
            context=context,
            language=language,
        )

        n_pre = len(prefix_tokens)
        n_aud = audio_embd.shape[0]
        n_suf = len(suffix_tokens)

        total_embd = np.zeros((n_pre + n_aud + n_suf, self.model.n_embd), dtype=np.float32)
        total_embd[:n_pre] = self.embedding_table[prefix_tokens]
        total_embd[n_pre : n_pre + n_aud] = audio_embd
        total_embd[n_pre + n_aud :] = self.embedding_table[suffix_tokens]
        return total_embd, expect_language_header

    def _decode(
        self,
        full_embd: np.ndarray,
        *,
        expect_language_header: bool = False,
        temperature: float = 0.0,
        top_k: int = 50,
        top_p: float = 1.0,
    ) -> DecodeResult:
        """Run a single prefill + autoregressive token generation pass."""
        result = DecodeResult()
        total_len = full_embd.shape[0]
        n_batch = min(4096, self.config.n_ctx)
        if total_len >= self.config.n_ctx:
            raise RuntimeError(
                f"Prompt + audio embeddings ({total_len} tokens) exceed decoder context capacity (n_ctx={self.config.n_ctx})"
            )
        if total_len > n_batch:
            raise RuntimeError(
                f"Prompt + audio embeddings ({total_len} tokens) exceed decoder prefill batch capacity (n_batch={n_batch})"
            )
        max_new_tokens = min(_MAX_NEW_TOKENS_CAP, self.config.n_ctx - total_len)

        # 4-plane M-RoPE position buffer expected by Qwen3-ASR in llama.cpp.
        pos_base = np.arange(0, total_len, dtype=np.int32)
        pos_arr = np.concatenate([pos_base, pos_base, pos_base, np.zeros(total_len, dtype=np.int32)])
        batch = llama.LlamaBatch(max(total_len * 4, 8192), self.model.n_embd, 1)

        header_sampler: llama.LlamaSampler | None = None
        transcript_sampler: llama.LlamaSampler | None = None
        try:
            batch.set_embd(full_embd, pos=pos_arr)

            self.ctx.clear_kv_cache()
            t_pre_start = time.perf_counter()
            decode_rc = self.ctx.decode(batch)
            prefill_time = time.perf_counter() - t_pre_start
            if decode_rc != 0:
                raise RuntimeError(f"llama_decode prefill failed with code {decode_rc}")

            t_gen_start = time.perf_counter()
            eos_tokens = {self.model.eos_token, self.ID_IM_END, self.ID_ENDOFTEXT}
            generated_tokens: list[int] = []
            transcript_tokens: list[int] = []
            seen_asr_text = False

            n_vocab = llama.llama_vocab_n_tokens(self.model.vocab)
            seed = int(np.random.randint(0, 2**31 - 1))
            transcript_sampler = llama.LlamaSampler(
                temperature=temperature,
                top_k=top_k,
                top_p=top_p,
                seed=seed,
                logit_bias=self.punctuation_bias or None,
                n_vocab=n_vocab,
            )
            if expect_language_header and self.punctuation_bias:
                header_sampler = llama.LlamaSampler(
                    temperature=temperature,
                    top_k=top_k,
                    top_p=top_p,
                    seed=(seed + 1) & 0x7FFFFFFF,
                    logit_bias=None,
                    n_vocab=n_vocab,
                )

            active_sampler = header_sampler if header_sampler is not None else transcript_sampler
            last_sampled_token = active_sampler.sample(self.ctx.ptr)

            for _ in range(max_new_tokens):
                if last_sampled_token in eos_tokens:
                    break

                tok_rc = self.ctx.decode_token(last_sampled_token)
                if tok_rc != 0:
                    raise RuntimeError(f"llama_decode token step failed with code {tok_rc}")

                generated_tokens.append(last_sampled_token)
                if expect_language_header and not seen_asr_text:
                    if last_sampled_token == self.ID_ASR_TEXT:
                        seen_asr_text = True
                        active_sampler = transcript_sampler
                else:
                    transcript_tokens.append(last_sampled_token)

                check_tokens = (
                    transcript_tokens if (not expect_language_header or seen_asr_text) else generated_tokens
                )
                if _has_repetition_loop(check_tokens):
                    result.is_aborted = True
                    break

                last_sampled_token = active_sampler.sample(self.ctx.ptr)

            gen_time = time.perf_counter() - t_gen_start

            if not result.is_aborted:
                if last_sampled_token not in eos_tokens:
                    result.is_truncated = True
                    logger.warning(
                        "ASR generation reached max_new_tokens=%d without EOS (prefill=%d, n_ctx=%d)",
                        max_new_tokens,
                        total_len,
                        self.config.n_ctx,
                    )

                parsed_text, parsed_tokens = parse_asr_output_tokens(
                    generated_tokens,
                    asr_text_token_id=self.ID_ASR_TEXT,
                    expect_language_header=expect_language_header,
                    token_to_bytes=self.model.token_to_bytes,
                )
                result.text = parsed_text
                result.stable_tokens = parsed_tokens

            result.t_prefill = prefill_time
            result.t_generate = gen_time
            result.n_prefill = total_len
            result.n_generate = len(generated_tokens)
            return result
        finally:
            if header_sampler is not None:
                header_sampler.free()
            if transcript_sampler is not None:
                transcript_sampler.free()
            batch.close()

    def safe_decode(
        self,
        full_embd: np.ndarray,
        *,
        expect_language_header: bool = False,
        temperature: float = 0.0,
    ) -> DecodeResult:
        """Decode greedily on attempt 0, then retry up to 3 times with bounded ASR sampling."""
        attempts: list[tuple[float, int, float]] = [
            (temperature, 40 if temperature > 0.0 else 50, 0.85 if temperature > 0.0 else 1.0)
        ]
        for step_idx, (retry_temp, retry_top_k, retry_top_p) in enumerate(_RETRY_SAMPLING_STEPS, start=1):
            if temperature <= 0.0:
                effective_temp = retry_temp
            elif temperature < 0.6:
                effective_temp = min(0.6, round(temperature + 0.1 * step_idx, 4))
            else:
                effective_temp = min(0.8, round(temperature + 0.1 * step_idx, 4))
            attempts.append((effective_temp, retry_top_k, retry_top_p))

        res = DecodeResult()
        total_attempts = len(attempts)
        for idx, (attempt_temp, attempt_top_k, attempt_top_p) in enumerate(attempts):
            res = self._decode(
                full_embd,
                expect_language_header=expect_language_header,
                temperature=attempt_temp,
                top_k=attempt_top_k,
                top_p=attempt_top_p,
            )
            if not res.is_aborted:
                break
            if idx + 1 < total_attempts:
                next_temp, next_top_k, next_top_p = attempts[idx + 1]
                logger.warning(
                    "Repetition loop detected on decode attempt %d/%d; retrying with temperature=%.1f, top_k=%d, top_p=%.2f",
                    idx + 1,
                    total_attempts,
                    next_temp,
                    next_top_k,
                    next_top_p,
                )
        if res.is_aborted:
            raise RuntimeError(f"ASR decoding aborted due to repetition loop after {total_attempts} attempts")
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
