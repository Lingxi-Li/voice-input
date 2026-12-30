"""Unit tests for binary <BII Named Pipe framing and protocol validation."""

from __future__ import annotations

import struct

import pytest

from worker.ipc import (
    HEADER_SIZE,
    MAX_FRAME_PAYLOAD_BYTES,
    ErrorCode,
    Frame,
    MsgType,
    ProtocolError,
    decode_json_payload,
    encode_frame,
    encode_json_payload,
    normalize_pipe_name,
    parse_header,
)
from worker.ipc.protocol import read_frame


def test_header_binary_layout_and_roundtrip() -> None:
    payload = b"\x01\x02\x03\x04\x05"
    wire = encode_frame(MsgType.AUDIO_CHUNK, task_id=42, payload=payload)
    assert len(wire) == HEADER_SIZE + len(payload)

    raw_type, raw_task_id, raw_len = struct.unpack("<BII", wire[:HEADER_SIZE])
    assert raw_type == int(MsgType.AUDIO_CHUNK)
    assert raw_task_id == 42
    assert raw_len == len(payload)

    # Simulate partial 1-byte reads.
    cursor = 0

    def read_exact_slow(n: int) -> bytes:
        nonlocal cursor
        out = bytearray()
        for _ in range(n):
            out.append(wire[cursor])
            cursor += 1
        return bytes(out)

    parsed = read_frame(read_exact_slow)
    assert parsed == Frame(msg_type=MsgType.AUDIO_CHUNK, task_id=42, payload=payload)


def test_all_message_types_encode_and_parse() -> None:
    for msg_type in MsgType:
        wire = encode_frame(msg_type, task_id=7, payload=b"")
        parsed_type, task_id, length = parse_header(wire)
        assert parsed_type is msg_type
        assert task_id == 7
        assert length == 0


def test_max_frame_size_enforced() -> None:
    # Exact boundary header parses cleanly.
    boundary_hdr = struct.pack("<BII", int(MsgType.AUDIO_CHUNK), 1, MAX_FRAME_PAYLOAD_BYTES)
    msg_type, task_id, length = parse_header(boundary_hdr)
    assert (msg_type, task_id, length) == (MsgType.AUDIO_CHUNK, 1, MAX_FRAME_PAYLOAD_BYTES)

    # Exceeding boundary fails on both parse and encode.
    oversized_hdr = struct.pack("<BII", int(MsgType.AUDIO_CHUNK), 1, MAX_FRAME_PAYLOAD_BYTES + 1)
    with pytest.raises(ProtocolError) as exc_info:
        parse_header(oversized_hdr)
    assert exc_info.value.code is ErrorCode.PROTOCOL_ERROR

    with pytest.raises(ProtocolError) as exc_info2:
        encode_frame(MsgType.AUDIO_CHUNK, 1, b"\x00" * (MAX_FRAME_PAYLOAD_BYTES + 1))
    assert exc_info2.value.code is ErrorCode.PROTOCOL_ERROR


def test_unknown_msg_type_and_bad_json_rejected() -> None:
    bad_hdr = struct.pack("<BII", 0xFE, 1, 0)
    with pytest.raises(ProtocolError) as exc_info:
        parse_header(bad_hdr)
    assert exc_info.value.code is ErrorCode.PROTOCOL_ERROR

    obj = {"status": "ready", "load_ms": 123.4}
    assert decode_json_payload(encode_json_payload(obj)) == obj

    with pytest.raises(ProtocolError):
        decode_json_payload(b"[1, 2, 3]")

    with pytest.raises(ProtocolError):
        decode_json_payload(b"\xff\xfe")


def test_normalize_pipe_name() -> None:
    assert normalize_pipe_name("voice-input-test") == r"\\.\pipe\voice-input-test"
    assert normalize_pipe_name(r"\\.\pipe\voice-input-test") == r"\\.\pipe\voice-input-test"
    with pytest.raises(ValueError):
        normalize_pipe_name("")
    with pytest.raises(ValueError):
        normalize_pipe_name(r"bad\name")
