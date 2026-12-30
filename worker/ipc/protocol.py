"""Binary <BII Named Pipe wire protocol definitions and helpers."""

from __future__ import annotations

import json
import struct
from dataclasses import dataclass
from enum import IntEnum, StrEnum
from typing import Any, Callable

# Packed little-endian frame header: 1-byte Type, 4-byte unsigned TaskId, 4-byte unsigned Length.
HEADER_STRUCT = struct.Struct("<BII")
HEADER_SIZE = HEADER_STRUCT.size  # 9 bytes

# Strict upper bound on any single frame payload (8 MiB).
MAX_FRAME_PAYLOAD_BYTES = 8 * 1024 * 1024


class MsgType(IntEnum):
    """Named Pipe message type identifiers."""

    # C# Front-End -> Python Worker
    AUDIO_CHUNK = 0x01
    FINAL = 0x02
    CANCEL = 0x03
    RELOAD_HOTWORDS = 0x04
    SHUTDOWN = 0x05

    # Python Worker -> C# Front-End
    READY = 0x81
    RESULT = 0x82
    ERROR = 0x83


class ErrorCode(StrEnum):
    """Structured error codes returned in ERROR frames."""

    PROTOCOL_ERROR = "PROTOCOL_ERROR"
    INVALID_AUDIO = "INVALID_AUDIO"
    INFERENCE_ERROR = "INFERENCE_ERROR"
    RELOAD_ERROR = "RELOAD_ERROR"
    STARTUP_ERROR = "STARTUP_ERROR"
    QUEUE_OVERFLOW = "QUEUE_OVERFLOW"


class ProtocolError(ValueError):
    """Raised when an incoming or outgoing IPC frame violates wire constraints."""

    def __init__(self, code: ErrorCode, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


@dataclass(frozen=True)
class Frame:
    """A single binary IPC frame."""

    msg_type: MsgType
    task_id: int = 0
    payload: bytes = b""

    def encode(self) -> bytes:
        return encode_frame(self.msg_type, self.task_id, self.payload)


def encode_frame(msg_type: MsgType, task_id: int = 0, payload: bytes = b"") -> bytes:
    """Serialize a message into packed <BII header + payload bytes."""
    if not (0 <= task_id <= 0xFFFFFFFF):
        raise ProtocolError(ErrorCode.PROTOCOL_ERROR, f"task_id out of uint32 range: {task_id}")
    if len(payload) > MAX_FRAME_PAYLOAD_BYTES:
        raise ProtocolError(
            ErrorCode.PROTOCOL_ERROR,
            f"Frame payload size {len(payload)} exceeds max {MAX_FRAME_PAYLOAD_BYTES}",
        )
    header = HEADER_STRUCT.pack(int(msg_type), task_id, len(payload))
    return header + payload


def parse_header(header_bytes: bytes) -> tuple[MsgType, int, int]:
    """Parse and validate a 9-byte <BII header."""
    if len(header_bytes) != HEADER_SIZE:
        raise ProtocolError(
            ErrorCode.PROTOCOL_ERROR,
            f"Incomplete frame header: expected {HEADER_SIZE} bytes, got {len(header_bytes)}",
        )
    raw_type, task_id, length = HEADER_STRUCT.unpack(header_bytes)
    if length > MAX_FRAME_PAYLOAD_BYTES:
        raise ProtocolError(
            ErrorCode.PROTOCOL_ERROR,
            f"Frame payload length {length} exceeds max {MAX_FRAME_PAYLOAD_BYTES}",
        )
    try:
        msg_type = MsgType(raw_type)
    except ValueError as exc:
        raise ProtocolError(
            ErrorCode.PROTOCOL_ERROR,
            f"Unknown message type: 0x{raw_type:02X}",
        ) from exc
    return msg_type, task_id, length


def read_frame(read_exact_fn: Callable[[int], bytes]) -> Frame:
    """Read and validate one complete frame using a full-read callback."""
    header = read_exact_fn(HEADER_SIZE)
    msg_type, task_id, length = parse_header(header)
    payload = read_exact_fn(length) if length > 0 else b""
    return Frame(msg_type=msg_type, task_id=task_id, payload=payload)


def encode_json_payload(data: dict[str, Any]) -> bytes:
    """Encode a control/result dictionary as compact UTF-8 JSON bytes."""
    return json.dumps(data, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


def decode_json_payload(payload: bytes) -> dict[str, Any]:
    """Decode UTF-8 JSON payload bytes into a dictionary."""
    try:
        obj = json.loads(payload.decode("utf-8"))
    except Exception as exc:
        raise ProtocolError(ErrorCode.PROTOCOL_ERROR, f"Invalid JSON payload: {exc}") from exc
    if not isinstance(obj, dict):
        raise ProtocolError(ErrorCode.PROTOCOL_ERROR, "JSON payload must be an object")
    return obj
