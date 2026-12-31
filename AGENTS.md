# voice-input Development Guide

## Language & Style

- Write all repository code, comments, documentation, configuration comments, and commit messages in English.
- Keep the implementation minimal and focused strictly on local voice dictation without adding unrequested features.

## Non-Negotiable Constraints

- Pure local dictation only: exclude WebSocket servers, network ports, file transcription, forced aligners, LLM polishing, Toast UI, audio archiving, diary writing, UDP broadcast/control, auto-enter rules, mouse `X2` shortcuts, and `watchdog` auto hot-reloading.
- Low latency first: keep `Qwen3-ASR-1.7B` resident in memory with full warmup before signaling ready, and never sacrifice responsiveness or first-syllable capture for idle resource numbers.
- No coupling to external key remappers: use standard Win32 `WH_KEYBOARD_LL` on logical `VK_CAPITAL` and prevent self-capture primarily with our own `dwExtraInfo` tag paired with a brief generation-scoped `LLKHF_INJECTED` pair filter strictly around our own restore `SendInput` (so RDP clients such as `mstsc.exe`/`msrdc.exe` that overwrite `dwExtraInfo` on re-injection do not trigger self-capture), without broadly blocking injected events or special-casing third-party tools.
- Full tray lifecycle ownership: launching the tray starts the worker, and exiting the tray gracefully shuts down and guarantees termination of the worker process (backed by a Windows Job Object to prevent orphan processes).
- Option B packaging: do not bundle a Python runtime and do not use PyInstaller; manage Python dependencies locally with `uv`, and launch the underlying CPython executable directly from C# to preserve a strict two-process model.
- Privacy by default: set the default log level to `INFO` and never write dictated text to logs.
- Protect the running production install: never modify or delete models or DLLs inside `C:\apps\CapsWriter-Offline`, and exit the legacy client before interactive acceptance testing to avoid duplicate `VK_CAPITAL` capture and double text injection.
- Preserve upstream attribution: retain the upstream MIT license and copyright notice (`Copyright (c) 2026 Haujet Zhao`) when porting code from `CapsWriter-Offline`.

## Reference Locations

- Technical design specification: `docs/design.md`.
- Local environment, usage profile, and baseline metrics: `docs/baseline.md`.
- Active hotword and regex rule baselines: `config/hot.txt` and `config/hot-rule.txt`.
- Upstream reference source repository: `C:\personal\repos\CapsWriter-Offline` (baseline commit `124aa3f`).
- Running production install with local model weights and `llama.cpp` binaries: `C:\apps\CapsWriter-Offline` (read-only reference).
