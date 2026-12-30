"""Unit tests for Qwen3-ASR encoder attention mask, Mel hygiene, ChatML prompt, header parsing,
repetition/truncation guards, config validation, and llama.cpp penalties ABI.
"""

from __future__ import annotations

import ctypes
import json
import logging
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import numpy as np
import pytest

from worker.config import load_config
from worker.inference import asr as asr_mod
from worker.inference import llama as llama_mod
from worker.inference.asr import (
    QwenASRInternalEngine,
    _has_repetition_loop,
    parse_asr_output_tokens,
    resolve_single_token,
)
from worker.inference.encoder import (
    ENCODER_WINDOW_TOKENS,
    FastWhisperMel,
    QwenAudioEncoder,
    build_encoder_attention_mask,
)
from worker.inference.schema import ASREngineConfig
from worker.postprocess import merge_segment_text

REPO_ROOT = Path(__file__).resolve().parent.parent


# =========================================================================
# P0 #1: 8-Second (104-Token) Block-Diagonal Encoder Attention Mask
# =========================================================================


@pytest.mark.parametrize("seq_len", [1, 103, 104, 105, 208, 389, 390, 391])
@pytest.mark.parametrize("dtype", [np.float32, np.float16])
def test_encoder_attention_mask_cpu_block_diagonal(seq_len: int, dtype) -> None:
    mask = build_encoder_attention_mask(batch=2, seq_len=seq_len, total_len=seq_len, dtype=dtype)
    assert mask.shape == (2, 1, seq_len, seq_len)
    assert mask.dtype == dtype

    m = mask[0, 0]
    idx = np.arange(seq_len)
    same_block = (idx[:, None] // ENCODER_WINDOW_TOKENS) == (idx[None, :] // ENCODER_WINDOW_TOKENS)

    # Zero cross-window leakage; all intra-window pairs unmasked.
    assert np.all(m[same_block] == 0.0)
    assert np.all(m[~same_block] == -10000.0)
    # Every query row must have at least one unmasked key (no NaN softmax).
    assert np.all(np.any(m == 0.0, axis=-1))


@pytest.mark.parametrize("seq_len", [1, 103, 104, 105, 208, 389, 390, 391])
def test_encoder_attention_mask_dml_padded_paths(seq_len: int) -> None:
    total_len = 390 if seq_len < 390 else seq_len
    mask = build_encoder_attention_mask(batch=1, seq_len=seq_len, total_len=total_len, dtype=np.float16)
    assert mask.shape == (1, 1, total_len, total_len)
    assert mask.dtype == np.float16

    m = mask[0, 0]
    valid_idx = np.arange(seq_len)
    same_block = (valid_idx[:, None] // ENCODER_WINDOW_TOKENS) == (valid_idx[None, :] // ENCODER_WINDOW_TOKENS)

    # Valid-to-valid: strict 104-token block-diagonal.
    assert np.all(m[:seq_len, :seq_len][same_block] == 0.0)
    assert np.all(m[:seq_len, :seq_len][~same_block] == -10000.0)

    if total_len > seq_len:
        # Zero valid-to-pad leakage and zero pad-to-valid leakage.
        assert np.all(m[:seq_len, seq_len:] == -10000.0)
        assert np.all(m[seq_len:, :seq_len] == -10000.0)
        # Padded query rows attend to padded keys so softmax never produces NaN.
        assert np.all(m[seq_len:, seq_len:] == 0.0)

    # No all-masked query rows anywhere in the matrix.
    assert np.all(np.any(m == 0.0, axis=-1))
    # Explicit softmax numerical check (FP32) confirms zero NaNs.
    row_max = np.max(m.astype(np.float32), axis=-1, keepdims=True)
    probs = np.exp(m.astype(np.float32) - row_max)
    probs /= np.sum(probs, axis=-1, keepdims=True)
    assert np.all(np.isfinite(probs))


def test_encoder_run_backend_passes_block_diagonal_mask_cpu_and_dml() -> None:
    captured_feeds: list[dict[str, np.ndarray]] = []

    class _FakeSess:
        def run(self, _outputs, feeds: dict[str, np.ndarray]):
            captured_feeds.append(feeds)
            return [feeds["hidden_states"].copy()]

    enc = QwenAudioEncoder.__new__(QwenAudioEncoder)
    enc.sess_be = _FakeSess()  # type: ignore[assignment]
    enc.input_dtype = np.float32
    enc.h_target_len = 390

    # CPU path (active_dml = False) with seq_len = 150 (> 104 -> 2 blocks).
    enc.active_dml = False
    hidden = np.ones((1, 150, 8), dtype=np.float32)
    out_cpu = enc._run_backend(hidden)
    assert out_cpu.shape == (1, 150, 8)
    mask_cpu = captured_feeds[-1]["attention_mask"]
    assert mask_cpu.shape == (1, 1, 150, 150)
    assert mask_cpu[0, 0, 0, 103] == 0.0
    assert mask_cpu[0, 0, 0, 104] == -10000.0
    assert mask_cpu[0, 0, 104, 149] == 0.0

    # DML padded path (active_dml = True) with seq_len = 150 (< 390).
    enc.active_dml = True
    out_dml = enc._run_backend(hidden)
    assert out_dml.shape == (1, 150, 8)
    mask_dml = captured_feeds[-1]["attention_mask"]
    assert mask_dml.shape == (1, 1, 390, 390)
    assert mask_dml[0, 0, 149, 150] == -10000.0
    assert mask_dml[0, 0, 150, 150] == 0.0
    assert mask_dml[0, 0, 150, 0] == -10000.0


# =========================================================================
# P1 #5: FastWhisperMel Hygiene & Segmentation Config Validation
# =========================================================================


def test_fast_whisper_mel_nan_inf_and_amplitude_guard() -> None:
    mel = FastWhisperMel()

    # Non-finite values are sanitized without producing NaN/Inf.
    corrupt = np.zeros(1600, dtype=np.float32)
    corrupt[10] = np.nan
    corrupt[20] = np.inf
    corrupt[30] = -np.inf
    out_corrupt = mel(corrupt)
    assert out_corrupt.shape == (128, 10)
    assert np.all(np.isfinite(out_corrupt))

    # Peak > 1.0 is scaled down by peak and matches pre-normalized waveform.
    t = np.arange(3200, dtype=np.float32) / 16000.0
    unit_sine = np.sin(2.0 * np.pi * 440.0 * t).astype(np.float32)
    loud_sine = unit_sine * 2.5
    np.testing.assert_allclose(mel(loud_sine), mel(unit_sine), atol=1e-5)

    # Normal in-range waveform (peak <= 1.0) is NOT scaled up.
    quiet_sine = unit_sine * 0.25
    quiet_mel = mel(quiet_sine)
    unit_mel = mel(unit_sine)
    assert not np.allclose(quiet_mel, unit_mel, atol=1e-2)


def test_fast_whisper_mel_slices_before_log_and_handles_ultra_short_inputs() -> None:
    mel = FastWhisperMel()

    # Place a loud impulse in the final sample so the dropped trailing STFT frame (index n_frames_out)
    # has much higher energy than earlier frames; pre-log slicing must match HF reference exactly.
    wav = np.full(1600, 1e-4, dtype=np.float32)
    wav[-1] = 1.0
    actual = mel(wav)

    pad_len = mel.n_fft // 2
    y = np.pad(wav, pad_len, mode="reflect")
    num_frames = 1 + (len(y) - mel.n_fft) // mel.hop_length
    frames = np.lib.stride_tricks.as_strided(
        y,
        shape=(mel.n_fft, num_frames),
        strides=(y.itemsize, mel.hop_length * y.itemsize),
    )
    mags = (np.abs(np.fft.rfft(frames * mel.window[:, None], axis=0)) ** 2)[:, : wav.shape[-1] // mel.hop_length]
    ref_log = np.log10(np.maximum(np.dot(mel.filters.T, mags), 1e-10))
    ref_log = np.maximum(ref_log, ref_log.max() - 8.0)
    ref_log = ((ref_log + 4.0) / 4.0).astype(np.float32)
    np.testing.assert_allclose(actual, ref_log, atol=1e-6)

    # Ultra-short arrays (including 0, 1, < hop_length, and <= pad_len) never raise errors.
    for length in (0, 1, 10, 159, 160, 200, 201):
        short_wav = np.zeros(length, dtype=np.float32)
        spec = mel(short_wav)
        assert spec.shape == (128, length // mel.hop_length)
        assert np.all(np.isfinite(spec))


def test_config_segmentation_validates_two_overlaps_against_chunk_size(tmp_path: Path) -> None:
    cfg_file = tmp_path / "config.json"

    # seg_duration + 2 * seg_overlap == 80.0 == chunk_size -> valid.
    cfg_file.write_text(
        json.dumps(
            {
                "model": {"chunk_size": 80.0},
                "segmentation": {"seg_duration_sec": 60.0, "seg_overlap_sec": 10.0},
            }
        ),
        encoding="utf-8",
    )
    loaded = load_config(cfg_file)
    assert loaded.segmentation.seg_duration_sec == 60.0
    assert loaded.segmentation.seg_overlap_sec == 10.0

    # Null JSON context/language normalize cleanly to "" / "auto" instead of literal "None".
    cfg_file.write_text(
        json.dumps(
            {
                "model": {"chunk_size": 80.0, "context": None, "language": None},
                "segmentation": {"seg_duration_sec": 60.0, "seg_overlap_sec": 4.0},
            }
        ),
        encoding="utf-8",
    )
    loaded_null = load_config(cfg_file)
    assert loaded_null.model.context == ""
    assert loaded_null.model.language == "auto"
    stub_eng = _make_stub_engine()
    pre_from_cfg, _, _ = stub_eng.build_prompt_tokens("", loaded_null.model.context, None)
    pre_empty, _, _ = stub_eng.build_prompt_tokens("", "", None)
    assert pre_from_cfg == pre_empty

    # seg_duration + seg_overlap == 75 <= 80, but seg_duration + 2 * seg_overlap == 90 > 80 -> rejected!
    cfg_file.write_text(
        json.dumps(
            {
                "model": {"chunk_size": 80.0},
                "segmentation": {"seg_duration_sec": 60.0, "seg_overlap_sec": 15.0},
            }
        ),
        encoding="utf-8",
    )
    with pytest.raises(ValueError, match=r"seg_duration_sec \+ 2 \* seg_overlap_sec"):
        load_config(cfg_file)


# =========================================================================
# P0 #2 + P1 #4: Special Tokens, Official ChatML Prompt, Header Parsing,
# Header-Safe Logit Bias, Dual EOS, Context Cap, Repetition & Retry
# =========================================================================


class _FakeTokenizerModel:
    """Deterministic toy tokenizer/model for testing prompt assembly and decoding without GGUF."""

    SPECIAL_IDS = {
        "<|endoftext|>": 151643,
        "<|im_start|>": 151644,
        "<|im_end|>": 151645,
        "<|audio_start|>": 151669,
        "<|audio_end|>": 151670,
        "<asr_text>": 151704,
        "\n": 198,
    }

    def __init__(self, n_embd: int = 4) -> None:
        self.vocab = 1
        self.n_embd = n_embd
        self.eos_token = 151645
        self._str_to_id: dict[str, int] = dict(self.SPECIAL_IDS)
        self._id_to_bytes: dict[int, bytes] = {v: k.encode("utf-8") for k, v in self.SPECIAL_IDS.items()}
        self._next_id = 1000

    def register(self, piece: str | bytes) -> int:
        raw = piece.encode("utf-8") if isinstance(piece, str) else piece
        key = piece if isinstance(piece, str) else None
        if key is not None and key in self._str_to_id:
            return self._str_to_id[key]
        tid = self._next_id
        self._next_id += 1
        if key is not None:
            self._str_to_id[key] = tid
        self._id_to_bytes[tid] = raw
        return tid

    def tokenize(self, text: str, add_special: bool = False, parse_special: bool = True) -> list[int]:
        if parse_special and text in self.SPECIAL_IDS:
            return [self.SPECIAL_IDS[text]]
        if not text:
            return []
        # Deterministic piece splitting by newline then space/word so tests inspect exact structure.
        tokens: list[int] = []
        parts = text.split("\n")
        for idx, part in enumerate(parts):
            if part:
                for word in part.split(" "):
                    if word:
                        tokens.append(self.register(word))
            if idx < len(parts) - 1:
                tokens.append(self.SPECIAL_IDS["\n"])
        return tokens

    def token_to_bytes(self, token_id: int) -> bytes:
        return self._id_to_bytes[token_id]

    def token_to_piece(self, token_id: int) -> str:
        return self.token_to_bytes(token_id).decode("utf-8", errors="replace")


def _make_stub_engine(n_ctx: int = 2048, punctuation_bias: dict[int, float] | None = None) -> QwenASRInternalEngine:
    model = _FakeTokenizerModel(n_embd=4)
    eng = QwenASRInternalEngine.__new__(QwenASRInternalEngine)
    eng.config = ASREngineConfig(model_dir=".", llama_bin_dir=".", n_ctx=n_ctx)
    eng._closed = False
    eng.model = model  # type: ignore[assignment]
    eng.ID_IM_START = resolve_single_token(model, "<|im_start|>")
    eng.ID_IM_END = resolve_single_token(model, "<|im_end|>")
    eng.ID_ENDOFTEXT = resolve_single_token(model, "<|endoftext|>")
    eng.ID_AUDIO_START = resolve_single_token(model, "<|audio_start|>")
    eng.ID_AUDIO_END = resolve_single_token(model, "<|audio_end|>")
    eng.ID_ASR_TEXT = resolve_single_token(model, "<asr_text>")
    eng.ID_NEWLINE = resolve_single_token(model, "\n")
    eng.punctuation_bias = dict(punctuation_bias or {})

    # Embedding table keyed by token ID (returns row filled with token_id float for exact assertion).
    class _FakeTable:
        def __getitem__(self, tokens: list[int]) -> np.ndarray:
            arr = np.zeros((len(tokens), model.n_embd), dtype=np.float32)
            for row_idx, tid in enumerate(tokens):
                arr[row_idx, :] = float(tid)
            return arr

    eng.embedding_table = _FakeTable()  # type: ignore[assignment]
    return eng


def test_resolve_single_token_strict_validation() -> None:
    good = SimpleNamespace(tokenize=lambda _t, add_special=False, parse_special=True: [151704])
    assert resolve_single_token(good, "<asr_text>") == 151704

    for bad_tokens in ([], [-1], [10, 20]):
        bad = SimpleNamespace(tokenize=lambda _t, add_special=False, parse_special=True, r=bad_tokens: r)
        with pytest.raises(RuntimeError, match="single non-negative token ID"):
            resolve_single_token(bad, "<asr_text>")


def test_build_prompt_tokens_official_chatml_auto_and_forced() -> None:
    eng = _make_stub_engine()
    model: _FakeTokenizerModel = eng.model  # type: ignore[assignment]

    # 1. Auto language + empty context: empty system body, \n after BOTH <|im_end|>, NO <asr_text>.
    pre_auto, suf_auto, expect_header = eng.build_prompt_tokens(prefix_text="", context="", language=None)
    assert expect_header is True
    assert pre_auto == [
        151644,  # <|im_start|>
        model.register("system"),
        198,  # \n (empty context, NO "You are a helpful assistant.")
        151645,  # <|im_end|>
        198,  # \n after system <|im_end|>
        151644,  # <|im_start|>
        model.register("user"),
        198,  # \n
        151669,  # <|audio_start|>
    ]
    assert suf_auto == [
        151670,  # <|audio_end|>
        151645,  # <|im_end|>
        198,  # \n after user <|im_end|>
        151644,  # <|im_start|>
        model.register("assistant"),
        198,  # \n
    ]
    assert eng.ID_ASR_TEXT not in suf_auto

    # 2. Auto language + custom context + None context equivalence.
    pre_none, _, _ = eng.build_prompt_tokens(prefix_text="", context=None, language=None)
    assert pre_none == pre_auto
    pre_ctx, _, _ = eng.build_prompt_tokens(prefix_text="", context="Kusto", language=None)
    assert pre_ctx == [
        151644,
        model.register("system"),
        198,
        model.register("Kusto"),
        151645,
        198,
        151644,
        model.register("user"),
        198,
        151669,
    ]

    # 3. Forced language: includes "language Chinese" + <asr_text> + prefix_text, expect_header=False.
    pre_forced, suf_forced, expect_forced = eng.build_prompt_tokens(
        prefix_text="hello", context="", language="Chinese"
    )
    assert expect_forced is False
    assert pre_forced == pre_auto
    assert suf_forced == [
        151670,
        151645,
        198,
        151644,
        model.register("assistant"),
        198,
        model.register("language"),
        model.register("Chinese"),
        151704,  # <asr_text>
        model.register("hello"),
    ]

    # 4. build_prompt_embd concatenates prefix + audio + suffix in exact order.
    audio_embd = np.full((3, 4), -7.0, dtype=np.float32)
    full_embd, flag = eng.build_prompt_embd(audio_embd, prefix_text="", context="", language=None)
    assert flag is True
    assert full_embd.shape == (len(pre_auto) + 3 + len(suf_auto), 4)
    assert np.all(full_embd[len(pre_auto) : len(pre_auto) + 3] == -7.0)
    assert full_embd[-1, 0] == float(198)


def test_parse_asr_output_tokens_all_edge_cases(caplog: pytest.LogCaptureFixture) -> None:
    model = _FakeTokenizerModel()
    t_lang = model.register("language")
    t_zh = model.register(" Chinese")
    t_none = model.register(" None")
    t_asr = model.SPECIAL_IDS["<asr_text>"]
    t_hi = model.register("你好")
    t_world = model.register("世界")
    t_nonempty = model.register("nonempty")

    # 1. Normal auto-language output.
    text, toks = parse_asr_output_tokens(
        [t_lang, t_zh, t_asr, t_hi, t_world],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    assert text == "你好世界"
    assert toks == [t_hi, t_world]

    # 2. Silence: language None<asr_text> -> "".
    text, toks = parse_asr_output_tokens(
        [t_lang, t_none, t_asr],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    assert text == ""
    assert toks == []

    # 3. language None<asr_text>nonempty preserves nonempty!
    text, toks = parse_asr_output_tokens(
        [t_lang, t_none, t_asr, t_nonempty],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    assert text == "nonempty"
    assert toks == [t_nonempty]

    # 4. Missing <asr_text> with bare language tag -> "".
    with caplog.at_level(logging.WARNING, logger="worker.inference.asr"):
        caplog.clear()
        text, toks = parse_asr_output_tokens(
            [t_lang, t_none],
            asr_text_token_id=t_asr,
            expect_language_header=True,
            token_to_bytes=model.token_to_bytes,
        )
        assert text == ""
        assert toks == []
        assert not caplog.records

    # 5. Missing <asr_text> with actual speech -> preserve text & log privacy-safe warning (zero text!).
    with caplog.at_level(logging.WARNING, logger="worker.inference.asr"):
        caplog.clear()
        text, toks = parse_asr_output_tokens(
            [t_hi, t_world],
            asr_text_token_id=t_asr,
            expect_language_header=True,
            token_to_bytes=model.token_to_bytes,
        )
        assert text == "你好世界"
        assert toks == [t_hi, t_world]
        assert len(caplog.records) == 1
        assert "你好" not in caplog.text and "世界" not in caplog.text

    # 6. Forced language passthrough: never strips even if output looks like a language header or contains <asr_text>.
    text, toks = parse_asr_output_tokens(
        [t_lang, t_none],
        asr_text_token_id=t_asr,
        expect_language_header=False,
        token_to_bytes=model.token_to_bytes,
    )
    assert text == "language None"
    assert toks == [t_lang, t_none]

    # 7. Split UTF-8 multi-byte character across two tokens after <asr_text>.
    char_bytes = "测".encode("utf-8")
    t_b1 = model.register(char_bytes[:2])
    t_b2 = model.register(char_bytes[2:])
    text, _ = parse_asr_output_tokens(
        [t_lang, t_zh, t_asr, t_b1, t_b2],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    assert text == "测"

    # 8. Multi-segment merge after per-segment header stripping contains zero language header artifacts.
    seg1_text, _ = parse_asr_output_tokens(
        [t_lang, t_zh, t_asr, model.register("今天天气不错，我们去散步")],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    seg2_text, _ = parse_asr_output_tokens(
        [t_lang, t_zh, t_asr, model.register("我们去散步，顺便喝咖啡")],
        asr_text_token_id=t_asr,
        expect_language_header=True,
        token_to_bytes=model.token_to_bytes,
    )
    merged = merge_segment_text(merge_segment_text("", seg1_text), seg2_text)
    assert merged == "今天天气不错，我们去散步，顺便喝咖啡"
    assert "language" not in merged


def test_has_repetition_loop_short_and_multi_token_phrases() -> None:
    # Short-token loop: 15+ tokens with <= 3 unique tokens.
    assert _has_repetition_loop([1, 2] * 7) is False  # 14 tokens
    assert _has_repetition_loop([1, 2] * 7 + [1]) is True  # 15 tokens, 2 unique
    assert _has_repetition_loop([1, 2, 3] * 5) is True  # 15 tokens, 3 unique
    assert _has_repetition_loop([1, 2, 3, 4] * 3 + [1, 2, 3]) is False  # 15 tokens, 4 unique

    # Multi-token phrase loop: k in 4..16 repeated >= 4 consecutive times at tail.
    for k in (4, 7, 16):
        phrase = list(range(100, 100 + k))
        assert _has_repetition_loop([999] + phrase * 3) is False
        assert _has_repetition_loop([999] + phrase * 4) is True

    # k = 17 is outside [4, 16].
    phrase_17 = list(range(200, 217))
    assert _has_repetition_loop(phrase_17 * 4) is False


def test_decode_header_safe_bias_dual_eos_context_cap_truncation_and_retry(
    caplog: pytest.LogCaptureFixture,
) -> None:
    eng = _make_stub_engine(n_ctx=16, punctuation_bias={555: -2.5})
    model: _FakeTokenizerModel = eng.model  # type: ignore[assignment]
    t_lang = model.register("language")
    t_zh = model.register(" Chinese")
    t_asr = eng.ID_ASR_TEXT
    t_a = model.register("你")
    t_b = model.register("好")

    class _FakeBatch:
        def __init__(self, *_args, **_kwargs) -> None:
            pass

        def set_embd(self, _embd, pos=None) -> None:
            pass

        def close(self) -> None:
            pass

    class _FakeCtx:
        ptr = 1234

        def clear_kv_cache(self) -> None:
            pass

        def decode(self, _batch) -> int:
            return 0

        def decode_token(self, _tok: int) -> int:
            return 0

    eng.ctx = _FakeCtx()  # type: ignore[assignment]

    # 1. Context capacity preflight raises RuntimeError when total_len >= n_ctx or > n_batch (4096).
    with pytest.raises(RuntimeError, match="exceed decoder context capacity"):
        eng._decode(np.zeros((16, 4), dtype=np.float32))

    eng_large_ctx = _make_stub_engine(n_ctx=8192)
    eng_large_ctx.ctx = _FakeCtx()  # type: ignore[assignment]
    with pytest.raises(RuntimeError, match="exceed decoder prefill batch capacity"):
        eng_large_ctx._decode(np.zeros((4097, 4), dtype=np.float32))

    # 2. Header-safe logit bias & dual EOS (<|endoftext|> = 151643).
    sampler_events: list[tuple[bool, int]] = []
    scripted_tokens = iter([t_lang, t_zh, t_asr, t_a, t_b, eng.ID_ENDOFTEXT])

    class _ScriptedSampler:
        def __init__(self, *, logit_bias=None, **_kwargs) -> None:
            self.has_bias = bool(logit_bias)

        def sample(self, _ctx_ptr) -> int:
            tok = next(scripted_tokens)
            sampler_events.append((self.has_bias, tok))
            return tok

        def free(self) -> None:
            pass

    with (
        patch.object(asr_mod.llama, "LlamaBatch", _FakeBatch),
        patch.object(asr_mod.llama, "LlamaSampler", _ScriptedSampler),
        patch.object(asr_mod.llama, "llama_vocab_n_tokens", return_value=200000),
    ):
        res = eng._decode(np.zeros((8, 4), dtype=np.float32), expect_language_header=True)

    assert res.text == "你好"
    assert res.is_aborted is False
    assert res.is_truncated is False
    assert res.n_generate == 5
    # Tokens up to & including <asr_text> MUST be sampled WITHOUT punctuation bias;
    # tokens after <asr_text> MUST be sampled WITH punctuation bias!
    assert sampler_events == [
        (False, t_lang),
        (False, t_zh),
        (False, t_asr),
        (True, t_a),
        (True, t_b),
        (True, eng.ID_ENDOFTEXT),
    ]

    # 3. Dynamic max_new_tokens truncation guard (n_ctx=16, total_len=13 -> max_new_tokens=3).
    trunc_tokens = iter([t_a, t_b, t_a, t_b])  # 4th token is not EOS -> truncated!

    class _TruncSampler:
        def __init__(self, **_kwargs) -> None:
            pass

        def sample(self, _ctx_ptr) -> int:
            return next(trunc_tokens)

        def free(self) -> None:
            pass

    with (
        caplog.at_level(logging.WARNING, logger="worker.inference.asr"),
        patch.object(asr_mod.llama, "LlamaBatch", _FakeBatch),
        patch.object(asr_mod.llama, "LlamaSampler", _TruncSampler),
        patch.object(asr_mod.llama, "llama_vocab_n_tokens", return_value=200000),
    ):
        caplog.clear()
        res_trunc = eng._decode(np.zeros((13, 4), dtype=np.float32), expect_language_header=False)

    assert res_trunc.is_truncated is True
    assert res_trunc.text == "你 好 你".replace(" ", "")
    assert len(caplog.records) == 1
    assert "你" not in caplog.text and "好" not in caplog.text

    # 4. safe_decode retry schedule: greedy -> (0.2, 40, 0.85) -> (0.4, 40, 0.85) -> (0.6, 40, 0.85).
    seen_calls: list[tuple[float, int, float]] = []

    def _fake_decode(_full_embd, *, expect_language_header=False, temperature=0.0, top_k=50, top_p=1.0):
        seen_calls.append((temperature, top_k, top_p))
        r = asr_mod.DecodeResult()
        if len(seen_calls) < 3:
            r.is_aborted = True
        else:
            r.text = "ok"
        return r

    with patch.object(eng, "_decode", side_effect=_fake_decode):
        ok_res = eng.safe_decode(np.zeros((4, 4), dtype=np.float32), expect_language_header=True)
    assert ok_res.text == "ok"
    assert seen_calls == [
        (0.0, 50, 1.0),
        (0.2, 40, 0.85),
        (0.4, 40, 0.85),
    ]

    # All 4 attempts abort -> raises RuntimeError after trying temp 0.6.
    seen_calls.clear()

    def _always_abort(_full_embd, *, expect_language_header=False, temperature=0.0, top_k=50, top_p=1.0):
        seen_calls.append((temperature, top_k, top_p))
        return asr_mod.DecodeResult(is_aborted=True)

    with patch.object(eng, "_decode", side_effect=_always_abort):
        with pytest.raises(RuntimeError, match="after 4 attempts"):
            eng.safe_decode(np.zeros((4, 4), dtype=np.float32))
    assert seen_calls == [
        (0.0, 50, 1.0),
        (0.2, 40, 0.85),
        (0.4, 40, 0.85),
        (0.6, 40, 0.85),
    ]

    # Non-zero initial temperature also stays within the bounded <= 0.6 retry cap.
    seen_calls.clear()
    with patch.object(eng, "_decode", side_effect=_always_abort):
        with pytest.raises(RuntimeError, match="after 4 attempts"):
            eng.safe_decode(np.zeros((4, 4), dtype=np.float32), temperature=0.3)
    assert seen_calls == [
        (0.3, 40, 0.85),
        (0.4, 40, 0.85),
        (0.5, 40, 0.85),
        (0.6, 40, 0.85),
    ]


def test_llama_sampler_init_penalties_four_arg_abi_live() -> None:
    """Verify llama_sampler_init_penalties uses 4-arg b10621 ABI against real llama.dll."""
    candidate_dirs = [
        REPO_ROOT / "dist" / "voice-input" / "llama",
        Path(r"C:\apps\CapsWriter-Offline\models\llama"),
    ]
    llama_dir = next((d for d in candidate_dirs if (d / "llama.dll").is_file()), None)
    if llama_dir is None:
        pytest.skip("No local llama.dll available for ABI test")

    was_initialized = llama_mod._initialized
    llama_mod.init(llama_dir)
    try:
        assert llama_mod.llama_sampler_init_penalties is not None
        assert llama_mod.llama_sampler_init_penalties.argtypes == [
            ctypes.c_int32,
            ctypes.c_float,
            ctypes.c_float,
            ctypes.c_float,
        ]
        sampler = llama_mod.LlamaSampler(
            temperature=0.2,
            top_k=40,
            top_p=0.85,
            repeat_penalty=1.05,
            frequency_penalty=0.1,
            presence_penalty=0.1,
            penalty_last_n=64,
            seed=42,
        )
        assert sampler.ptr is not None
        sampler.free()
        assert sampler.ptr is None
    finally:
        if not was_initialized:
            llama_mod.shutdown_backend()
