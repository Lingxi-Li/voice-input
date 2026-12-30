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
├── config.json             # Default unified runtime and post-processing config
├── config/
│   ├── hot.txt             # Active phoneme hotword baseline synced from local install
│   └── hot-rule.txt        # Active regex rule baseline synced from local install
├── docs/
│   ├── design.md           # Full architecture, IPC protocol, and acceptance spec
│   ├── baseline.md         # Local hardware, production config, and performance baseline
│   └── ipc-protocol.md     # Exact Named Pipe <BII wire protocol for the C# front-end
├── src/
│   └── VoiceInput/         # .NET 10 WinExe front-end (tray, hook, WASAPI, output, IPC)
├── worker/                 # Slim resident Python Qwen3-ASR Named Pipe worker
├── tests/                  # Python worker tests and .NET unit/integration tests
└── benchmarks/             # Reproducible 16 kHz PCM fixture generator and benchmark
```

## Build & Test

Sync the local Python `.venv` dependencies first with `uv`:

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

Run the full `.NET 10` suite including live worker, WASAPI, and Job Object integration tests (requires local `Qwen3-ASR-1.7B` weights configured in `config.json`, `llama/` DLLs, and `benchmarks/samples/short.pcm` generated via `uv run python benchmarks/generate_samples.py`):

```powershell
dotnet test VoiceInput.sln
```

## Documentation

- Architecture, protocol, and acceptance criteria: see [docs/design.md](docs/design.md).
- Named Pipe `<BII` wire protocol specification: see [docs/ipc-protocol.md](docs/ipc-protocol.md).
- Local environment and production baseline: see [docs/baseline.md](docs/baseline.md).
- Repository rules and reference paths: see [AGENTS.md](AGENTS.md).

## License & Attribution

Inference and Chinese text post-processing modules are ported from `CapsWriter-Offline` (MIT License, `Copyright (c) 2026 Haujet Zhao`).
All ported modules must retain the upstream MIT license and copyright notice.
