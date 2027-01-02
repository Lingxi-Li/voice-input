# voice-input

A minimal, low-latency, offline local voice input tool for Windows.
This project extracts only the pure local dictation workflow from `CapsWriter-Offline`, removing the network server, file transcription, LLM post-processing, file hot-reloading, and unused models.

## Key Features

- Strict two-process architecture: a C# (.NET 10 WinExe) front-end and a slim resident Python worker with no console window, no listening port, and a single system tray icon.
- Low-latency dictation: `Qwen3-ASR-1.7B` stays resident in memory with startup warmup, paired with event-driven always-on WASAPI audio capture.
- Full Chinese/English post-processing: preserves ITN number conversion, CJK-Latin spacing, Simplified Chinese normalization, phoneme-based hotword matching, regex rules, and per-app trailing punctuation stripping and clipboard paste fallback.
- Local `uv` deployment: packages without bundling a Python runtime and without PyInstaller.

## Repository Layout

```text
voice-input/
├── AGENTS.md               # Repository conventions and agent instructions
├── LICENSE                 # MIT license with upstream copyright attribution
├── THIRD_PARTY_NOTICES.md  # Full MIT license texts for ported upstream components
├── README.md               # Project overview
├── VoiceInput.sln          # .NET 10 solution for the C# front-end and tests
├── pyproject.toml          # uv project with 5 top-level runtime dependencies
├── uv.lock                 # Locked Python 3.14 dependency graph
├── config.json             # Default portable runtime and post-processing config (zero absolute paths)
├── config/
│   ├── hot.txt             # Minimal phoneme hotword baseline (3 custom entries, no upstream examples)
│   └── hot-rule.txt        # Minimal regex rule baseline (5 universal cleanup and spacing rules)
├── docs/
│   ├── design.md           # Full architecture, IPC protocol, and acceptance spec
│   ├── baseline.md         # Local hardware, production config, and performance baseline
│   ├── ipc-protocol.md     # Exact Named Pipe <BII wire protocol for the C# front-end
│   └── acceptance.md       # Stage 3 Option B packaging, compatibility, and benchmark report
├── scripts/
│   ├── build.ps1           # Compressed single-file self-contained .NET 10 win-x64 + worker bundle script
│   ├── deploy.ps1          # Local uv --no-dev sync, CPython validation, 7-DLL llama & model copy
│   └── rebuild.ps1         # In-place dist\voice-input stop, rebuild, deploy, and auto-restart script
├── src/
│   └── VoiceInput/         # .NET 10 WinExe front-end (tray, hook, WASAPI, output, IPC)
├── worker/                 # Slim resident Python Qwen3-ASR Named Pipe worker
├── tests/                  # Python worker tests and .NET unit/integration tests
└── benchmarks/             # Reproducible 16 kHz PCM fixture generator and benchmark
```

## Option B Build & Local Deployment

`dist\voice-input` is designed to be used directly as the portable, self-contained local installation.
Build the single-file compressed self-contained `.NET 10` (`win-x64`, `PublishSingleFile=true`, `EnableCompressionInSingleFile=true`, `en-US` satellite resources only) front-end and stage the Python worker bundle into `dist\voice-input` (without bundling a Python runtime and without PyInstaller):

```powershell
pwsh -File scripts\build.ps1
```

When rebuilding in-place into an existing `dist\voice-input`, `scripts\build.ps1` automatically stops any running `VoiceInput.exe` from that directory by PID, removes stale root-level build artifacts, preserves heavy runtime directories (`models\`, `.venv\`, `llama\`, `logs\`), and carries over any existing non-empty `audio.input_device_id` from `dist\voice-input\config.json` by default.
Pass `-Clean` to wipe the entire output directory for a fresh bundle, or `-PreserveConfig` to retain customized `config.json`, `config\hot.txt`, and `config\hot-rule.txt` files during an in-place rebuild.

Deploy locally using `uv` (`uv sync --frozen --no-dev`) to install only the 5 locked top-level runtime dependencies (16 packages total including transitive dependencies, excluding `pytest`), eagerly validate that `.venv\pyvenv.cfg` resolves to an underlying CPython `pythonw.exe` interpreter, copy the verified 7 minimal `llama.cpp` DLLs into `dist\voice-input\llama\`, copy the 3 `Qwen3-ASR-1.7B` model files into `dist\voice-input\models\Qwen3-ASR-1.7B\` (skipping unchanged files unless `-ForceCopyModels` is set), and verify that deployed `config.json` contains zero absolute paths:

```powershell
pwsh -File scripts\deploy.ps1
```

The staged `deploy.ps1` copy inside `dist\voice-input\deploy.ps1` can also be invoked directly from an extracted release folder.
Optional parameters support overriding the target directory (`-DeployDir`), `llama.cpp` DLL source directory (`-LlamaSourceDir`), read-only model source directory (`-ModelSourceDir`), forcing model re-copy (`-ForceCopyModels`), explicitly overriding `model.dir` (`-ModelDir`), creating or updating `voice-input.lnk` in the user Startup folder (`-CreateStartupShortcut`) without touching existing `capswriter_*.lnk` shortcuts, and launching or restarting the app with `READY` verification (`-Start`, `-Restart`).

For day-to-day updates to the local `dist\voice-input` installation, run the one-step rebuild helper:

```powershell
pwsh -File scripts\rebuild.ps1
```

`scripts\rebuild.ps1` records whether `dist\voice-input\VoiceInput.exe` was running, stops it cleanly by PID (letting its Windows Job Object terminate the child worker), runs `scripts\build.ps1` and `scripts\deploy.ps1` in-place while preserving `models\`, `.venv\`, `llama\`, `logs\`, and any saved `audio.input_device_id` in `config.json`, and restarts `dist\voice-input\VoiceInput.exe` cleanly detached with startup `READY` verification if it was previously running (pass `-Start` to launch even when previously stopped, `-NoRestart` to keep it stopped, or `-PreserveConfig` to retain all local edits in `config.json` and `config\hot*.txt`).

Exit any running legacy `CapsWriter-Offline` client before launching `VoiceInput.exe`, and disable or remove legacy `capswriter_client.lnk` and `capswriter_server.lnk` Startup shortcuts before enabling `-CreateStartupShortcut` so both tools do not autostart and collide on `VK_CAPITAL` after the next login.
Launch the deployed two-process app with no console window:

```powershell
Start-Process dist\voice-input\VoiceInput.exe -WorkingDirectory dist\voice-input
```

## Tray & Configuration

- Hold `CapsLock` (`>= 0.3s`) to dictate and release to inject text; short presses (`< 0.3s`) toggle CapsLock normally without triggering dictation.
- Use the single system tray menu to inspect worker status (`Starting`, `Ready`, `Recording`, `Processing`, `Stopped`, `Error`), choose the WASAPI microphone from the dynamic `Input Device` submenu (defaulting to `System Default`, switching live without restarting the worker, falling back to `System Default` if a pinned device is unavailable, and switching back automatically when it reconnects), reload `config/hot.txt` and `config/hot-rule.txt` without restarting the model, open the configuration folder, or exit cleanly (sending `SHUTDOWN` with a Windows Job Object fallback guaranteeing zero orphan worker processes).
- Committed `config.json` contains zero absolute paths (`model.dir = "models/Qwen3-ASR-1.7B"`, `runtime.llama_bin_dir = "llama"`, `audio.input_device_id = ""` for System Default, and empty `runtime.python_executable` / `runtime.python_site_packages` auto-resolved dynamically at startup from `<app_root>\.venv\pyvenv.cfg`).
- Default wordlists strip upstream `HaujetZhao/CapsWriter-Offline` example and author entries, keeping only the 3 custom hotwords (`Kusto`, `子会话`, `主会话`) in `config/hot.txt` and the 5 universal ASR marker cleanup and CJK-numeral spacing rules in `config/hot-rule.txt`.
- Adjust model paths, `hold_threshold_sec`, `audio.input_device_id`, post-processing options, `paste_apps`, `trash_punc_apps`, and `logging.level` (default `INFO`, never logging dictated text) in `config.json`.

## Development & Test

Sync the local Python `.venv` dependencies (including `pytest`) with `uv`:

```powershell
uv sync --frozen
```

Run the Python worker unit and IPC tests:

```powershell
uv run pytest
```

Build the `.NET 10` C# front-end and run portable unit tests (no local model weights or PCM fixtures required):

```powershell
dotnet build VoiceInput.sln
dotnet test VoiceInput.sln --filter "Category!=Live"
```

Run the full `.NET 10` suite including live worker, WASAPI, and Job Object integration tests (requires deployed `Qwen3-ASR-1.7B` weights and `llama/` DLLs in `models/` or `dist\voice-input\`, plus `benchmarks/samples/short.pcm` generated via `uv run python benchmarks/generate_samples.py`):

```powershell
dotnet test VoiceInput.sln
```

## Documentation

- Architecture, protocol, and acceptance criteria: see [docs/design.md](docs/design.md).
- Named Pipe `<BII` wire protocol specification: see [docs/ipc-protocol.md](docs/ipc-protocol.md).
- Local environment and production baseline: see [docs/baseline.md](docs/baseline.md).
- Stage 3 E2E acceptance and benchmark results: see [docs/acceptance.md](docs/acceptance.md).
- Repository rules and reference paths: see [AGENTS.md](AGENTS.md).

## License & Attribution

Inference and Chinese text post-processing modules are ported from `CapsWriter-Offline` (MIT License, `Copyright (c) 2026 Haujet Zhao`).
All ported modules must retain the upstream MIT license and copyright notice.
