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
├── AGENTS.md           # Repository conventions and agent instructions
├── README.md           # Project overview
├── config/
│   ├── hot.txt         # Active phoneme hotword baseline synced from local install
│   └── hot-rule.txt    # Active regex rule baseline synced from local install
└── docs/
    ├── design.md       # Full architecture, IPC protocol, and acceptance spec
    └── baseline.md     # Local hardware, production config, and performance baseline
```

## Documentation

- Architecture, protocol, and acceptance criteria: see [docs/design.md](docs/design.md).
- Local environment and production baseline: see [docs/baseline.md](docs/baseline.md).
- Repository rules and reference paths: see [AGENTS.md](AGENTS.md).

## License & Attribution

Inference and Chinese text post-processing modules are ported from `CapsWriter-Offline` (MIT License, `Copyright (c) 2026 Haujet Zhao`).
All ported modules must retain the upstream MIT license and copyright notice.
