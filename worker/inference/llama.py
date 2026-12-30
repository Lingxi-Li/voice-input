# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""ctypes Python bindings for llama.cpp (b10621 ABI)."""

from __future__ import annotations

import ctypes
import logging
import os
import struct
import sys
import threading
import time
from pathlib import Path
from typing import Optional, Union

import numpy as np
from gguf.constants import GGML_QUANT_SIZES, GGMLQuantizationType
from gguf.quants import dequantize

logger = logging.getLogger(__name__)

# =========================================================================
# Type Definitions
# =========================================================================

llama_token = ctypes.c_int32
llama_pos = ctypes.c_int32
llama_seq_id = ctypes.c_int32


class llama_model_params(ctypes.Structure):
    _fields_ = [
        ("devices", ctypes.POINTER(ctypes.c_void_p)),
        ("tensor_buft_overrides", ctypes.POINTER(ctypes.c_void_p)),
        ("n_gpu_layers", ctypes.c_int32),
        ("split_mode", ctypes.c_int32),
        ("load_mode", ctypes.c_int32),
        ("main_gpu", ctypes.c_int32),
        ("tensor_split", ctypes.POINTER(ctypes.c_float)),
        ("progress_callback", ctypes.CFUNCTYPE(ctypes.c_bool, ctypes.c_float, ctypes.c_void_p)),
        ("progress_callback_user_data", ctypes.c_void_p),
        ("kv_overrides", ctypes.POINTER(ctypes.c_void_p)),
        ("vocab_only", ctypes.c_bool),
        ("check_tensors", ctypes.c_bool),
        ("use_extra_bufts", ctypes.c_bool),
        ("no_host", ctypes.c_bool),
        ("no_alloc", ctypes.c_bool),
        ("load_mtp", ctypes.c_bool),
    ]


class llama_context_params(ctypes.Structure):
    _fields_ = [
        ("n_ctx", ctypes.c_uint32),
        ("n_batch", ctypes.c_uint32),
        ("n_ubatch", ctypes.c_uint32),
        ("n_seq_max", ctypes.c_uint32),
        ("n_rs_seq", ctypes.c_uint32),
        ("n_outputs_max", ctypes.c_uint32),
        ("n_outputs_max_per_seq", ctypes.c_uint32),
        ("n_threads", ctypes.c_int32),
        ("n_threads_batch", ctypes.c_int32),
        ("ctx_type", ctypes.c_int32),
        ("rope_scaling_type", ctypes.c_int32),
        ("pooling_type", ctypes.c_int32),
        ("attention_type", ctypes.c_int32),
        ("flash_attn_type", ctypes.c_int32),
        ("rope_freq_base", ctypes.c_float),
        ("rope_freq_scale", ctypes.c_float),
        ("yarn_ext_factor", ctypes.c_float),
        ("yarn_attn_factor", ctypes.c_float),
        ("yarn_beta_fast", ctypes.c_float),
        ("yarn_beta_slow", ctypes.c_float),
        ("yarn_orig_ctx", ctypes.c_uint32),
        ("defrag_thold", ctypes.c_float),
        ("cb_eval", ctypes.c_void_p),
        ("cb_eval_user_data", ctypes.c_void_p),
        ("type_k", ctypes.c_int32),
        ("type_v", ctypes.c_int32),
        ("abort_callback", ctypes.c_void_p),
        ("abort_callback_data", ctypes.c_void_p),
        ("embeddings", ctypes.c_bool),
        ("offload_kqv", ctypes.c_bool),
        ("no_perf", ctypes.c_bool),
        ("op_offload", ctypes.c_bool),
        ("swa_full", ctypes.c_bool),
        ("kv_unified", ctypes.c_bool),
        ("samplers", ctypes.POINTER(ctypes.c_void_p)),
        ("n_samplers", ctypes.c_size_t),
        ("ctx_other", ctypes.c_void_p),
    ]


class llama_sampler_chain_params(ctypes.Structure):
    _fields_ = [
        ("no_perf", ctypes.c_bool),
    ]


class llama_logit_bias(ctypes.Structure):
    _fields_ = [
        ("token", llama_token),
        ("bias", ctypes.c_float),
    ]


class llama_batch(ctypes.Structure):
    _fields_ = [
        ("n_tokens", ctypes.c_int32),
        ("token", ctypes.POINTER(llama_token)),
        ("embd", ctypes.POINTER(ctypes.c_float)),
        ("pos", ctypes.POINTER(llama_pos)),
        ("n_seq_id", ctypes.POINTER(ctypes.c_int32)),
        ("seq_id", ctypes.POINTER(ctypes.POINTER(llama_seq_id))),
        ("logits", ctypes.POINTER(ctypes.c_int8)),
    ]


# =========================================================================
# Library State & Bindings
# =========================================================================

_init_lock = threading.Lock()
_initialized = False
_dll_dir_handle = None
_log_callback_ref = None
_ggml_log_callback_ref = None

llama = None
ggml = None
ggml_base = None

llama_log_set = None
llama_backend_init = None
llama_backend_free = None
llama_model_default_params = None
llama_model_load_from_file = None
llama_model_free = None
llama_model_get_vocab = None
llama_model_n_embd = None
llama_context_default_params = None
llama_init_from_model = None
llama_free = None
llama_batch_init = None
llama_batch_free = None
llama_batch_get_one = None
llama_decode = None
llama_get_logits = None
llama_get_logits_ith = None
llama_get_embeddings = None
llama_tokenize = None
llama_vocab_n_tokens = None
llama_vocab_eos = None
llama_token_to_piece = None
llama_get_memory = None
llama_memory_clear = None

llama_sampler_chain_default_params = None
llama_sampler_chain_init = None
llama_sampler_chain_add = None
llama_sampler_init_greedy = None
llama_sampler_init_dist = None
llama_sampler_init_temp = None
llama_sampler_init_top_k = None
llama_sampler_init_top_p = None
llama_sampler_sample = None
llama_sampler_free = None
llama_sampler_init_min_p = None
llama_sampler_init_penalties = None
llama_sampler_accept = None
llama_sampler_init_logit_bias = None

_LOG_CALLBACK = ctypes.CFUNCTYPE(None, ctypes.c_int, ctypes.c_char_p, ctypes.c_void_p)


def _native_log_callback(level: int, message: bytes | None, _user_data: int | None) -> None:
    """Route native ggml/llama.cpp log messages into Python logging.

    ggml_log_level values: 0=NONE, 1=DEBUG, 2=INFO, 3=WARN, 4=ERROR, 5=CONT.
    """
    if not message:
        return
    try:
        msg_str = message.decode("utf-8", errors="replace").strip()
        if not msg_str or msg_str in (".", "\n"):
            return
        if level == 4:
            logger.error("[llama.cpp] %s", msg_str)
        elif level == 3:
            logger.warning("[llama.cpp] %s", msg_str)
        else:
            logger.debug("[llama.cpp] %s", msg_str)
    except Exception:
        pass


def _bind_llama_lib(lib_dir: Path) -> None:
    global llama, ggml, ggml_base
    global llama_log_set, llama_backend_init, llama_backend_free
    global llama_model_default_params, llama_model_load_from_file, llama_model_free, llama_model_get_vocab
    global llama_context_default_params, llama_init_from_model, llama_free
    global llama_batch_init, llama_batch_free, llama_batch_get_one
    global llama_decode, llama_get_logits, llama_get_logits_ith, llama_get_embeddings, llama_tokenize
    global llama_get_memory, llama_memory_clear, llama_model_n_embd
    global llama_vocab_n_tokens, llama_vocab_eos, llama_token_to_piece
    global llama_sampler_chain_default_params, llama_sampler_chain_init, llama_sampler_chain_add
    global llama_sampler_init_greedy, llama_sampler_init_dist, llama_sampler_init_temp
    global llama_sampler_init_top_k, llama_sampler_init_top_p, llama_sampler_sample, llama_sampler_free
    global llama_sampler_init_min_p, llama_sampler_init_penalties, llama_sampler_accept
    global llama_sampler_init_logit_bias
    global _log_callback_ref, _ggml_log_callback_ref

    if sys.platform == "win32":
        ggml_dll = "ggml.dll"
        ggml_base_dll = "ggml-base.dll"
        llama_dll = "llama.dll"
    elif sys.platform == "darwin":
        ggml_dll = "libggml.dylib"
        ggml_base_dll = "libggml-base.dylib"
        llama_dll = "libllama.dylib"
    else:
        ggml_dll = "libggml.so"
        ggml_base_dll = "libggml-base.so"
        llama_dll = "libllama.so"

    ggml_base = ctypes.CDLL(str(lib_dir / ggml_base_dll))
    ggml = ctypes.CDLL(str(lib_dir / ggml_dll))
    llama = ctypes.CDLL(str(lib_dir / llama_dll))

    # Install log callbacks before loading dynamic ggml backends so stdout/stderr stay clean.
    _log_callback_ref = _LOG_CALLBACK(_native_log_callback)
    if hasattr(ggml_base, "ggml_log_set"):
        _ggml_log_callback_ref = _LOG_CALLBACK(_native_log_callback)
        ggml_log_set = ggml_base.ggml_log_set
        ggml_log_set.argtypes = [_LOG_CALLBACK, ctypes.c_void_p]
        ggml_log_set.restype = None
        ggml_log_set(_ggml_log_callback_ref, None)

    llama_log_set = llama.llama_log_set
    llama_log_set.argtypes = [_LOG_CALLBACK, ctypes.c_void_p]
    llama_log_set.restype = None
    llama_log_set(_log_callback_ref, None)

    ggml_backend_load_all = ggml.ggml_backend_load_all
    ggml_backend_load_all.argtypes = []
    ggml_backend_load_all.restype = None
    ggml_backend_load_all()

    llama_backend_init = llama.llama_backend_init
    llama_backend_init.argtypes = []
    llama_backend_init.restype = None
    llama_backend_init()

    llama_backend_free = llama.llama_backend_free
    llama_backend_free.argtypes = []
    llama_backend_free.restype = None

    llama_model_default_params = llama.llama_model_default_params
    llama_model_default_params.argtypes = []
    llama_model_default_params.restype = llama_model_params

    llama_model_load_from_file = llama.llama_model_load_from_file
    llama_model_load_from_file.argtypes = [ctypes.c_char_p, llama_model_params]
    llama_model_load_from_file.restype = ctypes.c_void_p

    llama_model_free = llama.llama_model_free
    llama_model_free.argtypes = [ctypes.c_void_p]
    llama_model_free.restype = None

    llama_model_get_vocab = llama.llama_model_get_vocab
    llama_model_get_vocab.argtypes = [ctypes.c_void_p]
    llama_model_get_vocab.restype = ctypes.c_void_p

    llama_model_n_embd = llama.llama_model_n_embd
    llama_model_n_embd.argtypes = [ctypes.c_void_p]
    llama_model_n_embd.restype = ctypes.c_int32

    llama_context_default_params = llama.llama_context_default_params
    llama_context_default_params.argtypes = []
    llama_context_default_params.restype = llama_context_params

    llama_init_from_model = llama.llama_init_from_model
    llama_init_from_model.argtypes = [ctypes.c_void_p, llama_context_params]
    llama_init_from_model.restype = ctypes.c_void_p

    llama_free = llama.llama_free
    llama_free.argtypes = [ctypes.c_void_p]
    llama_free.restype = None

    llama_batch_init = llama.llama_batch_init
    llama_batch_init.argtypes = [ctypes.c_int32, ctypes.c_int32, ctypes.c_int32]
    llama_batch_init.restype = llama_batch

    llama_batch_free = llama.llama_batch_free
    llama_batch_free.argtypes = [llama_batch]
    llama_batch_free.restype = None

    llama_batch_get_one = llama.llama_batch_get_one
    llama_batch_get_one.argtypes = [ctypes.POINTER(llama_token), ctypes.c_int32]
    llama_batch_get_one.restype = llama_batch

    llama_decode = llama.llama_decode
    llama_decode.argtypes = [ctypes.c_void_p, llama_batch]
    llama_decode.restype = ctypes.c_int32

    llama_get_logits = llama.llama_get_logits
    llama_get_logits.argtypes = [ctypes.c_void_p]
    llama_get_logits.restype = ctypes.POINTER(ctypes.c_float)

    llama_get_logits_ith = llama.llama_get_logits_ith
    llama_get_logits_ith.argtypes = [ctypes.c_void_p, ctypes.c_int32]
    llama_get_logits_ith.restype = ctypes.POINTER(ctypes.c_float)

    llama_get_embeddings = llama.llama_get_embeddings
    llama_get_embeddings.argtypes = [ctypes.c_void_p]
    llama_get_embeddings.restype = ctypes.POINTER(ctypes.c_float)

    llama_tokenize = llama.llama_tokenize
    llama_tokenize.argtypes = [
        ctypes.c_void_p,
        ctypes.c_char_p,
        ctypes.c_int32,
        ctypes.POINTER(llama_token),
        ctypes.c_int32,
        ctypes.c_bool,
        ctypes.c_bool,
    ]
    llama_tokenize.restype = ctypes.c_int32

    llama_vocab_n_tokens = llama.llama_vocab_n_tokens
    llama_vocab_n_tokens.argtypes = [ctypes.c_void_p]
    llama_vocab_n_tokens.restype = ctypes.c_int32

    llama_vocab_eos = llama.llama_vocab_eos
    llama_vocab_eos.argtypes = [ctypes.c_void_p]
    llama_vocab_eos.restype = llama_token

    llama_token_to_piece = llama.llama_token_to_piece
    llama_token_to_piece.argtypes = [
        ctypes.c_void_p,
        llama_token,
        ctypes.c_char_p,
        ctypes.c_int32,
        ctypes.c_int32,
        ctypes.c_bool,
    ]
    llama_token_to_piece.restype = ctypes.c_int

    llama_get_memory = llama.llama_get_memory
    llama_get_memory.argtypes = [ctypes.c_void_p]
    llama_get_memory.restype = ctypes.c_void_p

    llama_memory_clear = llama.llama_memory_clear
    llama_memory_clear.argtypes = [ctypes.c_void_p, ctypes.c_bool]
    llama_memory_clear.restype = None

    llama_sampler_chain_default_params = llama.llama_sampler_chain_default_params
    llama_sampler_chain_default_params.argtypes = []
    llama_sampler_chain_default_params.restype = llama_sampler_chain_params

    llama_sampler_chain_init = llama.llama_sampler_chain_init
    llama_sampler_chain_init.argtypes = [llama_sampler_chain_params]
    llama_sampler_chain_init.restype = ctypes.c_void_p

    llama_sampler_chain_add = llama.llama_sampler_chain_add
    llama_sampler_chain_add.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    llama_sampler_chain_add.restype = None

    llama_sampler_init_greedy = llama.llama_sampler_init_greedy
    llama_sampler_init_greedy.argtypes = []
    llama_sampler_init_greedy.restype = ctypes.c_void_p

    llama_sampler_init_dist = llama.llama_sampler_init_dist
    llama_sampler_init_dist.argtypes = [ctypes.c_uint32]
    llama_sampler_init_dist.restype = ctypes.c_void_p

    llama_sampler_init_temp = llama.llama_sampler_init_temp
    llama_sampler_init_temp.argtypes = [ctypes.c_float]
    llama_sampler_init_temp.restype = ctypes.c_void_p

    llama_sampler_init_top_k = llama.llama_sampler_init_top_k
    llama_sampler_init_top_k.argtypes = [ctypes.c_int32]
    llama_sampler_init_top_k.restype = ctypes.c_void_p

    llama_sampler_init_top_p = llama.llama_sampler_init_top_p
    llama_sampler_init_top_p.argtypes = [ctypes.c_float, ctypes.c_size_t]
    llama_sampler_init_top_p.restype = ctypes.c_void_p

    llama_sampler_sample = llama.llama_sampler_sample
    llama_sampler_sample.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int32]
    llama_sampler_sample.restype = llama_token

    llama_sampler_free = llama.llama_sampler_free
    llama_sampler_free.argtypes = [ctypes.c_void_p]
    llama_sampler_free.restype = None

    llama_sampler_init_logit_bias = llama.llama_sampler_init_logit_bias
    llama_sampler_init_logit_bias.argtypes = [ctypes.c_int32, ctypes.c_int32, ctypes.POINTER(llama_logit_bias)]
    llama_sampler_init_logit_bias.restype = ctypes.c_void_p

    llama_sampler_init_min_p = llama.llama_sampler_init_min_p
    llama_sampler_init_min_p.argtypes = [ctypes.c_float, ctypes.c_size_t]
    llama_sampler_init_min_p.restype = ctypes.c_void_p

    llama_sampler_init_penalties = llama.llama_sampler_init_penalties
    llama_sampler_init_penalties.argtypes = [
        ctypes.c_int32,
        ctypes.c_int32,
        ctypes.c_float,
        ctypes.c_float,
        ctypes.c_float,
    ]
    llama_sampler_init_penalties.restype = ctypes.c_void_p

    llama_sampler_accept = llama.llama_sampler_accept
    llama_sampler_accept.argtypes = [ctypes.c_void_p, llama_token]
    llama_sampler_accept.restype = None


def init(lib_dir: str | Path) -> bool:
    """Initialize llama.cpp bindings from the given DLL directory."""
    global _initialized, _dll_dir_handle
    with _init_lock:
        if _initialized:
            return True

        resolved_dir = Path(lib_dir).resolve()
        if not resolved_dir.is_dir():
            raise FileNotFoundError(f"llama.cpp DLL directory does not exist: {resolved_dir}")

        original_cwd = Path.cwd()
        os.environ["PATH"] = str(resolved_dir) + os.pathsep + os.environ.get("PATH", "")
        if hasattr(os, "add_dll_directory"):
            _dll_dir_handle = os.add_dll_directory(str(resolved_dir))

        os.chdir(resolved_dir)
        try:
            logger.info("Initializing llama.cpp from %s", resolved_dir)
            _bind_llama_lib(resolved_dir)
            _initialized = True
        finally:
            os.chdir(original_cwd)

        return True


def shutdown_backend() -> None:
    """Release llama.cpp backend resources cleanly."""
    global _initialized
    with _init_lock:
        if _initialized and llama_backend_free is not None:
            try:
                llama_backend_free()
            except Exception as exc:
                logger.warning("llama_backend_free raised an error: %s", exc)
            _initialized = False


# =========================================================================
# High-Level Wrappers
# =========================================================================


class LlamaModel:
    """Managed wrapper around llama_model*."""

    def __init__(self, path: str | Path, n_gpu_layers: int = -1, use_gpu: bool = True) -> None:
        self.ptr = self._load_model(path, n_gpu_layers=n_gpu_layers, use_gpu=use_gpu)
        self.vocab = llama_model_get_vocab(self.ptr)
        self.n_embd = llama_model_n_embd(self.ptr)
        self.eos_token = llama_vocab_eos(self.vocab)

    def _load_model(self, model_path: str | Path, n_gpu_layers: int = -1, use_gpu: bool = True) -> int:
        resolved = Path(model_path)
        if not resolved.is_file():
            raise FileNotFoundError(f"GGUF model file not found: {resolved}")

        model_params = llama_model_default_params()
        model_params.n_gpu_layers = n_gpu_layers
        if not use_gpu:
            model_params.devices = (ctypes.c_void_p * 1)(None)

        model = llama_model_load_from_file(resolved.as_posix().encode("utf-8"), model_params)
        if not model:
            raise RuntimeError(f"llama.cpp failed to load model: {resolved}")
        return model

    def tokenize(self, text: str, add_special: bool = False, parse_special: bool = True) -> list[int]:
        return text_to_tokens(self.vocab, text, add_special, parse_special)

    def token_to_bytes(self, token_id: int) -> bytes:
        return token_to_bytes(self.vocab, token_id)

    def token_to_piece(self, token_id: int) -> str:
        return self.token_to_bytes(token_id).decode("utf-8", errors="replace")

    def token_to_id(self, text: str) -> int:
        res = self.tokenize(text, add_special=False, parse_special=True)
        return res[0] if res else -1

    def close(self) -> None:
        if getattr(self, "ptr", None):
            llama_model_free(self.ptr)
            self.ptr = None

    def __del__(self) -> None:
        try:
            self.close()
        except Exception:
            pass


class LlamaContext:
    """Managed wrapper around llama_context*."""

    def __init__(
        self,
        model: LlamaModel,
        n_ctx: int = 2048,
        n_batch: int = 2048,
        n_ubatch: int = 512,
        n_seq_max: int = 1,
        embeddings: bool = False,
        pooling_type: int = 0,
        flash_attn: bool = True,
        offload_kqv: bool = True,
        no_perf: bool = True,
        n_threads: Optional[int] = None,
        n_threads_batch: Optional[int] = None,
    ) -> None:
        self.model = model
        self._single_token = (llama_token * 1)()

        params = llama_context_default_params()
        params.n_ctx = n_ctx
        params.n_batch = n_batch
        params.n_ubatch = n_ubatch
        params.n_seq_max = n_seq_max
        params.embeddings = embeddings
        params.pooling_type = pooling_type
        params.flash_attn_type = 1 if flash_attn else 0
        params.offload_kqv = offload_kqv
        params.no_perf = no_perf

        cpu_count = os.cpu_count() or 4
        params.n_threads = n_threads if n_threads else max(1, cpu_count // 2)
        params.n_threads_batch = n_threads_batch if n_threads_batch else (n_threads if n_threads else cpu_count)

        self.ptr = llama_init_from_model(model.ptr, params)
        if not self.ptr:
            raise RuntimeError("llama.cpp context initialization failed")

    def decode(self, batch: Union[LlamaBatch, llama_batch]) -> int:
        struct_val = batch.struct if hasattr(batch, "struct") else batch
        return llama_decode(self.ptr, struct_val)

    def decode_token(self, token_id: int) -> int:
        """Decode a single generated token while keeping the token buffer alive across the C call."""
        self._single_token[0] = token_id
        one_batch = llama_batch_get_one(self._single_token, 1)
        return llama_decode(self.ptr, one_batch)

    def clear_kv_cache(self) -> None:
        mem = llama_get_memory(self.ptr)
        llama_memory_clear(mem, True)

    def close(self) -> None:
        if getattr(self, "ptr", None):
            llama_free(self.ptr)
            self.ptr = None

    def __del__(self) -> None:
        try:
            self.close()
        except Exception:
            pass


class LlamaBatch:
    """Managed wrapper around llama_batch supporting direct embedding injection."""

    def __init__(self, n_tokens: int, embd_dim: int = 0, n_seq_max: int = 1) -> None:
        self.struct = llama_batch_init(n_tokens, embd_dim, n_seq_max)
        self.n_tokens_max = n_tokens
        self._freed = False

    @property
    def n_tokens(self) -> int:
        return self.struct.n_tokens

    @n_tokens.setter
    def n_tokens(self, val: int) -> None:
        self.struct.n_tokens = val

    @property
    def embd(self):
        return self.struct.embd

    @property
    def pos(self):
        return self.struct.pos

    @property
    def n_seq_id(self):
        return self.struct.n_seq_id

    @property
    def seq_id(self):
        return self.struct.seq_id

    @property
    def logits(self):
        return self.struct.logits

    def set_embd(self, data: np.ndarray, pos: Union[np.ndarray, int] = 0, seq_id: int = 0) -> LlamaBatch:
        n_tokens = data.shape[0]
        if n_tokens > self.n_tokens_max:
            raise ValueError(f"Batch capacity exceeded: {n_tokens} > {self.n_tokens_max}")

        if not data.flags["C_CONTIGUOUS"]:
            data = np.ascontiguousarray(data)
        ctypes.memmove(self.embd, data.ctypes.data, data.nbytes)

        if isinstance(pos, int):
            for i in range(n_tokens):
                self.pos[i] = pos + i
        elif isinstance(pos, np.ndarray):
            if not pos.flags["C_CONTIGUOUS"]:
                pos = np.ascontiguousarray(pos)
            ctypes.memmove(self.pos, pos.ctypes.data, pos.nbytes)
        else:
            raise TypeError(f"Unsupported pos type: {type(pos)}")

        self.n_tokens = n_tokens
        for i in range(n_tokens):
            self.n_seq_id[i] = 1
            self.seq_id[i][0] = seq_id
            self.logits[i] = 1 if i == n_tokens - 1 else 0

        return self

    def close(self) -> None:
        if not self._freed and hasattr(self, "struct"):
            llama_batch_free(self.struct)
            self._freed = True

    def __del__(self) -> None:
        try:
            self.close()
        except Exception:
            pass


class LlamaSampler:
    """Managed wrapper around llama.cpp sampler chain."""

    def __init__(
        self,
        temperature: float = 0.0,
        top_k: int = 50,
        top_p: float = 1.0,
        min_p: float = 0.0,
        repeat_penalty: float = 1.0,
        frequency_penalty: float = 0.0,
        presence_penalty: float = 0.0,
        penalty_last_n: int = 64,
        seed: Optional[int] = None,
        logit_bias: Optional[dict[int, float]] = None,
        n_vocab: int = 0,
    ) -> None:
        if seed is None:
            seed = int(time.time())

        sparams = llama_sampler_chain_default_params()
        self.ptr = llama_sampler_chain_init(sparams)

        if logit_bias and n_vocab > 0:
            n_bias = len(logit_bias)
            bias_array_cls = llama_logit_bias * n_bias
            bias_data = bias_array_cls()
            for i, (token, bias) in enumerate(logit_bias.items()):
                bias_data[i].token = token
                bias_data[i].bias = bias
            llama_sampler_chain_add(self.ptr, llama_sampler_init_logit_bias(n_vocab, n_bias, bias_data))

        if repeat_penalty != 1.0 or frequency_penalty != 0.0 or presence_penalty != 0.0:
            llama_sampler_chain_add(
                self.ptr,
                llama_sampler_init_penalties(n_vocab, penalty_last_n, repeat_penalty, frequency_penalty, presence_penalty),
            )

        if temperature > 0:
            if top_k > 0:
                llama_sampler_chain_add(self.ptr, llama_sampler_init_top_k(top_k))
            if top_p < 1.0:
                llama_sampler_chain_add(self.ptr, llama_sampler_init_top_p(top_p, 1))
            if 0.0 < min_p < 1.0:
                llama_sampler_chain_add(self.ptr, llama_sampler_init_min_p(min_p, 1))
            llama_sampler_chain_add(self.ptr, llama_sampler_init_temp(temperature))
            llama_sampler_chain_add(self.ptr, llama_sampler_init_dist(seed))
        else:
            llama_sampler_chain_add(self.ptr, llama_sampler_init_greedy())

    def sample(self, ctx: Union[LlamaContext, int], idx: int = -1) -> int:
        ctx_ptr = ctx.ptr if hasattr(ctx, "ptr") else ctx
        return llama_sampler_sample(self.ptr, ctx_ptr, idx)

    def free(self) -> None:
        if getattr(self, "ptr", None):
            llama_sampler_free(self.ptr)
            self.ptr = None

    def __del__(self) -> None:
        try:
            self.free()
        except Exception:
            pass


# =========================================================================
# Fast Direct-Offset GGUF Embedding Table
# =========================================================================


class LlamaEmbeddingTable:
    """On-demand dequantizing view over a GGUF token embedding tensor."""

    def __init__(self, raw_data: np.ndarray, qtype: GGMLQuantizationType, mm: np.memmap) -> None:
        self.raw_data = raw_data
        self.qtype = qtype
        self._mm = mm

    def __len__(self) -> int:
        return self.raw_data.shape[0]

    def __getitem__(self, tokens) -> np.ndarray:
        if self.raw_data.dtype in (np.float32, np.float16):
            return self.raw_data[tokens].astype(np.float32)
        return dequantize(self.raw_data[tokens], self.qtype.value)

    def close(self) -> None:
        if getattr(self, "_mm", None) is not None:
            try:
                self._mm._mmap.close()
            except Exception:
                pass
            self._mm = None
            self.raw_data = None


def _skip_gguf_value(mm: np.memmap, offs: int, v_type: int) -> int:
    fixed = [1, 1, 2, 2, 4, 4, 4, 1, -1, -2, 8, 8, 8]
    val_len = fixed[v_type]
    if val_len > 0:
        return offs + val_len
    if val_len == -1:
        slen = struct.unpack_from("<Q", mm, offs)[0]
        return offs + 8 + slen
    if val_len == -2:
        itype, alen = struct.unpack_from("<IQ", mm, offs)
        offs += 12
        if itype == 8:
            for _ in range(alen):
                slen = struct.unpack_from("<Q", mm, offs)[0]
                offs += 8 + slen
        else:
            item_len = fixed[itype]
            if item_len > 0:
                offs += item_len * alen
            else:
                raise ValueError("Nested arrays or unknown type not supported in fast GGUF header skip")
        return offs
    raise ValueError(f"Unsupported GGUF value type: {v_type}")


def get_token_embeddings_gguf(model_path: str | Path, target_tensor: str = "token_embd.weight") -> LlamaEmbeddingTable:
    """Memory-map the GGUF embedding tensor directly without parsing the full tokenizer."""
    t_start = time.perf_counter()
    mm = np.memmap(model_path, mode="r")

    tensor_count, kv_count = struct.unpack_from("<QQ", mm, 8)
    offs = 24
    alignment = 32

    for _ in range(kv_count):
        key_len = struct.unpack_from("<Q", mm, offs)[0]
        offs += 8
        if key_len == 17 and mm[offs : offs + 17].tobytes() == b"general.alignment":
            offs += 17
            v_type = struct.unpack_from("<I", mm, offs)[0]
            offs += 4
            if v_type == 4:
                alignment = struct.unpack_from("<I", mm, offs)[0]
                offs += 4
                continue
        else:
            offs += key_len

        v_type = struct.unpack_from("<I", mm, offs)[0]
        offs += 4
        offs = _skip_gguf_value(mm, offs, v_type)

    target_rel_offset = None
    target_type = None
    target_shape = None
    target_bytes = target_tensor.encode("utf-8")

    for _ in range(tensor_count):
        name_len = struct.unpack_from("<Q", mm, offs)[0]
        offs += 8
        is_target = name_len == len(target_bytes) and mm[offs : offs + name_len].tobytes() == target_bytes
        offs += name_len

        n_dims = struct.unpack_from("<I", mm, offs)[0]
        offs += 4
        shape = struct.unpack_from(f"<{n_dims}Q", mm, offs)
        offs += 8 * n_dims
        t_type = struct.unpack_from("<I", mm, offs)[0]
        offs += 4
        rel_offset = struct.unpack_from("<Q", mm, offs)[0]
        offs += 8

        if is_target:
            target_shape = shape
            target_type = t_type
            target_rel_offset = rel_offset

    padding = offs % alignment
    if padding != 0:
        offs += alignment - padding
    data_offset = offs

    if target_shape is None or target_type is None or target_rel_offset is None:
        mm._mmap.close()
        raise RuntimeError(f"Tensor '{target_tensor}' not found in {model_path}")

    abs_offset = data_offset + target_rel_offset
    n_embd = target_shape[0]
    vocab_size = target_shape[1]

    qtype = GGMLQuantizationType(target_type)
    if qtype in GGML_QUANT_SIZES:
        block_size, type_size = GGML_QUANT_SIZES[qtype]
        bytes_per_row = (n_embd // block_size) * type_size
    elif qtype == GGMLQuantizationType.F32:
        bytes_per_row = n_embd * 4
    elif qtype == GGMLQuantizationType.F16:
        bytes_per_row = n_embd * 2
    else:
        mm._mmap.close()
        raise ValueError(f"Unsupported embedding tensor quantization type: {qtype.name}")

    total_bytes = vocab_size * bytes_per_row
    raw_data = mm[abs_offset : abs_offset + total_bytes]

    if qtype == GGMLQuantizationType.F32:
        raw_data = raw_data.view(np.float32).reshape(vocab_size, n_embd)
    elif qtype == GGMLQuantizationType.F16:
        raw_data = raw_data.view(np.float16).reshape(vocab_size, n_embd)
    else:
        raw_data = raw_data.reshape(vocab_size, bytes_per_row)

    elapsed_ms = (time.perf_counter() - t_start) * 1000.0
    logger.info(
        "Mapped GGUF embedding table in %.1f ms (quant=%s, dims=%d, vocab=%d)",
        elapsed_ms,
        qtype.name,
        n_embd,
        vocab_size,
    )
    return LlamaEmbeddingTable(raw_data, qtype, mm)


# =========================================================================
# Tokenization Helpers
# =========================================================================


def text_to_tokens(vocab: int, text: str, add_special: bool = False, parse_special: bool = True) -> list[int]:
    text_bytes = text.encode("utf-8")
    n_tokens_max = len(text_bytes) + 32
    tokens = (llama_token * n_tokens_max)()
    n = llama_tokenize(vocab, text_bytes, len(text_bytes), tokens, n_tokens_max, add_special, parse_special)
    return [tokens[i] for i in range(n)] if n >= 0 else []


def token_to_bytes(vocab: int, token_id: int) -> bytes:
    buf = ctypes.create_string_buffer(256)
    n = llama_token_to_piece(vocab, token_id, buf, ctypes.sizeof(buf), 0, True)
    return buf.raw[:n] if n > 0 else b""
