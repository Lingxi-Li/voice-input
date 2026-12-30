# Stage 3 End-to-End Acceptance & Benchmark Report

This document records the verified Stage 3 Option B packaging footprint, idle resource comparison, desktop compatibility checks, deterministic end-to-end latency measurements, and lifecycle validation executed against the deployed `dist\voice-input` bundle.

## 1. Option B Bundle & Disk Footprint

Built with `pwsh -File scripts\build.ps1` (`Release`, `--no-self-contained`) and deployed locally with `pwsh -File scripts\deploy.ps1` (`uv sync --frozen --no-dev`, direct CPython `pythonw.exe` resolution, read-only copy of the 7 minimal `llama.cpp` DLLs, and in-place validation of the external `Qwen3-ASR-1.7B` weights).

| Component | Files | Size (MB) | Notes |
|---|---:|---:|---|
| C# `.NET 10` publish (`VoiceInput.*`) | 5 | 0.38 | Framework-dependent `WinExe`, no PyInstaller |
| `worker/` source | 40 | 0.71 | 37 `.py` + 3 `.json` assets, zero `__pycache__`/`.pyc` |
| `config/` + root lockfiles & scripts | 9 | 0.21 | `hot.txt`, `hot-rule.txt`, `config.json`, `pyproject.toml`, `uv.lock`, `deploy.ps1`, notices |
| **Pre-deploy release bundle total** | **54** | **1.30** | Zero bundled Python runtime, zero model weights |
| `llama/` minimal DLL subset | 7 | 58.43 | `llama.dll`, `ggml.dll`, `ggml-base.dll`, `libomp.dll`, `ggml-vulkan.dll`, `ggml-cpu-zen4.dll`, `ggml-cpu-x64.dll` |
| `.venv/` runtime dependencies | 1,818 | 105.18 | 16 packages from 5 locked runtime deps; zero `pytest`, zero bundled `python3*.dll` |
| **Total deployed footprint (excl. shared 2,010 MB models)** | **1,879** | **164.90** | Legacy `internal/` (196 MB) + `core/` (101 MB) = **297 MB** (`-44.5%`) |

- Verified `deploy.ps1` runs identically from both `scripts\deploy.ps1` and the staged `dist\voice-input\deploy.ps1`.
- Verified fail-fast validation before mutating `.venv`, `llama\`, or `config.json` when any required `llama.cpp` DLL or `Qwen3-ASR-1.7B` model file is missing.
- Verified `-CreateStartupShortcut` creates `voice-input.lnk` without modifying existing `capswriter_*.lnk` shortcuts.

## 2. Process, Port, Console, Single-Instance & Idle Resource Comparison

Measurements were taken on the deployed `dist\voice-input\VoiceInput.exe` after full warmup (`load = 10,703.8 ms`, `warmup = 800.0 ms`, end-to-end cold spawn-to-ready `13.72 s`), compared side-by-side against `docs/baseline.md` (note that WorkingSet, Private Commit, and unified-memory GPU Shared Memory overlap and cannot be summed directly).

| Metric | Legacy `CapsWriter-Offline` | `voice-input` (Deployed Option B) | Delta |
|---|---:|---:|---:|
| Total resident processes | 6 (`2× conhost`, client, server, Manager, worker) | **2** (`VoiceInput.exe` + CPython `pythonw.exe`) | `-4` processes |
| Console hosts (`conhost.exe`) | 2 | **0** | Eliminated |
| Open TCP/UDP listening ports | `0.0.0.0:6016` (WebSocket) | **0** (local Named Pipe only) | Eliminated |
| Front-end idle CPU (% of 1 core) | ~3.1% (3 s sample) | **0.98%** (0.06% of 16 threads, >30 s sample) | `-68%` |
| Front-end Private Commit | 620 MB | **16.23 MB** | `-97.4%` |
| Front-end WorkingSet | 46 MB (after `EmptyWorkingSet`) | **61.86 MB** | Kept hot in RAM |
| Front-end Threads | 30 | **20** | `-10` |
| Worker idle CPU | 0% | **0.00%** | Parity |
| Worker Private Commit | 4,030 MB | **4,018.91 MB** | Parity |
| Worker GPU Shared Memory | 2,060 MB | **1,946.27 MB** | `-113.7 MB` |
| Worker WorkingSet | 1,525 MB (after `EmptyWorkingSet`) | **3,434.29 MB** | Resident (no paging stall) |
| Worker Threads | 32 | **35** | +3 |
| Eliminated intermediate server/console commit | 1,077 MB (`conhost` + server + `Manager`) | **0 MB** | `-1,077 MB` |
| Total threads across all processes | 107 | **55** | `-48.6%` |

- **Direct CPython launch**: Confirmed the child worker runs `...\cpython-3.14-windows-x86_64-none\pythonw.exe` directly with zero `.venv\Scripts\python.exe` launcher shim and zero child processes.
- **Loaded `llama.cpp` modules**: Confirmed `pythonw.exe` loads `llama.dll`, `ggml.dll`, `ggml-base.dll`, `libomp.dll`, `ggml-vulkan.dll`, and `ggml-cpu-zen4.dll` directly from `dist\voice-input\llama\`.
- **Single-instance guard**: Launching a second `dist\voice-input\VoiceInput.exe` exited in `235.1 ms` with exit code `0`, leaving strictly 2 resident processes.

## 3. Live Hotkey & Desktop App Compatibility

### 3.1 Live `VK_CAPITAL` State Machine (`WH_KEYBOARD_LL`)

Verified directly against the running deployed `dist\voice-input\VoiceInput.exe`:

- Short press (`90 ms < 0.3 s`) from OFF toggled CapsLock ON and fired zero dictation tasks; short press from ON toggled CapsLock OFF with zero dictation tasks.
- Long press (`450 ms >= 0.3 s`) from initial CapsLock OFF fired a live WASAPI + Named Pipe + worker task and restored CapsLock to OFF after the 50 ms restore delay.
- Long press (`450 ms >= 0.3 s`) from initial CapsLock ON restored CapsLock to ON.
- Rapid re-press within the 50 ms restore window (`400 ms` hold + `20 ms` gap + `400 ms` hold from OFF -> OFF; `400 ms` hold + `20 ms` gap + `90 ms` short press from OFF -> ON) preserved exact CapsLock toggle parity.

### 3.2 Per-App Injection & Clipboard Safety

Verified on an unlocked Windows 11 desktop using the deployed `VoiceInput.dll` and `config.json`:

- **Case-insensitive routing**: Verified `Weixin.exe`, `WeiXin.exe`, `weixin.exe`, `notepad.exe`, and `TELEGRAM.EXE` resolve to paste mode, `WeiXin.exe` resolves to forced trailing punctuation stripping, and non-listed processes resolve to Unicode typing.
- **Real `Notepad.exe` paste path**: Mixed Chinese/English text with newlines (`67` chars) pasted into Windows 11 `Notepad.exe` with exact saved-file verification, exact lossless restoration of the pre-existing multi-line Unicode clipboard content, and `ExcludeClipboardContentFromMonitorProcessing` tagging verified.
- **Defect caught and fixed during real `Notepad.exe` E2E**: Windows synthesizes companion text formats (`CF_LOCALE`, `CF_TEXT`, `CF_OEMTEXT`) inside `CloseClipboard()`, incrementing `GetClipboardSequenceNumber()` by `+3` while keeping our private message-only HWND as clipboard owner; `SafeClipboardPaster` previously captured the sequence number before `CloseClipboard()`, falsely triggering `ClipboardChanged` on real Windows.
  Updated `SafeClipboardPaster` to capture and verify the post-close sequence number alongside `IsOwnerCurrent()` and added a regression test in `SafeClipboardTests.cs`.
- **Safe failure on non-reconstructible clipboard formats**: Populating the clipboard with a custom unregistered/non-allowlisted format returned `BackupFailed` without modifying the clipboard sequence number, text, or custom format data.
- **Real non-paste Win32 Edit typing path**: Mixed Chinese/English text with `\n` (`VK_RETURN`) and UTF-16 surrogate-pair emoji (`🚀🔥`) injected cleanly via `SendInput(KEYEVENTF_UNICODE)` while leaving the clipboard sequence number and content completely untouched.

## 4. Deterministic End-to-End Latency Benchmark

Replayed deterministic 16 kHz mono float32 PCM fixtures (`benchmarks/samples/short.pcm` `2.76 s` and `medium.pcm` `7.66 s`, 5 repetitions each after warmup) through the deployed C# `WorkerManager` Named Pipe, deployed `dist\voice-input` Python worker, real foreground window detection, and real text injection on an unlocked Windows 11 desktop:

### 4.1 Non-Paste Win32 Edit Window (`SendInput` Unicode Typing)

| Clip | Audio (s) | Verified | `FINAL → RESULT` P50 / P95 (ms) | `FINAL → First Char` P50 / P95 (ms) | `FINAL → Last Char` P50 / P95 (ms) |
|---|---:|---:|---:|---:|---:|
| `short.pcm` | 2.76 | 5 / 5 | 693.81 / 734.40 | 715.79 / 742.27 | 740.99 / 764.12 |
| `medium.pcm` | 7.66 | 5 / 5 | 1,543.89 / 1,699.09 | 1,550.59 / 1,705.49 | 1,636.45 / 1,781.79 |

### 4.2 Real `Notepad.exe` (`paste_apps` Clipboard Paste + Restore)

| Clip | Audio (s) | Verified (Text / Restore) | `FINAL → RESULT` P50 / P95 (ms) | `FINAL → Ctrl+V` P50 / P95 (ms) | `FINAL → Restore Done` P50 / P95 (ms) |
|---|---:|---:|---:|---:|---:|
| `short.pcm` | 2.76 | 5 / 5 & 5 / 5 | 608.19 / 662.32 | 616.73 / 673.74 | 736.73 / 793.74 |
| `medium.pcm` | 7.66 | 5 / 5 & 5 / 5 | 1,392.20 / 1,574.93 | 1,400.05 / 1,589.57 | 1,520.05 / 1,709.57 |

- Named Pipe IPC overhead between worker `final_latency_ms` and C# `FINAL → RESULT` receipt measured `1.2–2.3 ms`.
- Real-time factor on the unlocked desktop measured `0.18–0.25`, in line with the historical production range (`0.186–0.297` in `docs/baseline.md`).
- Also verified `long.pcm` (`74.04 s`, crossing the `68 s` segmentation threshold with `64 s` window / `60 s` hop) produced deterministic merged dual outputs (`text_normal` `374` chars vs `text_stripped` `373` chars).

## 5. Lifecycle, Fault Recovery & Privacy Audit

- **Hotword reload**: `RELOAD_HOTWORDS` reloaded `24` phoneme hotwords and `18` regex rules in `4.94 ms` while keeping the same resident worker PID.
- **Stop / Start / Restart**: `StopAsync` transitioned cleanly to `Stopped` with worker exit verified; `StartAsync` and `RestartAsync` launched fresh worker PIDs cleanly with prior PIDs terminated.
- **Graceful shutdown**: `ShutdownAsync` sent `SHUTDOWN`, logged `Received SHUTDOWN frame` and `Worker exited cleanly` in `dist\voice-input\logs\worker.log`, and exited with zero orphan processes.
- **Job Object crash/force-kill protection**: Force-killing only the deployed `VoiceInput.exe` (`Kill(entireProcessTree: false)`) immediately terminated the resident `pythonw.exe` worker via `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` in `54.6 ms` with zero orphan processes.
- **Privacy**: Audited both `dist\voice-input\logs\frontend.log` and `dist\voice-input\logs\worker.log` at the default `INFO` level across all runs; zero dictated text appeared in either log.

## 6. Verification Scope & Remaining Manual Checks

Stage 3 automated acceptance covered the deployed Option B bundle footprint, process/port/console/single-instance/idle-resource benchmarks, live `VK_CAPITAL` state machine parity, real Windows 11 `Notepad.exe` paste/restore and non-paste Win32 Edit typing, deterministic E2E PCM latency (`short.pcm` and `medium.pcm` × 5 reps, `long.pcm` × 1), lifecycle/Job Object cleanup, and log privacy.
The following `docs/design.md` items remain manual interactive follow-up checks on the target machine:

- Matched 5-run side-by-side replay of `short.pcm`, `medium.pcm`, and `long.pcm` against a live legacy `CapsWriter-Offline` server via `benchmarks/run_benchmark.py` to assert exact text equivalence and the `+5% / +30 ms` latency ceiling (historical RTF ranges in `docs/baseline.md` do not substitute for a matched side-by-side run).
- Ten live microphone dictation trials comparing interactive KeyUp-to-first-char and KeyUp-to-last-char latency against the legacy client.
- Interactive typing and paste verification in additional desktop apps (`Weixin.exe`, `Telegram.exe`, `github.exe`, `Code.exe`, `ms-teams.exe`, `firefox.exe`) and fullscreen RDP (`mstsc.exe` / `msrdc.exe`), as well as physical microphone hot-plug and UAC/lock-screen missed-KeyUp recovery (covered by unit tests in `VoiceInput.Tests`).
