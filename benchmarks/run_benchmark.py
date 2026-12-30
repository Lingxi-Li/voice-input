"""Reproducible fixed-PCM equivalence and P50/P95 latency benchmark.

Compares the voice-input Named Pipe worker against the legacy C:\\apps\\CapsWriter-Offline
pipeline on the exact same 16 kHz mono float32 PCM fixtures (short/medium/long).
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import importlib.util
import json
import logging
import os
import re
import socket
import struct
import subprocess
import sys
import threading
import time
import types
import uuid
from pathlib import Path
from typing import Any

import numpy as np

REPO_ROOT = Path(__file__).resolve().parent.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from worker.constants import AudioFormat
from worker.ipc import Frame, MsgType, Win32NamedPipeServer, decode_json_payload

DEFAULT_SAMPLES_DIR = Path(__file__).resolve().parent / "samples"
DEFAULT_LEGACY_DIR = Path(r"C:\apps\CapsWriter-Offline")
CHUNK_BYTES = AudioFormat.seconds_to_bytes(0.16)  # 160 ms chunks (10,240 bytes)


# =========================================================================
# Minimal RFC 6455 WebSocket Client (stdlib only, for legacy server replay)
# =========================================================================


class _SimpleWebSocketClient:
    """Minimal RFC 6455 text-frame client for ws://127.0.0.1:6016."""

    def __init__(self, host: str = "127.0.0.1", port: int = 6016, timeout_sec: float = 120.0) -> None:
        self._sock = socket.create_connection((host, port), timeout=timeout_sec)
        self._sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._handshake(host, port)

    def _handshake(self, host: str, port: int) -> None:
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            f"GET / HTTP/1.1\r\n"
            f"Host: {host}:{port}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Protocol: binary\r\n"
            f"Sec-WebSocket-Version: 13\r\n\r\n"
        ).encode("ascii")
        self._sock.sendall(req)

        resp = bytearray()
        while b"\r\n\r\n" not in resp:
            chunk = self._sock.recv(4096)
            if not chunk:
                raise ConnectionError("WebSocket server closed during handshake")
            resp.extend(chunk)

        header_text = resp.split(b"\r\n\r\n", 1)[0].decode("latin1")
        if " 101 " not in header_text.splitlines()[0]:
            raise ConnectionError(f"WebSocket handshake failed: {header_text}")

        expected_accept = base64.b64encode(
            hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()
        ).decode("ascii")
        if expected_accept not in header_text:
            raise ConnectionError("Invalid Sec-WebSocket-Accept in WebSocket handshake")

    def _recv_exact(self, n: int) -> bytes:
        buf = bytearray()
        while len(buf) < n:
            chunk = self._sock.recv(n - len(buf))
            if not chunk:
                raise ConnectionError("WebSocket closed unexpectedly")
            buf.extend(chunk)
        return bytes(buf)

    def send_text(self, text: str) -> None:
        payload = text.encode("utf-8")
        mask = os.urandom(4)
        length = len(payload)

        header = bytearray([0x81])  # FIN + text opcode
        if length < 126:
            header.append(0x80 | length)
        elif length < 65536:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", length))
        header.extend(mask)

        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        self._sock.sendall(bytes(header) + masked)

    def recv_text(self) -> str:
        fragments = bytearray()
        while True:
            b1, b2 = self._recv_exact(2)
            fin = (b1 & 0x80) != 0
            opcode = b1 & 0x0F
            masked = (b2 & 0x80) != 0
            length = b2 & 0x7F
            if length == 126:
                length = struct.unpack("!H", self._recv_exact(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", self._recv_exact(8))[0]
            mask = self._recv_exact(4) if masked else b""
            payload = self._recv_exact(length)
            if masked:
                payload = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))

            if opcode == 0x9:  # Ping -> send Pong
                self._send_pong(payload)
                continue
            if opcode == 0x8:  # Close
                raise ConnectionError("WebSocket closed by server")
            fragments.extend(payload)
            if fin:
                return fragments.decode("utf-8")

    def _send_pong(self, payload: bytes) -> None:
        mask = os.urandom(4)
        header = bytearray([0x8A, 0x80 | len(payload)]) + mask
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        self._sock.sendall(bytes(header) + masked)

    def close(self) -> None:
        try:
            self._sock.close()
        except Exception:
            pass


# =========================================================================
# Untouched Legacy Client Post-Processing Loader (read-only from C:\apps)
# =========================================================================


class _LegacyClientPostProcessor:
    """Loads untouched legacy zhconv, PhonemeCorrector, RuleCorrector, and strip_punc from C:\\apps."""

    def __init__(self, legacy_dir: Path) -> None:
        self.legacy_dir = legacy_dir

        # Create lightweight namespace packages so importing legacy hot_phoneme/hot_rule
        # does not pull in watchdog/rich/keyboard from legacy manager.py.
        pkg_names = ["_legacy_pkg", "_legacy_pkg.zhconv", "_legacy_pkg.hotword"]
        for name in pkg_names:
            mod = types.ModuleType(name)
            mod.__path__ = []  # type: ignore[attr-defined]
            if name == "_legacy_pkg.hotword":
                mod.logger = logging.getLogger("legacy.hotword")  # type: ignore[attr-defined]
            sys.modules[name] = mod

        def _load_mod(full_name: str, file_path: Path):
            spec = importlib.util.spec_from_file_location(full_name, file_path)
            assert spec is not None and spec.loader is not None
            mod = importlib.util.module_from_spec(spec)
            sys.modules[full_name] = mod
            spec.loader.exec_module(mod)
            return mod

        zhconv_mod = _load_mod("_legacy_pkg.zhconv.zhconv", legacy_dir / "core/tools/zhconv/zhconv.py")
        _load_mod("_legacy_pkg.hotword.algo_phoneme", legacy_dir / "core/client/hotword/algo_phoneme.py")
        _load_mod("_legacy_pkg.hotword.algo_calc", legacy_dir / "core/client/hotword/algo_calc.py")
        _load_mod("_legacy_pkg.hotword.rag_fast", legacy_dir / "core/client/hotword/rag_fast.py")
        _load_mod("_legacy_pkg.hotword.rag_fast_batch", legacy_dir / "core/client/hotword/rag_fast_batch.py")
        phoneme_mod = _load_mod("_legacy_pkg.hotword.hot_phoneme", legacy_dir / "core/client/hotword/hot_phoneme.py")
        rule_mod = _load_mod("_legacy_pkg.hotword.hot_rule", legacy_dir / "core/client/hotword/hot_rule.py")

        self._zhconv_convert = zhconv_mod.convert
        self._phoneme = phoneme_mod.PhonemeCorrector(threshold=0.85, similar_threshold=0.6)
        self._phoneme.update_hotwords((legacy_dir / "hot.txt").read_text(encoding="utf-8"))
        self._rule = rule_mod.RuleCorrector()
        self._rule.update_rules((legacy_dir / "hot-rule.txt").read_text(encoding="utf-8"))
        self._semantic_re = re.compile(r"[\u4e00-\u9fff\u3400-\u4dbf\uf900-\ufaff]|[a-zA-Z]+|\d+")
        self._trash_punc = "，。,."
        self._trash_punc_thresh = 8

    def _strip_punc(self, text: str, force_strip: bool) -> str:
        if not text or not self._trash_punc:
            return text
        if not force_strip and len(self._semantic_re.findall(text)) > self._trash_punc_thresh:
            return text
        return re.sub(f"(?<=.)[{self._trash_punc}]$", "", text)

    def process(self, server_text: str) -> tuple[str, str, float]:
        t0 = time.perf_counter()
        if not server_text:
            return "", "", 0.0
        text = self._zhconv_convert(server_text, "zh-hans")
        text = self._phoneme.correct(text, k=10).text
        normal = self._rule.substitute(self._strip_punc(text, force_strip=False))
        stripped = self._rule.substitute(self._strip_punc(text, force_strip=True))
        return normal, stripped, (time.perf_counter() - t0) * 1000.0


# =========================================================================
# Benchmark Runners
# =========================================================================


def _percentile(values: list[float], p: float) -> float:
    return float(np.percentile(np.asarray(values, dtype=np.float64), p))


def _load_clips(samples_dir: Path) -> list[tuple[str, bytes, float, str]]:
    clips: list[tuple[str, bytes, float, str]] = []
    for name in ("short", "medium", "long"):
        path = samples_dir / f"{name}.pcm"
        if not path.is_file():
            raise FileNotFoundError(f"Missing PCM fixture {path}; run benchmarks/generate_samples.py first")
        data = path.read_bytes()
        dur = AudioFormat.bytes_to_seconds(len(data))
        sha256 = hashlib.sha256(data).hexdigest()
        clips.append((name, data, dur, sha256))
    return clips


def benchmark_legacy(
    samples_dir: Path,
    legacy_dir: Path,
    host: str,
    port: int,
    reps: int,
) -> dict[str, Any]:
    clips = _load_clips(samples_dir)
    client_pp = _LegacyClientPostProcessor(legacy_dir)
    ws = _SimpleWebSocketClient(host=host, port=port, timeout_sec=180.0)

    def _run_once(pcm_bytes: bytes) -> dict[str, Any]:
        task_id = str(uuid.uuid4())
        t_start = time.time()
        for off in range(0, len(pcm_bytes), CHUNK_BYTES):
            chunk = pcm_bytes[off : off + CHUNK_BYTES]
            msg = {
                "task_id": task_id,
                "source": "mic",
                "data": base64.b64encode(chunk).decode("ascii"),
                "is_final": False,
                "time_start": t_start,
                "seg_duration": 60,
                "seg_overlap": 4,
                "context": "",
                "language": "auto",
            }
            ws.send_text(json.dumps(msg, ensure_ascii=False))

        t_final_sent = time.perf_counter()
        final_msg = {
            "task_id": task_id,
            "source": "mic",
            "data": "",
            "is_final": True,
            "time_start": t_start,
            "seg_duration": 60,
            "seg_overlap": 4,
            "context": "",
            "language": "auto",
        }
        ws.send_text(json.dumps(final_msg, ensure_ascii=False))

        while True:
            raw = ws.recv_text()
            rec = json.loads(raw)
            if rec.get("task_id") == task_id and rec.get("is_final"):
                break

        server_rt_ms = (time.perf_counter() - t_final_sent) * 1000.0
        server_reported_ms = (rec["time_complete"] - rec["time_submit"]) * 1000.0
        text_normal, text_stripped, client_pp_ms = client_pp.process(rec["text"])
        return {
            "server_text": rec["text"],
            "text_normal": text_normal,
            "text_stripped": text_stripped,
            "server_reported_ms": round(server_reported_ms, 2),
            "server_rt_ms": round(server_rt_ms, 2),
            "client_pp_ms": round(client_pp_ms, 2),
            "total_final_to_result_ms": round(server_rt_ms + client_pp_ms, 2),
        }

    try:
        # Warmup pass on short clip.
        _ = _run_once(clips[0][1])

        results: dict[str, Any] = {"target": "legacy", "reps": reps, "clips": {}}
        for name, pcm_bytes, dur, sha256 in clips:
            runs = []
            for rep in range(reps):
                r = _run_once(pcm_bytes)
                runs.append(r)
                print(
                    f"[legacy] {name} rep {rep + 1}/{reps}: "
                    f"total={r['total_final_to_result_ms']:.1f}ms "
                    f"(server_reported={r['server_reported_ms']:.1f}ms, pp={r['client_pp_ms']:.1f}ms)"
                )

            totals = [r["total_final_to_result_ms"] for r in runs]
            worker_equiv = [round(r["server_reported_ms"] + r["client_pp_ms"], 2) for r in runs]
            server_rts = [r["server_rt_ms"] for r in runs]
            results["clips"][name] = {
                "duration_sec": round(dur, 3),
                "sha256": sha256,
                "text_normal": runs[0]["text_normal"],
                "text_stripped": runs[0]["text_stripped"],
                "all_texts_normal": [r["text_normal"] for r in runs],
                "all_texts_stripped": [r["text_stripped"] for r in runs],
                "deterministic": all(
                    r["text_normal"] == runs[0]["text_normal"] and r["text_stripped"] == runs[0]["text_stripped"]
                    for r in runs
                ),
                "worker_p50_ms": round(_percentile(worker_equiv, 50), 2),
                "worker_p95_ms": round(_percentile(worker_equiv, 95), 2),
                "p50_ms": round(_percentile(totals, 50), 2),
                "p95_ms": round(_percentile(totals, 95), 2),
                "server_rt_p50_ms": round(_percentile(server_rts, 50), 2),
                "server_rt_p95_ms": round(_percentile(server_rts, 95), 2),
                "runs_worker_ms": worker_equiv,
                "runs_ms": totals,
            }
        return results
    finally:
        ws.close()


def _resolve_option_b_python() -> tuple[Path, Path]:
    """Resolve the underlying CPython executable (bypassing .venv shim) and .venv site-packages."""
    venv_dir = REPO_ROOT / ".venv"
    pyvenv_cfg = venv_dir / "pyvenv.cfg"
    home_dir = None
    for line in pyvenv_cfg.read_text(encoding="utf-8").splitlines():
        if line.lower().startswith("home"):
            home_dir = Path(line.split("=", 1)[1].strip())
            break
    if home_dir is None:
        raise RuntimeError(f"Could not resolve base CPython home from {pyvenv_cfg}")
    cpython_exe = home_dir / "python.exe"
    if not cpython_exe.is_file():
        raise FileNotFoundError(f"Underlying CPython executable not found: {cpython_exe}")
    site_packages = venv_dir / "Lib" / "site-packages"
    return cpython_exe, site_packages


def _drain_stream(stream, collector: list[str]) -> None:
    try:
        for line in iter(stream.readline, ""):
            collector.append(line)
    finally:
        try:
            stream.close()
        except Exception:
            pass


_REQUIRED_LLAMA_DLLS = (
    "llama.dll",
    "ggml.dll",
    "ggml-base.dll",
    "libomp.dll",
    "ggml-vulkan.dll",
    "ggml-cpu-zen4.dll",
    "ggml-cpu-x64.dll",
)


def _dir_has_non_empty_files(directory: Path, file_names: tuple[str, ...]) -> bool:
    return all((directory / name).is_file() and (directory / name).stat().st_size > 0 for name in file_names)


def _prepare_effective_config(
    config_path: Path,
    *,
    hot_path: Path | None = None,
    hot_rule_path: Path | None = None,
) -> tuple[Path, Path | None]:
    """Prepare an effective config, falling back to deployed dist/voice-input only for default repo config.json."""
    resolved = config_path.resolve()
    base_dir = resolved.parent
    is_default_repo_config = resolved == (REPO_ROOT / "config.json").resolve()
    data = json.loads(resolved.read_text(encoding="utf-8"))
    model_raw = data.get("model", {})
    runtime_raw = data.get("runtime", {})
    changed = False

    def _resolve(raw: str) -> Path:
        p = Path(raw)
        return p if p.is_absolute() else (base_dir / p).resolve()

    if is_default_repo_config:
        model_dir = _resolve(str(model_raw.get("dir", "models/Qwen3-ASR-1.7B")))
        required_models = (
            str(model_raw.get("encoder_frontend", "qwen3_asr_encoder_frontend.onnx")),
            str(model_raw.get("encoder_backend", "qwen3_asr_encoder_backend.onnx")),
            str(model_raw.get("llm_gguf", "qwen3_asr_llm.gguf")),
        )
        if not _dir_has_non_empty_files(model_dir, required_models):
            deployed_models = REPO_ROOT / "dist" / "voice-input" / "models" / "Qwen3-ASR-1.7B"
            if _dir_has_non_empty_files(deployed_models, required_models):
                data.setdefault("model", {})["dir"] = str(deployed_models)
                changed = True

        llama_dir = _resolve(str(runtime_raw.get("llama_bin_dir", "llama")))
        if not _dir_has_non_empty_files(llama_dir, _REQUIRED_LLAMA_DLLS):
            deployed_llama = REPO_ROOT / "dist" / "voice-input" / "llama"
            if _dir_has_non_empty_files(deployed_llama, _REQUIRED_LLAMA_DLLS):
                data.setdefault("runtime", {})["llama_bin_dir"] = str(deployed_llama)
                changed = True

    if hot_path is not None:
        data.setdefault("postprocess", {})["hot_path"] = str(hot_path.resolve())
        changed = True
    if hot_rule_path is not None:
        data.setdefault("postprocess", {})["hot_rule_path"] = str(hot_rule_path.resolve())
        changed = True

    if not changed:
        return resolved, None

    temp_cfg = base_dir / f".tmp_benchmark_{uuid.uuid4().hex}.json"
    temp_cfg.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    return temp_cfg, temp_cfg


def benchmark_voice_input(
    samples_dir: Path,
    config_path: Path,
    reps: int,
    *,
    hot_path: Path | None = None,
    hot_rule_path: Path | None = None,
) -> dict[str, Any]:
    clips = _load_clips(samples_dir)
    cpython_exe, site_packages = _resolve_option_b_python()
    pipe_name = f"voice-input-bench-{uuid.uuid4().hex}"
    effective_config_path, temp_config_path = _prepare_effective_config(
        config_path,
        hot_path=hot_path,
        hot_rule_path=hot_rule_path,
    )

    env = os.environ.copy()
    env["PYTHONPATH"] = os.pathsep.join([str(REPO_ROOT), str(site_packages)])
    env["PYTHONUTF8"] = "1"

    server = Win32NamedPipeServer(pipe_name)
    stdout_lines: list[str] = []
    stderr_lines: list[str] = []
    proc = subprocess.Popen(
        [
            str(cpython_exe),
            "-m",
            "worker",
            "--pipe",
            pipe_name,
            "--config",
            str(effective_config_path),
            "--no-file-log",
        ],
        cwd=str(REPO_ROOT),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
    )

    t_out = threading.Thread(target=_drain_stream, args=(proc.stdout, stdout_lines), daemon=True)
    t_err = threading.Thread(target=_drain_stream, args=(proc.stderr, stderr_lines), daemon=True)
    t_out.start()
    t_err.start()

    try:
        t_spawn = time.perf_counter()
        server.wait_for_client(timeout_sec=30.0)
        ready_frame = server.read_frame()
        spawn_to_ready_ms = (time.perf_counter() - t_spawn) * 1000.0
        if ready_frame.msg_type is not MsgType.READY:
            raise RuntimeError(f"Expected READY frame, got {ready_frame.msg_type}: {ready_frame.payload!r}")
        ready_info = decode_json_payload(ready_frame.payload)
        print(
            f"[voice-input] Worker READY (PID={proc.pid}, spawn_to_ready={spawn_to_ready_ms:.1f}ms, "
            f"load={ready_info['load_ms']:.1f}ms, warmup={ready_info['warmup_ms']:.1f}ms)"
        )

        next_task_id = 1

        def _run_once(pcm_bytes: bytes) -> dict[str, Any]:
            nonlocal next_task_id
            task_id = next_task_id
            next_task_id += 1

            for off in range(0, len(pcm_bytes), CHUNK_BYTES):
                chunk = pcm_bytes[off : off + CHUNK_BYTES]
                server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=task_id, payload=chunk))

            t_final_sent = time.perf_counter()
            server.write_frame(Frame(MsgType.FINAL, task_id=task_id))

            res_frame = server.read_frame()
            e2e_ms = (time.perf_counter() - t_final_sent) * 1000.0
            if res_frame.msg_type is not MsgType.RESULT:
                raise RuntimeError(f"Expected RESULT frame, got {res_frame.msg_type}: {res_frame.payload!r}")
            assert res_frame.task_id == task_id
            data = decode_json_payload(res_frame.payload)
            return {
                "text_normal": data["text_normal"],
                "text_stripped": data["text_stripped"],
                "worker_final_latency_ms": float(data["final_latency_ms"]),
                "e2e_final_to_result_ms": round(e2e_ms, 2),
                "asr_ms": float(data["asr_ms"]),
                "postprocess_ms": float(data["postprocess_ms"]),
            }

        # Extra warmup pass on short clip (matching legacy runner).
        _ = _run_once(clips[0][1])

        results: dict[str, Any] = {
            "target": "voice-input",
            "python_exe": str(cpython_exe),
            "worker_pid": proc.pid,
            "spawn_to_ready_ms": round(spawn_to_ready_ms, 2),
            "load_ms": ready_info["load_ms"],
            "warmup_ms": ready_info["warmup_ms"],
            "reps": reps,
            "clips": {},
        }

        for name, pcm_bytes, dur, sha256 in clips:
            runs = []
            for rep in range(reps):
                r = _run_once(pcm_bytes)
                runs.append(r)
                print(
                    f"[voice-input] {name} rep {rep + 1}/{reps}: "
                    f"worker={r['worker_final_latency_ms']:.1f}ms, e2e={r['e2e_final_to_result_ms']:.1f}ms "
                    f"(asr={r['asr_ms']:.1f}ms, pp={r['postprocess_ms']:.1f}ms)"
                )

            worker_ms = [r["worker_final_latency_ms"] for r in runs]
            e2e_ms = [r["e2e_final_to_result_ms"] for r in runs]
            results["clips"][name] = {
                "duration_sec": round(dur, 3),
                "sha256": sha256,
                "text_normal": runs[0]["text_normal"],
                "text_stripped": runs[0]["text_stripped"],
                "all_texts_normal": [r["text_normal"] for r in runs],
                "all_texts_stripped": [r["text_stripped"] for r in runs],
                "deterministic": all(
                    r["text_normal"] == runs[0]["text_normal"] and r["text_stripped"] == runs[0]["text_stripped"]
                    for r in runs
                ),
                "worker_p50_ms": round(_percentile(worker_ms, 50), 2),
                "worker_p95_ms": round(_percentile(worker_ms, 95), 2),
                "p50_ms": round(_percentile(e2e_ms, 50), 2),
                "p95_ms": round(_percentile(e2e_ms, 95), 2),
                "runs_worker_ms": worker_ms,
                "runs_e2e_ms": e2e_ms,
            }

        # Graceful shutdown verification.
        t_shut = time.perf_counter()
        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        rc = proc.wait(timeout=10.0)
        shutdown_ms = (time.perf_counter() - t_shut) * 1000.0
        results["shutdown_exit_code"] = rc
        results["shutdown_ms"] = round(shutdown_ms, 2)
        results["stdout_line_count"] = len(stdout_lines)
        print(f"[voice-input] Worker exited cleanly (rc={rc}, shutdown={shutdown_ms:.1f}ms, stdout_lines={len(stdout_lines)})")
        if rc != 0:
            raise RuntimeError(f"Worker exited with non-zero code {rc}; stderr:\n{''.join(stderr_lines[-30:])}")
        return results
    finally:
        server.close()
        if proc.poll() is None:
            proc.terminate()
            proc.wait(timeout=5.0)
        t_out.join(timeout=2.0)
        t_err.join(timeout=2.0)
        if temp_config_path is not None and temp_config_path.exists():
            temp_config_path.unlink()


def _within_budget(candidate_ms: float, baseline_ms: float) -> bool:
    """Target: no regression beyond +5% or +30ms."""
    return candidate_ms <= max(baseline_ms * 1.05, baseline_ms + 30.0)


def compare_results(legacy_path: Path, vi_path: Path, *, min_reps: int = 5) -> int:
    legacy = json.loads(legacy_path.read_text(encoding="utf-8"))
    vi = json.loads(vi_path.read_text(encoding="utf-8"))

    all_passed = True
    if legacy.get("reps", 0) < min_reps or vi.get("reps", 0) < min_reps:
        print(f"FAIL: Both runs must have at least {min_reps} repetitions (legacy={legacy.get('reps')}, vi={vi.get('reps')})")
        all_passed = False

    print("\n=== Stage 1 Equivalence & Performance Comparison ===")
    for name in ("short", "medium", "long"):
        lc = legacy["clips"][name]
        vc = vi["clips"][name]

        hash_match = lc.get("sha256") == vc.get("sha256") and bool(lc.get("sha256"))
        det_ok = bool(lc.get("deterministic")) and bool(vc.get("deterministic"))
        normal_eq = lc["text_normal"] == vc["text_normal"] and all(
            t == lc["text_normal"] for t in vc.get("all_texts_normal", [vc["text_normal"]])
        )
        stripped_eq = lc["text_stripped"] == vc["text_stripped"] and all(
            t == lc["text_stripped"] for t in vc.get("all_texts_stripped", [vc["text_stripped"]])
        )

        # Primary comparison: worker interval (FINAL receipt -> RESULT dispatch) vs legacy equivalent.
        lc_wp50 = lc.get("worker_p50_ms", lc["p50_ms"])
        lc_wp95 = lc.get("worker_p95_ms", lc["p95_ms"])
        vc_wp50 = vc["worker_p50_ms"]
        vc_wp95 = vc["worker_p95_ms"]

        wp50_diff = vc_wp50 - lc_wp50
        wp50_pct = (wp50_diff / lc_wp50 * 100.0) if lc_wp50 > 0 else 0.0
        wp95_diff = vc_wp95 - lc_wp95
        wp95_pct = (wp95_diff / lc_wp95 * 100.0) if lc_wp95 > 0 else 0.0

        p50_ok = _within_budget(vc_wp50, lc_wp50)
        p95_ok = _within_budget(vc_wp95, lc_wp95)

        e2e_p50_diff = vc["p50_ms"] - lc["p50_ms"]
        e2e_p50_pct = (e2e_p50_diff / lc["p50_ms"] * 100.0) if lc["p50_ms"] > 0 else 0.0
        e2e_p95_diff = vc["p95_ms"] - lc["p95_ms"]
        e2e_p95_pct = (e2e_p95_diff / lc["p95_ms"] * 100.0) if lc["p95_ms"] > 0 else 0.0

        if not (hash_match and det_ok and normal_eq and stripped_eq and p50_ok and p95_ok):
            all_passed = False

        print(f"\nClip: {name} ({vc['duration_sec']:.2f}s, sha256_match={'PASS' if hash_match else 'FAIL'}, deterministic={'PASS' if det_ok else 'FAIL'})")
        print(f"  Parity text_normal   : {'PASS' if normal_eq else 'FAIL'}")
        print(f"  Parity text_stripped : {'PASS' if stripped_eq else 'FAIL'}")
        if not normal_eq:
            print(f"    legacy      : {lc['text_normal']!r}")
            print(f"    voice-input : {vc['text_normal']!r}")
        if not stripped_eq:
            print(f"    legacy      : {lc['text_stripped']!r}")
            print(f"    voice-input : {vc['text_stripped']!r}")
        print(
            f"  Worker P50           : legacy={lc_wp50:.1f}ms | voice-input={vc_wp50:.1f}ms | "
            f"delta={wp50_diff:+.1f}ms ({wp50_pct:+.1f}%) [{'PASS' if p50_ok else 'FAIL'}]"
        )
        print(
            f"  Worker P95           : legacy={lc_wp95:.1f}ms | voice-input={vc_wp95:.1f}ms | "
            f"delta={wp95_diff:+.1f}ms ({wp95_pct:+.1f}%) [{'PASS' if p95_ok else 'FAIL'}]"
        )
        print(
            f"  E2E P50 / P95        : legacy={lc['p50_ms']:.1f}/{lc['p95_ms']:.1f}ms | "
            f"voice-input={vc['p50_ms']:.1f}/{vc['p95_ms']:.1f}ms | "
            f"delta={e2e_p50_diff:+.1f}ms ({e2e_p50_pct:+.1f}%) / {e2e_p95_diff:+.1f}ms ({e2e_p95_pct:+.1f}%)"
        )

    print(
        f"\nVoice-input startup: spawn_to_ready={vi['spawn_to_ready_ms']:.1f}ms "
        f"(load={vi['load_ms']:.1f}ms, warmup={vi['warmup_ms']:.1f}ms), "
        f"shutdown={vi['shutdown_ms']:.1f}ms (rc={vi['shutdown_exit_code']}, stdout_lines={vi['stdout_line_count']})"
    )
    print(f"Overall Stage 1 verification (parity + determinism + latency budget): {'PASS' if all_passed else 'FAIL'}")
    return 0 if all_passed else 1


def main() -> int:
    parser = argparse.ArgumentParser(description="Stage 1 PCM equivalence and latency benchmark.")
    parser.add_argument("--target", choices=("legacy", "voice-input", "compare"), required=True)
    parser.add_argument("--samples-dir", type=Path, default=DEFAULT_SAMPLES_DIR)
    parser.add_argument("--legacy-dir", type=Path, default=DEFAULT_LEGACY_DIR)
    parser.add_argument("--config", type=Path, default=REPO_ROOT / "config.json")
    parser.add_argument("--hot-path", type=Path, default=None)
    parser.add_argument("--hot-rule-path", type=Path, default=None)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=6016)
    parser.add_argument("--reps", type=int, default=5)
    parser.add_argument("--out", type=Path, default=None)
    parser.add_argument("--legacy-json", type=Path, default=None)
    parser.add_argument("--vi-json", type=Path, default=None)
    args = parser.parse_args()

    if args.target == "legacy":
        res = benchmark_legacy(args.samples_dir, args.legacy_dir, args.host, args.port, args.reps)
        if args.out:
            args.out.write_text(json.dumps(res, ensure_ascii=False, indent=2), encoding="utf-8")
        return 0

    if args.target == "voice-input":
        res = benchmark_voice_input(
            args.samples_dir,
            args.config,
            args.reps,
            hot_path=args.hot_path,
            hot_rule_path=args.hot_rule_path,
        )
        if args.out:
            args.out.write_text(json.dumps(res, ensure_ascii=False, indent=2), encoding="utf-8")
        return 0

    if not args.legacy_json or not args.vi_json:
        parser.error("--compare requires --legacy-json and --vi-json")
    return compare_results(args.legacy_json, args.vi_json)


if __name__ == "__main__":
    sys.exit(main())
