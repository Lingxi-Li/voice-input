# Local Environment & Production Baseline

This document records the measured hardware, runtime, and production metrics observed from `C:\apps\CapsWriter-Offline` prior to implementing `voice-input`.

## 1. Local Hardware & Runtimes

- OS: Microsoft Windows 11 Enterprise.
- CPU: AMD Ryzen AI 7 PRO 350 (8 cores, 16 threads).
- GPU: AMD Radeon 860M integrated graphics (unified memory architecture).
- System RAM: 32 GB.
- Installed toolchains: `.NET 10 SDK (10.0.405)`, `.NET 8 / 10 Desktop Runtime`, `uv`, and `Python 3.14`.

## 2. Production Install & Model Assets

- Install directory: `C:\apps\CapsWriter-Offline`.
- Startup shortcuts: `capswriter_client.lnk` and `capswriter_server.lnk` in the user Startup folder, each launching `start_client.exe` or `start_server.exe` through a minimized `conhost.exe`.
- Installed model: `Qwen3-ASR-1.7B` only (~`2.01 GB` total); no other ASR engines or ForcedAligner models are installed.
  - `models/Qwen3-ASR/Qwen3-ASR-1.7B/qwen3_asr_encoder_frontend.onnx` (~23 MB)
  - `models/Qwen3-ASR/Qwen3-ASR-1.7B/qwen3_asr_encoder_backend.onnx` (~583 MB)
  - `models/Qwen3-ASR/Qwen3-ASR-1.7B/qwen3_asr_llm.gguf` (Q5_K, ~1.40 GB, all 28 layers offloaded to `Vulkan0`)
- Observed `llama.cpp` DLLs loaded by the worker process: `llama.dll`, `ggml.dll`, `ggml-base.dll`, `ggml-vulkan.dll`, `ggml-cpu-zen4.dll`, and `ggml-rpc.dll`.
- Disk footprint of the production directory: `models/` 2010 MB, `internal/` 196 MB, `core/` 101 MB (including unpruned `llama-*.exe` binaries and multi-arch CPU DLLs), and `logs/` 6.6 MB.

## 3. Observed Usage Profile (From Production Logs)

- Completed dictations: 4,402 total, with audio duration P50 `2.95s`, P95 `6.85s`, and max `14.05s`.
- Shortcut usage: all completed dictations were triggered via `CapsLock`; mouse `X2` had only 2 short-press cancellations and 0 completed dictations.
- Output modes and frequent target apps: typing mode dominates across `github.exe`, `mstsc.exe`, `msrdc.exe`, `ms-teams.exe`, `firefox.exe`, `Code.exe`, `msedge.exe`, and `OUTLOOK.EXE`; paste fallback fired 79 times (`Weixin.exe` 75, `Notepad.exe` 4).
- Post-processing rewrites: 130 dictations were modified by hotwords or regex rules.
- Unused features: 0 file transcriptions, 0 `enter_apps` auto-enter triggers, `llm_enabled = False`, `save_audio = False`, `udp_broadcast = False`, and `udp_control = False`.

## 4. Production Performance & Resource Baseline

### 4.1 Process & Resource Snapshot

Measurements below were taken after ~80 minutes of uptime (note that the legacy app invokes `EmptyWorkingSet`, and WorkingSet, Private Commit, and unified-memory GPU Shared Memory overlap and cannot be summed directly).

| Process | Role | WorkingSet | Private Commit | GPU Shared | Threads | Total CPU | 3s Idle Sample |
|---|---|---:|---:|---:|---:|---:|---:|
| `conhost.exe` × 2 | Console hosts | 38 MB | 12 MB | - | 6 | 1.5s | - |
| `start_client.exe` | Client | 46 MB | 620 MB | - | 30 | 90.5s | ~3.1% of 1 core |
| `start_server.exe` | Server main | 37 MB | 536 MB | - | 20 | 7.5s | 0% |
| `start_server.exe` | `Manager` child | 25 MB | 529 MB | - | 19 | 2.3s | 0% |
| `start_server.exe` | ASR worker | 1,525 MB | 4,030 MB | 2,060 MB | 32 | 58.1s | 0% |

### 4.2 Inference & Startup Latency

- Recent 30 utterances (duration `1.10s–6.40s`, mean `2.95s`): inference time `0.34s–1.21s`, RTF `0.186–0.297`.
- Worker Vulkan allocations: model weights `1193.93 MiB (Vulkan0)` + `204.02 MiB (Vulkan_Host)`, KV cache `224.00 MiB (n_ctx = 2048)`, compute buffer `300.75 MiB (Vulkan0)` + `10.02 MiB (Vulkan_Host)`.
- Model load time: internal loader timing `7.86s–11.09s`, with recent end-to-end worker spawn-to-ready time around `13.8s`.

## 5. Production Install vs. Upstream Repo Notes

- Reference source commit: `C:\personal\repos\CapsWriter-Offline` at `124aa3f` (MIT License, `Copyright (c) 2026 Haujet Zhao`).
- Core inference and post-processing source files (`qwen_asr_gguf`, `llama.py`, `format_tools.py`, `algo_phoneme.py`, `rag_fast.py`, `rag_accu.py`) match the running install once CRLF/LF line-ending differences are ignored (the installed build already supports hotword blacklists); only `token_merger.py` (unused by `voice-input`) differs in content.
- `config/hot.txt` and `config/hot-rule.txt` are synced directly from `C:\apps\CapsWriter-Offline`; relative to the upstream repo, the local install omits the `cloud` alias/blacklist example on the `Claude` entry and the uppercase-abbreviation dot-removal regex.
- The local install bundles Python 3.11 inside `internal/`, whereas the upstream `CapsWriter-Offline` repo has moved to `uv` with Python 3.14; `voice-input` uses `uv` directly.
