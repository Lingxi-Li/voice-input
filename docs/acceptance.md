# Stage 3 End-to-End Acceptance & Benchmark Report

This document records the verified Stage 3 Option B packaging footprint, idle resource comparison, desktop compatibility checks, deterministic end-to-end latency measurements, and lifecycle validation executed against the deployed `dist\voice-input` bundle.

## 1. Option B Bundle & Disk Footprint

Built with `pwsh -File scripts\build.ps1` (`Release`, `-r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true`, `SatelliteResourceLanguages=en-US`) and deployed locally into `dist\voice-input` with `pwsh -File scripts\deploy.ps1` (`uv sync --frozen --no-dev`, eager CPython `pythonw.exe` validation with dynamic runtime resolution, read-only copy of the 7 minimal `llama.cpp` DLLs, self-contained copy of the 3 `Qwen3-ASR-1.7B` model weights, and zero absolute paths in `config.json`).

| Component | Files | Size (MB) | Notes |
|---|---:|---:|---|
| C# `.NET 10` single-file self-contained `win-x64` publish (`VoiceInput.exe` + `VoiceInput.pdb`) | 2 | 46.98 | Compressed single-file self-contained `WinExe` (`46.93 MB` exe + `0.05 MB` pdb, `en-US` satellite resources only), zero loose `.NET` DLLs, no bundled Python runtime, no PyInstaller |
| `worker/` source | 40 | 0.71 | 37 `.py` + 3 `.json` assets, zero `__pycache__`/`.pyc` |
| `config/` + root lockfiles & scripts | 9 | 0.24 | Clean `hot.txt` (3 entries), `hot-rule.txt` (5 rules), portable `config.json`, `pyproject.toml`, `uv.lock`, `deploy.ps1`, notices |
| **Pre-deploy staged app files total** | **51** | **47.93** | Down from 268 files / 109.93 MB multi-file publish; zero bundled Python runtime, zero model weights, zero unused locale folders |
| `llama/` minimal DLL subset | 7 | 58.43 | `llama.dll`, `ggml.dll`, `ggml-base.dll`, `libomp.dll`, `ggml-vulkan.dll`, `ggml-cpu-zen4.dll`, `ggml-cpu-x64.dll` |
| `.venv/` runtime dependencies | 2,013 | 108.72 | 16 packages from 5 locked runtime deps (including generated `.pyc` cache); zero `pytest`, zero bundled `python3*.dll` |
| **Runtime subtotal (excl. models)** | **2,071** | **215.08** | Legacy `internal/` (196 MB) + `core/` (101 MB) = **297 MB** (`-27.6%`, while including self-contained `.NET 10`) |
| `models/Qwen3-ASR-1.7B/` self-contained copy | 3 | 2,009.53 | `qwen3_asr_encoder_frontend.onnx`, `qwen3_asr_encoder_backend.onnx`, `qwen3_asr_llm.gguf` |
| **Total self-contained local install (`dist\voice-input`, excl. runtime `logs/`)** | **2,074** | **2,224.61** | Independent of `C:\apps\CapsWriter-Offline` with zero absolute paths in `config.json` |

- Verified `scripts\build.ps1` removes stale legacy multi-file `.NET` DLLs during in-place upgrades and asserts `VoiceInput.exe > 10 MB` with zero loose `.dll`, `.deps.json`, or `.runtimeconfig.json` files in `dist\voice-input` root.
- Verified `deploy.ps1` runs identically from both `scripts\deploy.ps1` and the staged `dist\voice-input\deploy.ps1`.
- Verified fail-fast validation before mutating `.venv`, `llama\`, `models\`, or `config.json` (and before stopping any running instance) when any required `llama.cpp` DLL or `Qwen3-ASR-1.7B` model file is missing.
- Verified in-place rebuilds via `scripts\build.ps1` and `scripts\rebuild.ps1` preserve `models\`, `.venv\`, `llama\`, `logs\`, and any saved local `audio.input_device_id` in `config.json` by default (resetting cleanly on `-Clean`), stop any running `dist\voice-input\VoiceInput.exe` by PID before updating files, and (for `scripts\rebuild.ps1`) restart it detached with `READY` verification.
- Verified `-CreateStartupShortcut` creates `voice-input.lnk` without modifying existing `capswriter_*.lnk` shortcuts.

## 2. Process, Port, Console, Single-Instance & Idle Resource Comparison

Measurements were taken on the deployed `dist\voice-input\VoiceInput.exe` after full warmup (`load = 10,703.8 ms`, `warmup = 800.0 ms`, end-to-end cold spawn-to-ready `13.72 s`), compared side-by-side against `docs/baseline.md` (note that WorkingSet, Private Commit, and unified-memory GPU Shared Memory overlap and cannot be summed directly).

| Metric | Legacy `CapsWriter-Offline` | `voice-input` (Deployed Option B) | Delta |
|---|---:|---:|---:|
| Total resident processes | 6 (`2× conhost`, client, server, Manager, worker) | **2** (`VoiceInput.exe` + CPython `pythonw.exe`) | `-4` processes |
| Console hosts (`conhost.exe`) | 2 | **0** | Eliminated |
| Open TCP/UDP listening ports | `0.0.0.0:6016` (WebSocket) | **0** (local Named Pipe only) | Eliminated |
| Front-end idle CPU (% of 1 core) | ~3.1% (historical 3 s sample) | **0.98%** (0.06% of 16 threads, >30 s sample) | `-68%` |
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

Verified during Stage 3 acceptance on an unlocked Windows 11 desktop against the compiled `VoiceInput` assembly and deployed `config.json` (historical pre-single-file verification; text injection and clipboard code remain unchanged):

- **Case-insensitive routing**: Verified `Weixin.exe`, `WeiXin.exe`, `weixin.exe`, `notepad.exe`, and `TELEGRAM.EXE` resolve to paste mode, `WeiXin.exe` resolves to forced trailing punctuation stripping, and non-listed processes resolve to Unicode typing.
  Note that `trash_punc_apps` defaults to `["Weixin.exe"]`, so `Notepad.exe` injects `text_normal` unless added to `trash_punc_apps`.
- **Real `Notepad.exe` paste path**: Mixed Chinese/English text with newlines (`67` chars) pasted into Windows 11 `Notepad.exe` with exact saved-file verification, exact lossless restoration of the pre-existing multi-line Unicode clipboard content, and `ExcludeClipboardContentFromMonitorProcessing` tagging verified.
- **Defect caught and fixed during real `Notepad.exe` E2E**: Windows synthesizes companion text formats (`CF_LOCALE`, `CF_TEXT`, `CF_OEMTEXT`) inside `CloseClipboard()`, incrementing `GetClipboardSequenceNumber()` by `+3` while keeping our private message-only HWND as clipboard owner; `SafeClipboardPaster` previously captured the sequence number before `CloseClipboard()`, falsely triggering `ClipboardChanged` on real Windows.
  Updated `SafeClipboardPaster` to capture and verify the post-close sequence number alongside `IsOwnerCurrent()` and added a regression test in `SafeClipboardTests.cs`.
- **Safe failure on non-reconstructible clipboard formats**: Populating the clipboard with a custom unregistered/non-allowlisted format returned `BackupFailed` without modifying the clipboard sequence number, text, or custom format data.
- **Real non-paste Win32 Edit typing path**: Mixed Chinese/English text with `\n` (`VK_RETURN`) and UTF-16 surrogate-pair emoji (`🚀🔥`) injected cleanly via `SendInput(KEYEVENTF_UNICODE)` while leaving the clipboard sequence number and content completely untouched.

## 4. Deterministic Fixed-PCM Parity & End-to-End Latency Benchmarks

### 4.1 Stage 1 Matched Side-by-Side Fixed-PCM Parity & Worker Benchmark

Completed in Stage 1 (`benchmarks/run_benchmark.py`, 5 repetitions per clip after warmup on the exact same 16 kHz mono float32 PCM fixtures) against the live legacy `C:\apps\CapsWriter-Offline` pipeline (legacy metric = worker-equivalent server `FINAL`→result plus client post-processing):

| Clip | Audio (s) | Exact Text Parity (`text_normal` / `text_stripped`) | Legacy P50 / P95 (ms) | `voice-input` P50 / P95 (ms) | Delta (P50 / P95) |
|---|---:|---|---:|---:|---:|
| `short.pcm` | 2.76 | 100% exact match | 1,335.9 / 1,486.5 | **1,248.5 / 1,384.8** | `-6.5%` / `-6.8%` |
| `medium.pcm` | 7.66 | 100% exact match | 2,779.3 / 3,138.4 | **2,829.0 / 2,844.1** | `+1.8%` / `-9.4%` |
| `long.pcm` (2-seg merge) | 74.04 | 100% exact match | 25,935.0 / 26,271.2 | **25,403.3 / 25,608.6** | `-2.1%` / `-2.5%` |

- All three clips passed exact dual-output text equivalence against the matched Stage 1 wordlist baseline and stayed well within the `+5%` / `+30 ms` latency target.
- These Stage 1 side-by-side numbers are a historical pre-P0/P1 matched-wordlist baseline (re-running side-by-side parity against legacy requires supplying matched `--hot-path` / `--hot-rule-path` files); subsequent ASR accuracy and reliability updates are documented in Section 4.3.

### 4.2 Stage 3 Unlocked Desktop End-to-End Injection Latency

Replayed deterministic 16 kHz mono float32 PCM fixtures (`benchmarks/samples/short.pcm` `2.76 s` and `medium.pcm` `7.66 s`, 5 repetitions each after warmup) through the deployed C# `WorkerManager` Named Pipe, deployed `dist\voice-input` Python worker, real foreground window detection, and real text injection on an unlocked Windows 11 desktop:

#### Non-Paste Win32 Edit Window (`SendInput` Unicode Typing)

| Clip | Audio (s) | Verified | `FINAL → RESULT` P50 / P95 (ms) | `FINAL → First Char` P50 / P95 (ms) | `FINAL → Last Char` P50 / P95 (ms) |
|---|---:|---:|---:|---:|---:|
| `short.pcm` | 2.76 | 5 / 5 | 693.81 / 734.40 | 715.79 / 742.27 | 740.99 / 764.12 |
| `medium.pcm` | 7.66 | 5 / 5 | 1,543.89 / 1,699.09 | 1,550.59 / 1,705.49 | 1,636.45 / 1,781.79 |

#### Real `Notepad.exe` (`paste_apps` Clipboard Paste + Restore)

| Clip | Audio (s) | Verified (Text / Restore) | `FINAL → RESULT` P50 / P95 (ms) | `FINAL → Ctrl+V` P50 / P95 (ms) | `FINAL → Restore Done` P50 / P95 (ms) |
|---|---:|---:|---:|---:|---:|
| `short.pcm` | 2.76 | 5 / 5 & 5 / 5 | 608.19 / 662.32 | 616.73 / 673.74 | 736.73 / 793.74 |
| `medium.pcm` | 7.66 | 5 / 5 & 5 / 5 | 1,392.20 / 1,574.93 | 1,400.05 / 1,589.57 | 1,520.05 / 1,709.57 |

- Named Pipe IPC overhead between worker `final_latency_ms` and C# `FINAL → RESULT` receipt measured `1.2–2.3 ms`.
- Real-time factor on the unlocked desktop measured `0.18–0.25`, consistent with the historical production range (`0.186–0.297` in `docs/baseline.md`).
- Also verified `long.pcm` (`74.04 s`, crossing the `68 s` segmentation threshold with `64 s` window / `60 s` hop) through the deployed C# `WorkerManager` produced deterministic merged dual outputs (`text_normal` `374` chars vs `text_stripped` `373` chars).

### 4.3 P0/P1 ASR Accuracy & Reliability Fix Batch Verification

Applied and verified the P0/P1 accuracy and reliability batch across the Python worker and C# WASAPI capture layer:

- **Encoder & Mel alignment**: Added the official 8-second (`104`-token) block-diagonal encoder attention mask (`-10000.0` outside windows, non-empty DML pad blocks), pre-log STFT frame slicing with non-finite and `peak > 1.0` amplitude guards in `FastWhisperMel`, and `seg_duration_sec + 2 * seg_overlap_sec <= model.chunk_size` config validation.
- **ChatML & decoder reliability**: Enforced strict startup special-token validation, official ChatML prompts (empty default system prompt, `\n` after both `<|im_end|>` markers, auto-language header generation + per-segment `<asr_text>` parsing, header-safe punctuation logit bias), dual EOS (`<|im_end|>` + `<|endoftext|>`), context-capacity preflight with `n_batch <= n_ctx` and dynamic `max_new_tokens <= 1024`, immediate decoding without rollback lag, short-token and 4..16-token phrase repetition detection with bounded retries (`0.2 / 0.4 / 0.6`, `top_k = 40`, `top_p = 0.85`), and the 4-argument b10621 `llama_sampler_init_penalties` ABI.
- **Post-processing & WASAPI capture**: Fixed `_merge_parts` and `_SPELLED_ACRONYM` in `adjust_space` so ordinary English phrases (`a test`, `I am`, `I think`) and separate numbers (`12 34`, `1 2 3`) are never merged while acronyms (`API`, `HTTP`, `FP16`, `FP32`, `3ASR`) merge cleanly; raised KeyUp WASAPI drain grace to `45 ms` (`75 ms` safety timeout) and serialized fallback `AudioResampler` resets/flushes across armed staging, recording handoff, and cancellation.
- **Silence and noise hallucination check**: Verified `0` hallucinations (`""` in both `text_normal` and `text_stripped`) across `silence_1.5s`, `silence_5.0s`, `room_noise_2.0s`, `hum_50hz_2.0s`, and `keyclick_2.0s`.
- **Sample accuracy & Named Pipe worker latency (`FINAL → RESULT`, 5 reps after warmup on `short.pcm` / `medium.pcm`, 1 rep on `long.pcm`)**:
  - `short.pcm` (`2.76 s`): P50 `647.31 ms` / P95 `679.30 ms`, exact `3ASR` output.
  - `medium.pcm` (`7.66 s`): P50 `1,311.63 ms` / P95 `1,441.31 ms`.
  - `long.pcm` (`74.04 s`, 2-segment merge): `12,195.23 ms`; `seg[0]` (`64 s`) corrected `桌面托盘`, `克劳德`, and `欧拉玛` (all preserved in the merged output), and `seg[1]` (`14.04 s`) recovered `Vulkan` (note that `merge_by_text` keeps `seg[0]`'s overlap wording at the 60–64 s join).

## 5. Lifecycle, Fault Recovery & Privacy Audit

- **Hotword reload**: `RELOAD_HOTWORDS` reloaded the default wordlists cleanly in `< 5 ms` while keeping the same resident worker PID (initially measured at `4.94 ms` with the Stage 3 baseline of `24` hotwords / `18` rules; re-verified after cleanup with `3` custom hotwords / `5` universal rules).
- **Worker lifecycle & tray menu**: The tray menu exposes `Status`, the dynamic `Input Device` submenu (defaulting to `System Default`, persisted to `audio.input_device_id`, with live switching, System Default fallback, and hot-plug switch-back), `Reload Hotwords & Rules`, `Open Config Folder`, and `Exit`; internal `WorkerManager` `StopAsync`, `StartAsync`, and `RestartAsync` lifecycle and crash-recovery paths remain verified with clean PID transitions and prior PID termination.
- **Graceful shutdown**: `ShutdownAsync` sent `SHUTDOWN`, logged `Received SHUTDOWN frame` and `Worker exited cleanly` in `dist\voice-input\logs\worker.log`, and exited with zero orphan processes.
- **Job Object crash/force-kill protection**: Force-killing only the deployed `VoiceInput.exe` (`Kill(entireProcessTree: false)`) immediately terminated the resident `pythonw.exe` worker via `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` in `54.6 ms` with zero orphan processes.
- **Privacy**: Audited both `dist\voice-input\logs\frontend.log` and `dist\voice-input\logs\worker.log` at the default `INFO` level across all runs; zero dictated text appeared in either log.

## 6. Verification Scope & Remaining Manual Checks

Automated acceptance across Stages 1–3 covered the 5-run matched fixed-PCM parity and worker P50/P95 benchmark against `C:\apps\CapsWriter-Offline`, the deployed Option B bundle footprint, process/port/console/single-instance/idle-resource benchmarks, live `VK_CAPITAL` state machine parity, real Windows 11 `Notepad.exe` paste/restore and non-paste Win32 Edit typing, unlocked desktop E2E injection latency, lifecycle/Job Object cleanup, and log privacy.
The following `docs/design.md` items remain manual interactive follow-up checks on the target machine:

- Ten live microphone dictation trials comparing interactive KeyUp-to-first-char and KeyUp-to-last-char latency against the legacy client.
- Interactive typing and paste verification in additional desktop apps (`Weixin.exe`, `Telegram.exe`, `github.exe`, `Code.exe`, `ms-teams.exe`, `firefox.exe`) and fullscreen RDP (`mstsc.exe` / `msrdc.exe`).
- Physical microphone hot-plug recovery and UAC/lock-screen missed-KeyUp hardware tests (logic covered by unit tests in `VoiceInput.Tests`).
