"""Isolated regression tests for build.ps1, deploy.ps1, and rebuild.ps1 safety and preflight checks."""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parent.parent
BUILD_SCRIPT = REPO_ROOT / "scripts" / "build.ps1"
DEPLOY_SCRIPT = REPO_ROOT / "scripts" / "deploy.ps1"
REBUILD_SCRIPT = REPO_ROOT / "scripts" / "rebuild.ps1"

REQUIRED_LLAMA_DLLS = (
    "llama.dll",
    "ggml.dll",
    "ggml-base.dll",
    "libomp.dll",
    "ggml-vulkan.dll",
    "ggml-cpu-zen4.dll",
    "ggml-cpu-x64.dll",
)
REQUIRED_MODEL_FILES = (
    "qwen3_asr_encoder_frontend.onnx",
    "qwen3_asr_encoder_backend.onnx",
    "qwen3_asr_llm.gguf",
)


def _run_pwsh(script: Path, args: list[str]) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["pwsh", "-NoProfile", "-File", str(script), *args],
        cwd=str(REPO_ROOT),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=60,
    )


def _populate_files(directory: Path, names: tuple[str, ...], payload: bytes = b"dummy-content") -> None:
    directory.mkdir(parents=True, exist_ok=True)
    for name in names:
        (directory / name).write_bytes(payload)


def _make_dummy_staged_bundle(bundle_dir: Path, config_override: dict | None = None) -> None:
    bundle_dir.mkdir(parents=True, exist_ok=True)
    (bundle_dir / "VoiceInput.exe").write_bytes(b"MZ")
    (bundle_dir / "pyproject.toml").write_text((REPO_ROOT / "pyproject.toml").read_text(encoding="utf-8"), encoding="utf-8")
    (bundle_dir / "uv.lock").write_text((REPO_ROOT / "uv.lock").read_text(encoding="utf-8"), encoding="utf-8")
    (bundle_dir / "worker").mkdir(exist_ok=True)
    cfg = json.loads((REPO_ROOT / "config.json").read_text(encoding="utf-8"))
    if config_override:
        for k, v in config_override.items():
            cfg[k] = v
    (bundle_dir / "config.json").write_text(json.dumps(cfg, indent=2), encoding="utf-8")


def test_deploy_preflight_passes_with_valid_sources(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    llama_src = tmp_path / "llama_src"
    model_src = tmp_path / "model_src"
    _make_dummy_staged_bundle(bundle)
    _populate_files(llama_src, REQUIRED_LLAMA_DLLS)
    _populate_files(model_src, REQUIRED_MODEL_FILES)

    res = _run_pwsh(
        DEPLOY_SCRIPT,
        [
            "-DeployDir", str(bundle),
            "-LlamaSourceDir", str(llama_src),
            "-ModelSourceDir", str(model_src),
            "-ValidateOnly",
        ],
    )
    assert res.returncode == 0, res.stderr + res.stdout
    assert not (bundle / "llama").exists()
    assert not (bundle / "models").exists()


def test_deploy_preflight_rejects_missing_model_and_missing_dll_without_mutating(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    llama_src = tmp_path / "llama_src"
    model_src = tmp_path / "model_src"
    _make_dummy_staged_bundle(bundle)
    _populate_files(llama_src, REQUIRED_LLAMA_DLLS[:-1])  # missing 1 DLL
    _populate_files(model_src, REQUIRED_MODEL_FILES)

    res_dll = _run_pwsh(
        DEPLOY_SCRIPT,
        ["-DeployDir", str(bundle), "-LlamaSourceDir", str(llama_src), "-ModelSourceDir", str(model_src), "-ValidateOnly"],
    )
    assert res_dll.returncode != 0
    assert "ggml-cpu-x64.dll" in (res_dll.stderr + res_dll.stdout)

    _populate_files(llama_src, REQUIRED_LLAMA_DLLS)
    (model_src / "qwen3_asr_llm.gguf").unlink()

    res_model = _run_pwsh(
        DEPLOY_SCRIPT,
        ["-DeployDir", str(bundle), "-LlamaSourceDir", str(llama_src), "-ModelSourceDir", str(model_src), "-ValidateOnly"],
    )
    assert res_model.returncode != 0
    assert "qwen3_asr_llm.gguf" in (res_model.stderr + res_model.stdout)


def test_deploy_preflight_rejects_source_inside_llama_destination(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    llama_src = tmp_path / "llama_src"
    nested_model_src = bundle / "llama" / "nested_models"
    _make_dummy_staged_bundle(bundle)
    _populate_files(llama_src, REQUIRED_LLAMA_DLLS)
    _populate_files(nested_model_src, REQUIRED_MODEL_FILES)

    res = _run_pwsh(
        DEPLOY_SCRIPT,
        [
            "-DeployDir", str(bundle),
            "-LlamaSourceDir", str(llama_src),
            "-ModelSourceDir", str(nested_model_src),
            "-ValidateOnly",
        ],
    )
    assert res.returncode != 0
    assert "must not overlap ModelSourceDir" in (res.stderr + res.stdout)


def test_deploy_preflight_rejects_absolute_paths_and_traversal_model_filenames(tmp_path: Path) -> None:
    llama_src = tmp_path / "llama_src"
    model_src = tmp_path / "model_src"
    _populate_files(llama_src, REQUIRED_LLAMA_DLLS)
    _populate_files(model_src, REQUIRED_MODEL_FILES)

    # Rooted logging.dir in config.json must fail preflight immediately.
    bundle_abs = tmp_path / "bundle_abs"
    _make_dummy_staged_bundle(bundle_abs, config_override={"logging": {"level": "INFO", "dir": r"C:\temp\logs"}})
    res_abs = _run_pwsh(
        DEPLOY_SCRIPT,
        ["-DeployDir", str(bundle_abs), "-LlamaSourceDir", str(llama_src), "-ModelSourceDir", str(model_src), "-ValidateOnly"],
    )
    assert res_abs.returncode != 0
    assert "rooted/absolute path" in (res_abs.stderr + res_abs.stdout)

    # Directory traversal in model filename must fail preflight immediately.
    bundle_trav = tmp_path / "bundle_trav"
    bad_model = json.loads((REPO_ROOT / "config.json").read_text(encoding="utf-8"))["model"]
    bad_model["llm_gguf"] = r"..\escape.gguf"
    _make_dummy_staged_bundle(bundle_trav, config_override={"model": bad_model})
    res_trav = _run_pwsh(
        DEPLOY_SCRIPT,
        ["-DeployDir", str(bundle_trav), "-LlamaSourceDir", str(llama_src), "-ModelSourceDir", str(model_src), "-ValidateOnly"],
    )
    assert res_trav.returncode != 0
    assert "plain leaf filename" in (res_trav.stderr + res_trav.stdout)


def test_rebuild_clean_aborts_before_wiping_when_source_invalid(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    _make_dummy_staged_bundle(bundle)
    sentinel_models = bundle / "models" / "Qwen3-ASR-1.7B"
    _populate_files(sentinel_models, REQUIRED_MODEL_FILES, payload=b"existing-valid-weights")
    _populate_files(bundle / "llama", REQUIRED_LLAMA_DLLS, payload=b"existing-valid-dlls")

    missing_src = tmp_path / "does_not_exist"
    res = _run_pwsh(
        REBUILD_SCRIPT,
        [
            "-DeployDir", str(bundle),
            "-Clean",
            "-ModelSourceDir", str(missing_src),
            "-LlamaSourceDir", str(missing_src),
        ],
    )
    assert res.returncode != 0
    # Existing bundle and model weights MUST survive untouched because preflight aborted before build -Clean!
    assert (sentinel_models / "qwen3_asr_llm.gguf").read_bytes() == b"existing-valid-weights"
    assert (bundle / "VoiceInput.exe").is_file()


def test_build_fails_closed_when_target_exe_is_locked(tmp_path: Path) -> None:
    bundle = tmp_path / "bundle"
    _make_dummy_staged_bundle(bundle)
    exe_path = bundle / "VoiceInput.exe"

    # Hold an exclusive file handle on VoiceInput.exe so build.ps1 must fail before deleting anything.
    with open(exe_path, "r+b") as _handle:
        import msvcrt

        msvcrt.locking(_handle.fileno(), msvcrt.LK_NBLCK, 1)
        try:
            res = _run_pwsh(BUILD_SCRIPT, ["-OutputDir", str(bundle)])
        finally:
            _handle.seek(0)
            msvcrt.locking(_handle.fileno(), msvcrt.LK_UNLCK, 1)

    assert res.returncode != 0
    assert "Timed out waiting for file locks" in (res.stderr + res.stdout)
    assert (bundle / "pyproject.toml").is_file()
