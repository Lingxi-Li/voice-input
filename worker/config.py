"""Configuration dataclasses and JSON loader for the voice-input worker."""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any


@dataclass(frozen=True)
class ModelConfig:
    dir: Path
    encoder_frontend: str = "qwen3_asr_encoder_frontend.onnx"
    encoder_backend: str = "qwen3_asr_encoder_backend.onnx"
    llm_gguf: str = "qwen3_asr_llm.gguf"
    onnx_provider: str = "CPU"
    llm_use_gpu: bool = True
    n_ctx: int = 2048
    chunk_size: float = 80.0
    punctuation_logit_bias: float = -2.5
    context: str = ""
    language: str = "auto"


@dataclass(frozen=True)
class RuntimeConfig:
    llama_bin_dir: Path
    python_executable: str = ""
    python_site_packages: str = ""


@dataclass(frozen=True)
class SegmentationConfig:
    seg_duration_sec: float = 60.0
    seg_overlap_sec: float = 4.0


@dataclass(frozen=True)
class PostprocessConfig:
    format_num: bool = True
    format_spell: bool = True
    traditional_convert: bool = True
    traditional_locale: str = "zh-hans"
    hot_enabled: bool = True
    hot_thresh: float = 0.85
    hot_similar: float = 0.6
    hot_rule_enabled: bool = True
    hot_path: Path = field(default_factory=lambda: Path("config/hot.txt"))
    hot_rule_path: Path = field(default_factory=lambda: Path("config/hot-rule.txt"))
    trash_punc: str = "，。,."
    trash_punc_thresh: int = 8


@dataclass(frozen=True)
class LoggingConfig:
    level: str = "INFO"
    dir: Path = field(default_factory=lambda: Path("logs"))


@dataclass(frozen=True)
class WorkerConfig:
    model: ModelConfig
    runtime: RuntimeConfig
    segmentation: SegmentationConfig = field(default_factory=SegmentationConfig)
    postprocess: PostprocessConfig = field(default_factory=PostprocessConfig)
    logging: LoggingConfig = field(default_factory=LoggingConfig)
    base_dir: Path = field(default_factory=Path.cwd)


def _resolve_path(raw: str, base_dir: Path) -> Path:
    p = Path(raw)
    if p.is_absolute():
        return p
    return (base_dir / p).resolve()


def load_config(config_path: str | Path) -> WorkerConfig:
    """Load and validate WorkerConfig from a JSON file."""
    cfg_file = Path(config_path).resolve()
    base_dir = cfg_file.parent
    data: dict[str, Any] = json.loads(cfg_file.read_text(encoding="utf-8"))

    model_raw = data.get("model", {})
    runtime_raw = data.get("runtime", {})
    seg_raw = data.get("segmentation", {})
    post_raw = data.get("postprocess", {})
    log_raw = data.get("logging", {})

    model = ModelConfig(
        dir=_resolve_path(model_raw.get("dir", "models/Qwen3-ASR-1.7B"), base_dir),
        encoder_frontend=str(model_raw.get("encoder_frontend", "qwen3_asr_encoder_frontend.onnx")),
        encoder_backend=str(model_raw.get("encoder_backend", "qwen3_asr_encoder_backend.onnx")),
        llm_gguf=str(model_raw.get("llm_gguf", "qwen3_asr_llm.gguf")),
        onnx_provider=str(model_raw.get("onnx_provider", "CPU")),
        llm_use_gpu=bool(model_raw.get("llm_use_gpu", True)),
        n_ctx=int(model_raw.get("n_ctx", 2048)),
        chunk_size=float(model_raw.get("chunk_size", 80.0)),
        punctuation_logit_bias=float(model_raw.get("punctuation_logit_bias", -2.5)),
        context=str(model_raw.get("context") or ""),
        language=str(model_raw.get("language") or "auto"),
    )

    runtime = RuntimeConfig(
        llama_bin_dir=_resolve_path(runtime_raw.get("llama_bin_dir", "llama"), base_dir),
        python_executable=str(runtime_raw.get("python_executable", "")),
        python_site_packages=str(runtime_raw.get("python_site_packages", "")),
    )

    seg_duration = float(seg_raw.get("seg_duration_sec", 60.0))
    seg_overlap = float(seg_raw.get("seg_overlap_sec", 4.0))
    if seg_duration <= 0 or seg_overlap < 0:
        raise ValueError("Invalid segmentation configuration: seg_duration_sec must be > 0 and seg_overlap_sec >= 0")
    if seg_duration + 2.0 * seg_overlap > model.chunk_size:
        raise ValueError(
            "Invalid segmentation configuration: seg_duration_sec + 2 * seg_overlap_sec must not exceed model.chunk_size"
        )

    segmentation = SegmentationConfig(
        seg_duration_sec=seg_duration,
        seg_overlap_sec=seg_overlap,
    )

    postprocess = PostprocessConfig(
        format_num=bool(post_raw.get("format_num", True)),
        format_spell=bool(post_raw.get("format_spell", True)),
        traditional_convert=bool(post_raw.get("traditional_convert", True)),
        traditional_locale=str(post_raw.get("traditional_locale", "zh-hans")),
        hot_enabled=bool(post_raw.get("hot_enabled", True)),
        hot_thresh=float(post_raw.get("hot_thresh", 0.85)),
        hot_similar=float(post_raw.get("hot_similar", 0.6)),
        hot_rule_enabled=bool(post_raw.get("hot_rule_enabled", True)),
        hot_path=_resolve_path(post_raw.get("hot_path", "config/hot.txt"), base_dir),
        hot_rule_path=_resolve_path(post_raw.get("hot_rule_path", "config/hot-rule.txt"), base_dir),
        trash_punc=str(post_raw.get("trash_punc", "，。,.")),
        trash_punc_thresh=int(post_raw.get("trash_punc_thresh", 8)),
    )

    logging_cfg = LoggingConfig(
        level=str(log_raw.get("level", "INFO")).upper(),
        dir=_resolve_path(log_raw.get("dir", "logs"), base_dir),
    )

    return WorkerConfig(
        model=model,
        runtime=runtime,
        segmentation=segmentation,
        postprocess=postprocess,
        logging=logging_cfg,
        base_dir=base_dir,
    )
