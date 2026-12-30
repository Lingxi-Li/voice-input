# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""NumPy Whisper Mel feature extractor and split ONNX Qwen3 audio encoder."""

from __future__ import annotations

import logging
import os
import time
from pathlib import Path

import numpy as np
import onnxruntime as ort

logger = logging.getLogger(__name__)


class FastWhisperMel:
    """Pure-NumPy Whisper-compatible Mel spectrogram extractor (no librosa/numba overhead)."""

    def __init__(
        self,
        filter_path: str | None = None,
        n_mels: int = 128,
        sr: int = 16000,
        n_fft: int = 400,
        f_min: int = 0,
        f_max: int = 8000,
        norm: str | None = "slaney",
        mel_scale: str = "slaney",
    ) -> None:
        self.n_fft = n_fft
        self.hop_length = 160
        self.n_mels = n_mels

        if filter_path and os.path.exists(filter_path):
            self.filters = np.load(filter_path)
        else:
            self.filters = self._generate_filters(sr, n_fft, n_mels, f_min, f_max, norm, mel_scale)

        self.window = 0.5 - 0.5 * np.cos(2 * np.pi * np.arange(self.n_fft) / self.n_fft)

    def _generate_filters(
        self,
        sr: int,
        n_fft: int,
        n_mels: int,
        f_min: int,
        f_max: int,
        norm: str | None,
        mel_scale: str,
    ) -> np.ndarray:
        def hz_to_mel(freq, scale):
            if scale == "htk":
                return 2595.0 * np.log10(1.0 + (freq / 700.0))
            f_min_sl, f_sp_sl = 0.0, 200.0 / 3
            mels = (freq - f_min_sl) / f_sp_sl
            min_log_hz, logstep = 1000.0, np.log(6.4) / 27.0
            min_log_mel = (min_log_hz - f_min_sl) / f_sp_sl
            if isinstance(freq, np.ndarray):
                mask = freq >= min_log_hz
                mels[mask] = min_log_mel + np.log(freq[mask] / min_log_hz) / logstep
            elif freq >= min_log_hz:
                mels = min_log_mel + np.log(freq / min_log_hz) / logstep
            return mels

        def mel_to_hz(mels, scale):
            if scale == "htk":
                return 700.0 * (10.0 ** (mels / 2595.0) - 1.0)
            f_min_sl, f_sp_sl = 0.0, 200.0 / 3
            freqs = f_min_sl + f_sp_sl * mels
            min_log_hz, logstep = 1000.0, np.log(6.4) / 27.0
            min_log_mel = (min_log_hz - f_min_sl) / f_sp_sl
            if isinstance(mels, np.ndarray):
                mask = mels >= min_log_mel
                freqs[mask] = min_log_hz * np.exp(logstep * (mels[mask] - min_log_mel))
            elif mels >= min_log_mel:
                freqs = min_log_hz * np.exp(logstep * (mels - min_log_mel))
            return freqs

        n_freqs = n_fft // 2 + 1
        all_freqs = np.linspace(0, sr // 2, n_freqs)
        m_pts = np.linspace(hz_to_mel(f_min, mel_scale), hz_to_mel(f_max, mel_scale), n_mels + 2)
        f_pts = mel_to_hz(m_pts, mel_scale)
        f_diff = f_pts[1:] - f_pts[:-1]
        slopes = f_pts[np.newaxis, :] - all_freqs[:, np.newaxis]
        down_slopes = (-1.0 * slopes[:, :-2]) / f_diff[:-1]
        up_slopes = slopes[:, 2:] / f_diff[1:]
        fb = np.maximum(0, np.minimum(down_slopes, up_slopes))

        if norm == "slaney":
            enorm = 2.0 / (f_pts[2 : n_mels + 2] - f_pts[:n_mels])
            fb *= enorm[np.newaxis, :]

        return fb.astype(np.float32)

    def __call__(self, audio: np.ndarray, dtype=np.float32) -> np.ndarray:
        wav = np.asarray(audio, dtype=np.float32)
        if wav.ndim != 1:
            wav = wav.reshape(-1)
        wav = np.nan_to_num(wav, nan=0.0, posinf=1.0, neginf=-1.0)

        n_frames_out = wav.shape[-1] // self.hop_length
        if n_frames_out <= 0:
            return np.zeros((self.n_mels, 0), dtype=dtype)

        peak = float(np.max(np.abs(wav)))
        if peak > 1.0:
            wav = np.clip(wav / peak, -1.0, 1.0)

        pad_len = int(self.n_fft // 2)
        pad_mode = "reflect" if wav.shape[-1] > pad_len else "constant"
        y = np.pad(wav, pad_len, mode=pad_mode)

        num_frames = 1 + (len(y) - self.n_fft) // self.hop_length
        shape = (self.n_fft, num_frames)
        strides = (y.itemsize, self.hop_length * y.itemsize)
        frames = np.lib.stride_tricks.as_strided(y, shape=shape, strides=strides)

        stft_res = np.fft.rfft(frames * self.window[:, np.newaxis], axis=0)
        magnitudes = (np.abs(stft_res) ** 2)[:, :n_frames_out]
        mel_spec = np.dot(self.filters.T, magnitudes)

        log_spec = np.log10(np.maximum(mel_spec, 1e-10))
        log_spec = np.maximum(log_spec, log_spec.max() - 8.0)
        log_spec = (log_spec + 4.0) / 4.0

        return log_spec.astype(dtype)


# Qwen3-ASR-1.7B config: n_window=50 (100 mel frames = 1s = 13 CNN tokens),
# n_window_infer=800 (8s = 104 tokens per block-diagonal self-attention window).
ENCODER_WINDOW_TOKENS = 104


def build_encoder_attention_mask(
    batch: int,
    seq_len: int,
    total_len: int,
    dtype: np.dtype | type = np.float32,
    window_tokens: int = ENCODER_WINDOW_TOKENS,
) -> np.ndarray:
    """Build Qwen3-ASR block-diagonal encoder attention mask with DML padding safety."""
    if batch <= 0:
        raise ValueError(f"batch must be positive, got {batch}")
    if seq_len < 0 or total_len < seq_len:
        raise ValueError(f"Invalid lengths: seq_len={seq_len}, total_len={total_len}")
    if window_tokens <= 0:
        raise ValueError(f"window_tokens must be positive, got {window_tokens}")

    mask = np.full((batch, 1, total_len, total_len), -10000.0, dtype=dtype)
    for start in range(0, seq_len, window_tokens):
        end = min(seq_len, start + window_tokens)
        mask[:, :, start:end, start:end] = 0.0

    # Keep padded query rows non-empty so softmax never sees an all-masked row and produces NaN.
    if total_len > seq_len:
        mask[:, :, seq_len:total_len, seq_len:total_len] = 0.0

    return mask


def get_feat_extract_output_lengths(input_lengths: int) -> int:
    """Compute exact valid Qwen3 frontend output frame count from Mel frame length."""
    input_lengths_leave = input_lengths % 100
    feat_lengths = (input_lengths_leave - 1) // 2 + 1
    output_lengths = ((feat_lengths - 1) // 2 + 1 - 1) // 2 + 1 + (input_lengths // 100) * 13
    return int(output_lengths)


class QwenAudioEncoder:
    """Split ONNX Qwen3 audio encoder (Frontend conv chunks + Backend Transformer)."""

    def __init__(
        self,
        frontend_path: str,
        backend_path: str,
        onnx_provider: str = "CPU",
        dml_pad_to: int = 30,
        warmup_encoder: bool = False,
    ) -> None:
        self.onnx_provider = onnx_provider.upper()
        self.active_dml = False
        self.dml_pad_to = dml_pad_to
        self.h_target_len = self.dml_pad_to * 13

        sess_opts = ort.SessionOptions()
        sess_opts.log_severity_level = 3
        sess_opts.add_session_config_entry("session.intra_op.allow_spinning", "0")
        sess_opts.add_session_config_entry("session.inter_op.allow_spinning", "0")
        sess_opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL

        available_providers = ort.get_available_providers()
        providers: list = ["CPUExecutionProvider"]

        if self.onnx_provider in ("TRT", "TENSORRT") and "TensorrtExecutionProvider" in available_providers:
            providers.insert(
                0,
                (
                    "TensorrtExecutionProvider",
                    {
                        "trt_fp16_enable": True,
                        "trt_engine_cache_enable": True,
                        "trt_engine_cache_path": str(Path(backend_path).parent / "trt_cache"),
                    },
                ),
            )
        elif self.onnx_provider == "DML" and "DmlExecutionProvider" in available_providers:
            providers.insert(0, "DmlExecutionProvider")
            self.active_dml = True
        elif self.onnx_provider == "CUDA" and "CUDAExecutionProvider" in available_providers:
            providers.insert(0, "CUDAExecutionProvider")

        logger.info(
            "Loading split ONNX encoder (provider=%s, frontend=%s, backend=%s)",
            providers[0],
            os.path.basename(frontend_path),
            os.path.basename(backend_path),
        )

        self.sess_fe: ort.InferenceSession | None = ort.InferenceSession(
            frontend_path, sess_options=sess_opts, providers=providers
        )
        self.sess_be: ort.InferenceSession | None = ort.InferenceSession(
            backend_path, sess_options=sess_opts, providers=providers
        )
        self.mel_extractor = FastWhisperMel()

        try:
            fe_input_type = self.sess_fe.get_inputs()[0].type
            self.input_dtype = np.float16 if "float16" in fe_input_type else np.float32
        except Exception:
            self.input_dtype = np.float32

        if warmup_encoder:
            dur = float(self.dml_pad_to) if (self.dml_pad_to > 0 and self.active_dml) else 2.0
            dummy_wav = np.zeros(int(16000 * dur), dtype=np.float32)
            self.encode(dummy_wav)

    def _run_frontend(self, mel: np.ndarray) -> np.ndarray:
        assert self.sess_fe is not None
        t_frames = mel.shape[1]
        pad_len = (100 - (t_frames % 100)) % 100
        if pad_len > 0:
            mel = np.pad(mel, ((0, 0), (0, pad_len)), mode="constant")

        mel_input = mel[np.newaxis, ...]
        num_chunks = mel_input.shape[2] // 100
        fe_outputs = []
        chunk_size = 100

        for i in range(num_chunks):
            start = i * chunk_size
            chunk = mel_input[:, :, start : start + chunk_size]
            out = self.sess_fe.run(None, {"chunk_mel": chunk})[0]
            fe_outputs.append(out)

        hidden_states = np.concatenate(fe_outputs, axis=1)
        t_out = get_feat_extract_output_lengths(t_frames)
        return hidden_states[:, :t_out, :]

    def _run_backend(self, hidden_states: np.ndarray) -> np.ndarray:
        assert self.sess_be is not None
        batch, seq_len, _dim = hidden_states.shape

        if self.active_dml and seq_len < self.h_target_len:
            total_len = self.h_target_len
            pad_width = total_len - seq_len
            hidden_input = np.pad(hidden_states, ((0, 0), (0, pad_width), (0, 0)), mode="constant")
        else:
            total_len = seq_len
            hidden_input = hidden_states

        mask = build_encoder_attention_mask(
            batch=batch,
            seq_len=seq_len,
            total_len=total_len,
            dtype=self.input_dtype,
        )

        audio_embd = self.sess_be.run(
            None,
            {
                "hidden_states": hidden_input,
                "attention_mask": mask,
            },
        )[0]

        if audio_embd.shape[1] > seq_len:
            audio_embd = audio_embd[:, :seq_len, :]
        return audio_embd

    def encode(self, audio: np.ndarray) -> tuple[np.ndarray, float]:
        """Encode 16 kHz float32 mono waveform into audio embeddings."""
        t0 = time.perf_counter()
        mel = self.mel_extractor(audio, dtype=self.input_dtype)
        hidden_states = self._run_frontend(mel)
        audio_embd = self._run_backend(hidden_states)
        if audio_embd.ndim == 3:
            audio_embd = audio_embd[0]
        return audio_embd, time.perf_counter() - t0

    def close(self) -> None:
        self.sess_fe = None
        self.sess_be = None
