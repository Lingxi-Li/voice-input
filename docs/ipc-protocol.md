# Local Named Pipe IPC Wire Protocol

This document specifies the exact binary Named Pipe protocol implemented by the Python ASR worker (`worker/ipc/protocol.py` and `worker/ipc/win32_pipe.py`) so the Stage 2 C# front-end can implement the matching counterpart.

## 1. Transport & Pipe Ownership

- **Owner**: The C# front-end creates the Named Pipe server before spawning the Python worker and passes a random per-launch pipe name via `--pipe <name>`.
- **Pipe path**: `\\.\pipe\<name>` (both bare `<name>` and full `\\.\pipe\<name>` are accepted by the worker CLI).
- **Direction & mode**: Full-duplex byte stream (`PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED`, `PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS`), single instance (`nMaxInstances = 1`).
- **Security**: Reject all remote clients (`PIPE_REJECT_REMOTE_CLIENTS`) and attach a protected DACL granting `GENERIC_ALL` exclusively to the current Windows user SID (`D:P(A;;GA;;;<USER_SID>)`) with `bInheritHandle = false`.
- **Standard stream isolation**: Protocol frames are never written to `stdout` or `stderr`; the C# front-end must asynchronously drain child `stdout` and `stderr` to prevent pipe buffer deadlocks.
- **Full-duplex I/O**: Both endpoints must open the pipe with `FILE_FLAG_OVERLAPPED` (`PipeOptions.Asynchronous` in .NET) so concurrent reads and writes never block each other.

## 2. Launching the Worker (Option B)

The C# front-end launches the underlying CPython executable directly (not `.venv\Scripts\python.exe`) with the application root and `.venv\Lib\site-packages` on `PYTHONPATH`:

```text
<cpython_exe> -m worker --pipe <random-pipe-name> --config <path-to-config.json>
```

## 3. Binary Frame Layout

Every message is a single length-prefixed frame using a 9-byte packed little-endian header (`<BII`) followed immediately by `Length` payload bytes.

```text
┌──────────────┬────────────────────────┬────────────────────────┬───────────────────────┐
│ Type (1B)    │ TaskId (4B, uint32 LE) │ Length (4B, uint32 LE) │ Payload (Length bytes)│
└──────────────┴────────────────────────┴────────────────────────┴───────────────────────┘
```

- **Maximum payload size**: `8,388,608` bytes (`8 MiB`); any frame with `Length > 8,388,608` is rejected with `PROTOCOL_ERROR`.
- **Full I/O loops**: Readers must loop until all 9 header bytes and all `Length` payload bytes are received; writers must serialize outbound frames and loop until all bytes are written.
- **TaskId convention**: Session-scoped control messages (`READY`, `SHUTDOWN`, unsolicited `ERROR`) use `TaskId = 0`; dictation task messages (`AUDIO_CHUNK`, `FINAL`, `CANCEL`, `RESULT`, task-scoped `ERROR`) must use a monotonically increasing non-zero `uint32` (`>= 1`).

## 4. Message Types

| Direction | Name | Type ID | TaskId | Payload |
|---|---|---:|---|---|
| C# → Worker | `AUDIO_CHUNK` | `0x01` | `>= 1` | Raw 16 kHz mono little-endian `float32` PCM bytes (`Length % 4 == 0`) |
| C# → Worker | `FINAL` | `0x02` | `>= 1` | Empty (`Length = 0`) |
| C# → Worker | `CANCEL` | `0x03` | `>= 1` | Empty (`Length = 0`) |
| C# → Worker | `RELOAD_HOTWORDS` | `0x04` | `0` or request ID | Empty (`Length = 0`) |
| C# → Worker | `SHUTDOWN` | `0x05` | `0` | Empty (`Length = 0`) |
| Worker → C# | `READY` | `0x81` | `0` or echoed reload ID | UTF-8 JSON object |
| Worker → C# | `RESULT` | `0x82` | Echoed task ID | UTF-8 JSON object |
| Worker → C# | `ERROR` | `0x83` | `0` or echoed task ID | UTF-8 JSON object |

## 5. JSON Payload Schemas

### `READY` (`0x81`)

Emitted once after model loading and full pipeline warmup complete (`status: "ready"`), and again after a successful `RELOAD_HOTWORDS` (`status: "reloaded"`).

Startup payload:

```json
{
  "status": "ready",
  "load_ms": 8420.5,
  "warmup_ms": 612.3,
  "hotword_count": 29,
  "rule_count": 18
}
```

Reload acknowledgement payload:

```json
{
  "status": "reloaded",
  "hotword_count": 29,
  "rule_count": 18,
  "reload_ms": 14.2
}
```

### `RESULT` (`0x82`)

Emitted once per non-cancelled `TaskId` after `FINAL` is processed.

```json
{
  "text_normal": "This is a longer example sentence with more than eight words.",
  "text_stripped": "This is a longer example sentence with more than eight words",
  "audio_duration_sec": 3.2,
  "asr_ms": 482.1,
  "postprocess_ms": 2.4,
  "final_latency_ms": 485.0
}
```

- `text_normal`: Trailing single punctuation stripped only when semantic unit count `<= trash_punc_thresh` (8), then `hot-rule.txt` applied.
- `text_stripped`: Trailing single punctuation unconditionally stripped (preserving standalone single punctuation), then `hot-rule.txt` applied.
- `audio_duration_sec`: Total PCM audio duration received for `TaskId` in seconds.
- `asr_ms`: Cumulative ASR inference time across all decoded segments of `TaskId` in milliseconds.
- `postprocess_ms`: Final post-processing elapsed time in milliseconds.
- `final_latency_ms`: Elapsed milliseconds from worker `FINAL` frame receipt to `RESULT` frame dispatch.

### `ERROR` (`0x83`)

Emitted on protocol, audio, reload, startup, or inference failure; error messages never contain dictated text.

```json
{
  "code": "INVALID_AUDIO",
  "message": "PCM payload length must be a multiple of 4 bytes (float32)"
}
```

Defined `code` values:

- `PROTOCOL_ERROR`: Unknown message type, oversized frame, non-empty payload on an empty-payload frame, or `TaskId == 0` on a task-scoped frame.
- `INVALID_AUDIO`: `AUDIO_CHUNK` byte length is not a multiple of 4 (`float32`).
- `INFERENCE_ERROR`: Exception raised during ASR decoding or post-processing for `TaskId`.
- `RELOAD_ERROR`: Failed to read or parse `hot.txt` or `hot-rule.txt`.
- `STARTUP_ERROR`: Failed to initialize models or complete startup warmup.
- `QUEUE_OVERFLOW`: Bounded worker inference queue reached capacity.

## 6. Lifecycle & Cancellation Semantics

1. C# creates the Named Pipe server, launches the worker, and waits for client connection plus the initial `READY` (`status: "ready"`) frame.
2. For each hold-to-dictate session, C# assigns a fresh non-zero `TaskId`, streams `AUDIO_CHUNK` frames every 100–200 ms, and terminates with either `FINAL` (normal completion) or `CANCEL` (short press `< 0.3s` or aborted capture).
3. On `CANCEL`, the worker discards any buffered audio and skips queued unstarted segments for that `TaskId`, emitting no `RESULT` frame; C# also discards any stale in-flight `RESULT` whose `TaskId` is no longer active.
4. On tray Exit, C# sends `SHUTDOWN` and waits 2–3 seconds for graceful ONNX/Vulkan teardown and process exit before falling back to process termination (with a Windows Job Object guaranteeing cleanup if C# crashes).
