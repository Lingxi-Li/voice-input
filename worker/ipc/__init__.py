"""Windows Named Pipe IPC framing and transport for voice-input."""

from .protocol import (
    HEADER_SIZE,
    HEADER_STRUCT,
    MAX_FRAME_PAYLOAD_BYTES,
    ErrorCode,
    Frame,
    MsgType,
    ProtocolError,
    decode_json_payload,
    encode_frame,
    encode_json_payload,
    parse_header,
)
from .win32_pipe import (
    PipeClosedError,
    Win32NamedPipeClient,
    Win32NamedPipeServer,
    normalize_pipe_name,
)

__all__ = [
    "ErrorCode",
    "Frame",
    "HEADER_SIZE",
    "HEADER_STRUCT",
    "MAX_FRAME_PAYLOAD_BYTES",
    "MsgType",
    "PipeClosedError",
    "ProtocolError",
    "Win32NamedPipeClient",
    "Win32NamedPipeServer",
    "decode_json_payload",
    "encode_frame",
    "encode_json_payload",
    "normalize_pipe_name",
    "parse_header",
]
