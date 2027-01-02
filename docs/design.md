# voice-input Design Specification

## 1. Goals & Scope

This project rewrites local Windows offline voice dictation into a cleaner, lighter architecture that eliminates redundant processes, network exposure, idle CPU waste, and unused dependencies without degrading recognition accuracy or end-to-end latency.

### In Scope

- Hotkey trigger: non-blocking hold-to-dictate on `CapsLock` (logical `VK_CAPITAL`), where short presses (`< 0.3s`) toggle CapsLock normally and long presses (`>= 0.3s`) automatically restore the CapsLock toggle state on release.
- Speech recognition: resident `Qwen3-ASR-1.7B` inference (ONNX Encoder on CPU and `llama.cpp` Decoder on Vulkan GPU) with streaming segmentation and merging for utterances longer than 68 seconds.
- Chinese/English post-processing: `chinese_itn` numeral conversion, `adjust_space` CJK-Latin spacing, `zhconv` Simplified Chinese normalization, `hot.txt` phoneme RAG replacement, single trailing punctuation stripping for short utterances or configured apps, and `hot-rule.txt` regex substitution.
- Text injection: Unicode typing via `SendInput` by default, with automatic clipboard paste-and-restore fallback for configured apps (`Weixin.exe`, `Notepad.exe`, `Telegram.exe`).
- Single tray management: unified status icon, WASAPI input device selection, manual hotword/rule reload, config directory shortcut, and clean unified exit.

### Explicitly Out of Scope

- WebSocket server, `0.0.0.0` listening ports, multi-client state, `multiprocessing.Manager()`, and `conhost` console windows.
- File transcription, SRT/TXT/JSON export, ForcedAligner, and `text_accu` dual timestamp-aligned merging.
- All ASR engines other than `Qwen3-ASR`, external punctuation models, duplicated embedded `export/gguf` tooling, and `hot-server.txt`.
- LLM polishing, Toast popups, `watchdog` automatic hot-reloading, audio file saving, diary archiving, UDP broadcast/control, `enter_apps` auto-enter, and mouse `X2` shortcuts.
- Default `DEBUG` logging that writes dictated text to disk.

## 2. Architecture Overview

The application uses a strict two-process architecture communicating over a local-only Windows Named Pipe with binary framing.

```text
┌─────────────────────────────────────────────────────────────────┐
│ C# Front-End (.NET 10 WinExe, Single Instance, Single Tray)     │
│ ├── WH_KEYBOARD_LL (dedicated message pump, logical VK_CAPITAL) │
│ ├── Event-driven always-on WASAPI capture (16kHz Mono float32)  │
│ ├── Foreground window check + SendInput / clipboard paste       │
│ └── Windows Job Object managing worker lifecycle                │
└────────────────────────────────┬────────────────────────────────┘
                                 │ Local Named Pipe (binary <BII)
                                 │ PIPE_REJECT_REMOTE_CLIENTS + user DACL
┌────────────────────────────────▼────────────────────────────────┐
│ Slim Python Worker (Resident, 5 top-level deps locked by uv)    │
│ ├── Pipe reader thread ──▶ bounded queue ──▶ inference thread   │
│ ├── Long-audio segmenter (68s trigger / 64s window / 60s hop)   │
│ ├── Qwen3-ASR-1.7B (ONNX CPU + llama.cpp Vulkan GPU)            │
│ └── Post-processing pipeline (normal & stripped text variants)  │
└─────────────────────────────────────────────────────────────────┘
```

### Process Lifecycle & Tray Ownership

- Single-instance guard: the C# front-end acquires a named `Mutex` on startup to prevent duplicate instances.
- Job Object binding: attach `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` at process creation time via `PROC_THREAD_ATTRIBUTE_JOB_LIST` and restrict `CreateProcessW` handle inheritance via `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` exclusively to the redirected stdio handles (never inheriting the Job Object or Named Pipe server handles).
- Tray menu: disabled status indicator, dynamic `Input Device` submenu (enumerating active WASAPI capture endpoints only on open, defaulting to `System Default`), `Reload Hotwords & Rules` (without restarting the model), `Open Config Folder`, and `Exit`.
- Exit semantics: clicking Exit sends `SHUTDOWN` over the Named Pipe so the worker cleanly releases ONNX and Vulkan resources within a 2–3 second timeout before force termination, while the Job Object guarantees immediate OS-level cleanup if the front-end crashes or is killed.
- Fault recovery: if the worker exits unexpectedly, the front-end restarts it with backoff, updates tray status, and discards in-flight results from stale `TaskId` values.

## 3. Front-End Design (C# / .NET 10)

### 3.1 Keyboard Hook & State Machine

- Register a standard `WH_KEYBOARD_LL` hook on a dedicated message-pump thread without installing any mouse hook.
- Filter only `vkCode == VK_CAPITAL (0x14)` inside the callback, always invoke `CallNextHookEx` (non-blocking), and perform no disk I/O or blocking work on the hook thread.
- Prevent self-capture primarily by tagging synthesized restore events with a custom `ULONG_PTR dwExtraInfo` value, paired with a brief generation-scoped `LLKHF_INJECTED` Down+Up pair filter strictly around our own restore `SendInput` (disarming on repeated KeyDown or physical KeyDown) so remote desktop clients (`mstsc.exe`/`msrdc.exe`) that overwrite `dwExtraInfo` on re-injection do not trigger self-capture; never broadly reject `LLKHF_INJECTED` or couple to any third-party tool.
- State machine behavior:
  - KeyDown (ignoring key auto-repeat): capture a high-resolution timestamp, enter the recording state, and buffer PCM audio starting from `t = 0`.
  - KeyUp with duration `< 0.3s`: cancel recording silently, send `CANCEL` to the worker, and do not synthesize a restore key.
  - KeyUp with duration `>= 0.3s`: flush trailing audio, send `FINAL`, and asynchronously synthesize a `VK_CAPITAL` Down+Up after ~50ms to restore the toggle state.
- Match existing `pynput` restoration semantics by sending `wVk = VK_CAPITAL` and `wScan = MapVirtualKey(VK_CAPITAL, MAPVK_VK_TO_VSC)` as standard Down+Up events without `KEYEVENTF_SCANCODE`.
- Handle edge cases cleanly: initial CapsLock ON/OFF states, re-pressing within the 50ms restore window, and state reset if a KeyUp event is missed.

### 3.2 WASAPI Audio Capture

- Keep shared-mode, event-driven WASAPI capture open so speech is captured immediately upon KeyDown without device-open latency.
- First attempt initialization with `AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY` targeting `16kHz / Mono / float32`; if unsupported by the driver, fall back to the device mix format followed by a stateful anti-aliased resampler serialized under the session lock with clean filter-state resets across armed staging, recording handoff, cancellation, and finish flushing.
- Drain and release all WASAPI capture packets even while idle without copying or enqueueing them.
- During recording, use packet QPC timestamps to handle start/end boundaries, honor `AUDCLNT_BUFFERFLAGS_SILENT`, recover from stream glitches or invalidated devices, and subscribe to `IMMNotificationClient` for zero-polling event-driven device routing.
- Support optional preferred endpoint selection persisted in `audio.input_device_id` (`""` = System Default): switch live without restarting the Python worker, ignore `OnDefaultDeviceChanged` while a pinned endpoint is active, fall back to System Default when the pinned endpoint is missing/inactive/unopenable, and automatically switch back via `OnDeviceStateChanged` / `OnDeviceAdded` when the preferred endpoint comes back online.
- Fix the legacy `recorder.py` dropped-chunk bug when first crossing the `0.3s` threshold by flushing both the `0..0.3s` buffer and the current audio chunk together.
- Once past the threshold, stream `AUDIO_CHUNK` frames every 100–200ms and on KeyUp wait up to a `45 ms` packet-drain grace (`75 ms` backup safety timeout, with zero added delay once the target QPC end timestamp has arrived) before flushing remaining samples and sending `FINAL`.

### 3.3 Foreground Window Detection & Text Injection

- Upon receiving `RESULT` from the worker, query the foreground HWND and process name once via `GetForegroundWindow`, `GetWindowThreadProcessId`, and `QueryFullProcessImageName`.
- Match the process name case-insensitively against `trash_punc_apps` (for example matching both `WeiXin.exe` and `Weixin.exe`) to choose `text_stripped` vs `text_normal`, and case-insensitively against `paste_apps` to choose paste vs typing; re-verify the foreground HWND immediately before injection to avoid typing into the wrong window after a focus switch.
- Typing mode: mirror the legacy Windows `keyboard` library behavior by mapping `\n` to `VK_RETURN` and injecting all other characters (ASCII, CJK, and UTF-16 surrogate pairs) via `SendInput(KEYEVENTF_UNICODE)`; account for held modifier keys (`Ctrl`/`Alt`/`Shift`/`Win`) and verify `SendInput` return counts and UIPI elevation boundaries.
- Paste fallback mode (defaulting to `Weixin.exe`, `Notepad.exe`, `Telegram.exe`):
  - Open the clipboard with brief retries on an STA thread and deep-copy common clipboard formats for backup; if reliable backup fails, do not overwrite the clipboard and instead fall back to Unicode typing or cancel the paste with a warning log.
  - Set `ExcludeClipboardContentFromMonitorProcessing` alongside the temporary text so Windows clipboard history and cloud sync ignore it (RDP clipboard redirection remains an OS-level boundary).
  - Synthesize `Ctrl+V` and restore the backup after a short delay only if `GetClipboardSequenceNumber()` is unchanged, preventing clobbering of content newly copied by the user.

## 4. Local IPC Protocol

- Transport: a local-only Windows Named Pipe with a random per-launch name passed to the worker via CLI argument, created with `PIPE_REJECT_REMOTE_CLIENTS` and a current-user-only DACL.
- Standard stream isolation: never multiplex protocol frames over `stdout`/`stderr`; the C# front-end asynchronously drains native child `stdout`/`stderr` to prevent pipe buffer deadlocks without dumping raw native output to logs.
- Frame layout: packed little-endian header `<BII` (1-byte `Type`, 4-byte unsigned `TaskId`, 4-byte unsigned `Length`) followed by `Length` bytes of `Payload`, enforcing a strict maximum frame size and full read/write loops.

| Direction | Type | Payload |
|---|---|---|
| C# → Worker | `AUDIO_CHUNK` | Raw `float32` 16kHz mono PCM bytes |
| C# → Worker | `FINAL` | Empty payload signaling end of audio for `TaskId` |
| C# → Worker | `CANCEL` | Empty payload discarding buffered audio and unstarted work for `TaskId` |
| C# → Worker | `RELOAD_HOTWORDS` | Empty payload reloading `hot.txt` and `hot-rule.txt` |
| C# → Worker | `SHUTDOWN` | Empty payload requesting graceful model teardown and exit |
| Worker → C# | `READY` | JSON bytes with warmup timings and ready status |
| Worker → C# | `RESULT` | JSON bytes containing `text_normal`, `text_stripped`, audio duration, ASR time, and post-processing time |
| Worker → C# | `ERROR` | JSON bytes with error code and brief message (no dictated text) |

- Concurrency: decouple the worker's pipe-reader thread from its inference thread using a bounded queue so active inference never blocks subsequent audio chunks, cancellations, or shutdown; serialize all outbound pipe writes through a single writer.

## 5. Worker Design (Python)

### 5.1 Dependency & Binary Trimming

- Keep only 5 top-level Python dependencies: `numpy`, `onnxruntime`, `gguf`, `pypinyin`, and `rapidfuzz`.
- When porting modules from `CapsWriter-Offline`, strip unused imports of `soundfile`/`srt` from inference code and `watchdog`/`rich` from hotword code, carrying only the dictionary assets required by `chinese_itn` and `zhconv`.
- Copy only the verified 7-DLL minimal `llama.cpp` subset into `voice-input`'s own deployment directory (`llama.dll`, `ggml.dll`, `ggml-base.dll`, `libomp.dll`, `ggml-vulkan.dll`, `ggml-cpu-zen4.dll`, and `ggml-cpu-x64.dll` as the generic CPU fallback; `ggml-rpc.dll` is omitted because local inference does not use RPC), and never delete or modify files inside `C:\apps\CapsWriter-Offline`.

### 5.2 Segmentation & Qwen3-ASR Inference

- Own long-audio segmentation exclusively in the worker: with `seg_duration = 60s` and `seg_overlap = 4s`, trigger decoding of the leading `64s` whenever buffered audio reaches `68s` (`seg_duration + 2 * seg_overlap`) and advance by `60s`, guaranteeing at least an `8s` remaining tail while validating `seg_duration + 2 * seg_overlap <= model.chunk_size` (`80s`) so pre-trigger final segments can never be silently truncated.
- Run `Qwen3-ASR-1.7B` inference with ONNX Encoder on CPU and GGUF LLM Decoder on Vulkan GPU (`n_ctx = 2048`, `n_batch = min(4096, n_ctx)`, 4-argument b10621 `llama_sampler_init_penalties` ABI):
  - `FastWhisperMel` sanitizes non-finite samples, normalizes only waveforms whose peak exceeds `1.0`, slices STFT frames to `len(audio) // hop_length` before `log10` and `max()` to match HuggingFace `WhisperFeatureExtractor`, and safely handles ultra-short arrays.
  - `QwenAudioEncoder` applies the official 8-second (`104`-token, `n_window = 50`, `n_window_infer = 800`) block-diagonal attention mask (`-10000.0` outside diagonal blocks, keeping padded DML query rows non-empty so softmax never yields NaN).
  - `QwenASRInternalEngine` strictly validates all required special and structural tokens at startup, formats prompts in official ChatML (empty system body when `context` is empty, `\n` after both `<|im_end|>` markers, `<|im_start|>assistant\n` for `language="auto"` vs `language <Lang><asr_text>` for forced languages), withholds Chinese intra-sentence punctuation (`，、；：`, `-2.5`) logit bias until `<asr_text>` is emitted in auto-language mode, and strips auto-language headers cleanly per segment before `merge_by_text`.
  - Decoding enforces dual EOS (`<|im_end|>` and `<|endoftext|>`), context-capacity preflight with dynamic `max_new_tokens = min(1024, n_ctx - total_len)` and privacy-safe truncation warnings, immediate token decoding without rollback lag, and short-token plus 4..16-token phrase repetition detection with 4-attempt retries (attempt 0 greedy `temperature = 0.0`, retries at `temperature = 0.2 / 0.4 / 0.6`, `top_k = 40`, `top_p = 0.85`).
- Startup warmup: run one short silent clip through the full Encoder, Decoder, and post-processing pipeline before emitting `READY` so the first real utterance has low latency.
- Optional tuning candidates (adopt only after benchmarking confirms no latency or accuracy regression): constraining `OPENBLAS_NUM_THREADS`, reusing `LlamaBatch` (preserving its 4-plane M-RoPE position buffer), and testing `n_ubatch` sizes.

### 5.3 Post-Processing Pipeline (Exact Semantic Parity)

1. For each decoded segment, strip `@@`, collapse consecutive whitespace, and merge into the session text via `merge_by_text`.
2. On `FINAL`, after all segments are merged, execute final formatting in exact order:
   - `chinese_to_num` (`chinese_itn`)
   - `adjust_space` (merging fragmented uppercase acronyms and uppercase+digit tech tokens such as `A P I`, `F P16`, `F P 32`, and `3A S R` while preserving separate digit sequences like `12 34` and ordinary English phrases like `a test`, `I am`, and `I think`)
   - `zhconv_convert(text, 'zh-hans')`
   - `PhonemeCorrector` phoneme RAG substitution (preserving `hot_thresh = 0.85` and `hot_similar = 0.6`, which affects coarse candidate filtering, along with `|` aliases and `~~~` blacklists)
3. Fork into two output strings while preserving standalone single punctuation characters (matching legacy `(?<=.)[trash_punc]$` so a lone `。` is not erased to empty):
   - `text_normal`: if semantic unit count `<= trash_punc_thresh (8)`, strip at most one trailing character in `trash_punc ('，。,.')`, then apply `hot-rule.txt` regex rules.
   - `text_stripped`: unconditionally strip at most one trailing character in `trash_punc`, then apply `hot-rule.txt` regex rules.

## 6. Configuration, Privacy & Option B Packaging

### 6.1 Configuration & Logging

- Consolidate settings into a single portable `config.json` covering relative model paths (`models/Qwen3-ASR-1.7B`), relative `llama.cpp` DLL directory (`llama`), auto-resolved Python interpreter and `site-packages` (`""`, resolved dynamically at startup from `<app_root>\.venv\pyvenv.cfg`), hold threshold, optional WASAPI input device ID (`audio.input_device_id`, default `""` for System Default, persisted atomically on tray selection), segmentation parameters, post-processing toggles and wordlist paths (`config/hot.txt`, `config/hot-rule.txt`), `paste_apps`, `trash_punc_apps`, and log level/directory (`logs`), with zero absolute paths in default self-contained mode.
- Default wordlists exclude upstream `HaujetZhao/CapsWriter-Offline` example and author entries: `config/hot.txt` keeps only the 3 custom entries (`Kusto`, `子会话`, `主会话`), and `config/hot-rule.txt` keeps only the 5 universal ASR marker cleanup (`\/sil`, `\[breath\]`) and CJK-numeral spacing rules.
- Default log level is `INFO`, recording only lifecycle events, audio device changes, errors, and numeric timing metrics, with zero dictated text logged.

### 6.2 Packaging (Option B: Self-Contained Bundle + Local `uv` Deployment)

- Release output includes the single-file compressed self-contained `.NET 10` (`win-x64`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, trimmed to `en-US` satellite resources via `SatelliteResourceLanguages`) WinExe (preventing background .NET Desktop Runtime upgrades from breaking the installed app while keeping the bundle root free of loose `.NET` runtime DLLs), Python worker source, `pyproject.toml`, `uv.lock`, `.python-version`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, portable `config.json`, `config/hot*.txt`, and `deploy.ps1`, with no bundled Python runtime and no PyInstaller.
- The local deployment script (`scripts/deploy.ps1`) runs `uv sync --frozen --no-dev` (installing only the 5 locked top-level runtime dependencies and their transitive dependencies, excluding dev tools such as `pytest`), eagerly validates that `.venv\pyvenv.cfg` resolves to an underlying CPython executable (`pythonw.exe` preferred, never a `.venv\Scripts\*` launcher shim) and `.venv\Lib\site-packages`, copies the verified 7 minimal `llama.cpp` DLLs into `llama\`, copies the 3 `Qwen3-ASR-1.7B` model files into `models\Qwen3-ASR-1.7B\` (skipping unchanged files unless `-ForceCopyModels` is passed), and asserts that deployed `config.json` contains zero rooted/absolute paths.
- `dist\voice-input` serves directly as the local installation: `scripts/build.ps1` and `scripts/deploy.ps1` stop any running `VoiceInput.exe` in the target directory by PID (allowing its Windows Job Object to terminate the child worker), preserve heavy deployed runtime directories (`models\`, `.venv\`, `llama\`, `logs\`), and carry over any saved `audio.input_device_id` during in-place rebuilds by default (with `-Clean` for a full wipe and `-PreserveConfig` to keep all local config/wordlist edits).
- Standalone `scripts/build.ps1` does not restart the app, standalone `scripts/deploy.ps1` starts or restarts `VoiceInput.exe` only when `-Start` or `-Restart` is passed, and `scripts/rebuild.ps1` runs read-only preflight validation before stopping, rebuilding, redeploying, and automatically restarting `VoiceInput.exe` detached with startup verification when an instance was previously running (or when `-Start` is specified).

## 7. Upstream Source Mapping (`CapsWriter-Offline`)

Port and strip unused dependencies from `C:\personal\repos\CapsWriter-Offline` (baseline commit `124aa3f`, MIT License, `Copyright (c) 2026 Haujet Zhao`), retaining upstream license and copyright notices:

- Inference core: `core/server/engines/qwen_asr_gguf/inference/encoder.py`, `core/server/engines/qwen_asr_gguf/inference/asr.py`, `core/server/engines/qwen_asr_gguf/inference/schema.py`, `core/server/engines/qwen_asr_gguf/asr_engine.py`, `core/server/engines/language.py`, and `core/server/engines/qwen_asr_gguf/inference/llama.py` (authoritative 4-argument b10621 `llama_sampler_init_penalties` ABI).
- Segment merging: `core/server/merger/text_merger.py` and `core/constants.py` (punctuation constants).
- Chinese formatting: `core/tools/chinese_itn/`, `core/tools/format_tools.py`, and `core/tools/zhconv/`.
- Hotwords and rules: `core/client/hotword/hot_phoneme.py`, `core/client/hotword/hot_rule.py`, `core/client/hotword/algo_phoneme.py`, `core/client/hotword/algo_calc.py`, `core/client/hotword/rag_fast.py`, and `core/client/hotword/rag_fast_batch.py`.
- Behavior references: `core/client/shortcut/`, `core/client/output/text_output.py`, and `core/client/audio/recorder.py`.

## 8. Acceptance & Benchmark Protocol

Exit the legacy `CapsWriter-Offline` client before running interactive acceptance tests so both tools do not simultaneously hook `VK_CAPITAL` and double-inject text.

1. **Hotkey & window compatibility**: initial CapsLock ON/OFF states, short-press toggle, long-press dictation with state restoration, rapid re-press within 50ms, missed KeyUp recovery, and RDP (`mstsc.exe` / `msrdc.exe`) fullscreen and focus switching.
2. **Per-app text injection**: mixed Chinese/English and newline typing in `github.exe`, `mstsc.exe`, `msrdc.exe`, `ms-teams.exe`, `firefox.exe`, and `Code.exe`; paste injection, lossless clipboard restoration, and safe handling on clipboard backup failure in `Weixin.exe` and `Notepad.exe`, plus forced trailing punctuation stripping in `Weixin.exe` (`trash_punc_apps` defaults to `["Weixin.exe"]`).
3. **Post-processing regression tests**: cover ITN, CJK-Latin spacing, uppercase acronyms, `zhconv`, phoneme hotwords and blacklists, `hot-rule.txt` regex rules, preservation of standalone single punctuation, and case-insensitive process-name matching (`WeiXin.exe` vs `Weixin.exe`).
4. **Audio & long utterances**: zero first-syllable loss on KeyDown, zero dropped chunk at the `0.3s` threshold, segment merging beyond `68s`, live WASAPI input device selection with System Default fallback, and automatic recovery across microphone hot-plug events.
5. **Lifecycle management**: single-instance rejection, tray hotword reload and input device switching, automatic worker crash recovery, and zero leftover worker processes after tray exit or force-killing the front-end.
6. **Reproducible equivalence & performance benchmark** (against `C:\apps\CapsWriter-Offline`):
   - **Fixed 16kHz PCM replay**: run the exact same short/medium/long PCM clips (for example 2s, 6s, and 70s) for at least 5 repetitions each after warmup on both systems, asserting identical text output and comparing worker latency from `FINAL` receipt to `RESULT` dispatch at P50/P95 (target: no regression beyond `+5%` or `+30ms`).
   - **Live dictation latency**: dictate at least 10 utterances on the same microphone and compare end-to-end KeyUp-to-first-char and KeyUp-to-last-char P50/P95 latency against the legacy install.
   - **System resources**: verify strictly 2 processes, zero open ports, and zero console windows, and compare 30-second idle CPU, WorkingSet, Private Commit, GPU Shared Memory, and thread counts.
