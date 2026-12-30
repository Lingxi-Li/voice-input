"""Unit tests for the worker-owned streaming long-audio segmenter."""

from __future__ import annotations

import numpy as np
import pytest

from worker.constants import AudioFormat
from worker.segmenter import AudioSegmenter


def _pcm_seconds(seconds: float, start_sample: int = 0) -> bytes:
    """Create deterministic float32 PCM where each sample stores its sample index."""
    n = int(round(seconds * AudioFormat.SAMPLE_RATE))
    arr = np.arange(start_sample, start_sample + n, dtype=np.float32)
    return arr.tobytes()


def test_short_audio_under_68s_emits_only_on_finalize() -> None:
    seg = AudioSegmenter(seg_duration_sec=60.0, seg_overlap_sec=4.0)
    assert seg.append(1, _pcm_seconds(20.0, 0)) == []
    assert seg.append(1, _pcm_seconds(47.5, 20 * 16000)) == []  # 67.5s < 68s

    final_seg, total_dur = seg.finalize(1)
    assert final_seg.is_final is True
    assert final_seg.task_id == 1
    assert final_seg.offset_sec == 0.0
    assert abs(total_dur - 67.5) < 1e-6
    assert len(final_seg.data) == AudioFormat.seconds_to_bytes(67.5)
    assert seg.buffered_bytes == 0


def test_exact_68s_triggers_64s_window_and_leaves_8s_tail() -> None:
    seg = AudioSegmenter(seg_duration_sec=60.0, seg_overlap_sec=4.0)
    # Stream in 1-second chunks up to 68s.
    emitted = []
    for sec in range(68):
        emitted.extend(seg.append(2, _pcm_seconds(1.0, sec * 16000)))

    assert len(emitted) == 1
    first = emitted[0]
    assert first.is_final is False
    assert first.offset_sec == 0.0
    assert first.overlap_sec == 4.0
    assert len(first.data) == AudioFormat.seconds_to_bytes(64.0)

    # Verify remaining tail is exactly 8.0s starting at 60.0s (4s overlap with first segment).
    final_seg, total_dur = seg.finalize(2)
    assert final_seg.is_final is True
    assert final_seg.offset_sec == 60.0
    assert abs(total_dur - 68.0) < 1e-6
    assert len(final_seg.data) == AudioFormat.seconds_to_bytes(8.0)

    first_samples = np.frombuffer(first.data, dtype=np.float32)
    tail_samples = np.frombuffer(final_seg.data, dtype=np.float32)
    # Last 4s of first segment must match first 4s of tail segment bit-for-bit.
    overlap_samples = 4 * AudioFormat.SAMPLE_RATE
    assert np.array_equal(first_samples[-overlap_samples:], tail_samples[:overlap_samples])


def test_multi_segment_140s_overlap_and_tail_guarantee() -> None:
    seg = AudioSegmenter(seg_duration_sec=60.0, seg_overlap_sec=4.0)
    emitted = seg.append(3, _pcm_seconds(140.0, 0))
    # 140s >= 68s -> emit [0, 64), buffer becomes [60, 140) (80s >= 68s) -> emit [60, 124), buffer becomes [120, 140) (20s < 68s).
    assert len(emitted) == 2
    assert [s.offset_sec for s in emitted] == [0.0, 60.0]
    assert all(len(s.data) == AudioFormat.seconds_to_bytes(64.0) for s in emitted)

    final_seg, total_dur = seg.finalize(3)
    assert final_seg.is_final is True
    assert final_seg.offset_sec == 120.0
    assert len(final_seg.data) == AudioFormat.seconds_to_bytes(20.0)
    assert abs(total_dur - 140.0) < 1e-6

    # Check exact 4s overlaps between seg0->seg1 and seg1->final.
    s0 = np.frombuffer(emitted[0].data, dtype=np.float32)
    s1 = np.frombuffer(emitted[1].data, dtype=np.float32)
    s2 = np.frombuffer(final_seg.data, dtype=np.float32)
    ov = 4 * AudioFormat.SAMPLE_RATE
    assert np.array_equal(s0[-ov:], s1[:ov])
    assert np.array_equal(s1[-ov:], s2[:ov])


def test_cancel_discards_buffered_audio_and_resets_state() -> None:
    seg = AudioSegmenter(seg_duration_sec=60.0, seg_overlap_sec=4.0)
    seg.append(10, _pcm_seconds(12.0, 0))
    assert seg.buffered_bytes == AudioFormat.seconds_to_bytes(12.0)

    # Cancelling a different task_id leaves active task intact.
    assert seg.cancel(99) is False
    assert seg.buffered_bytes == AudioFormat.seconds_to_bytes(12.0)

    assert seg.cancel(10) is True
    assert seg.buffered_bytes == 0
    assert seg.active_task_id is None
    assert seg.total_duration_sec == 0.0

    # Subsequent task starts clean at offset 0.
    seg.append(11, _pcm_seconds(3.0, 0))
    final_seg, total_dur = seg.finalize(11)
    assert final_seg.offset_sec == 0.0
    assert abs(total_dur - 3.0) < 1e-6


def test_invalid_pcm_alignment_rejected() -> None:
    seg = AudioSegmenter()
    with pytest.raises(ValueError, match="multiple of 4"):
        seg.append(1, b"\x00\x01\x02")


def test_fractional_seconds_stay_sample_aligned_and_tiny_duration_rejected() -> None:
    assert AudioFormat.seconds_to_bytes(1.0001) % AudioFormat.BYTES_PER_SAMPLE == 0
    with pytest.raises(ValueError, match="too small"):
        AudioSegmenter(seg_duration_sec=1e-6, seg_overlap_sec=0.0)


def test_segmenter_rejects_mismatched_active_task() -> None:
    seg = AudioSegmenter()
    seg.append(1, _pcm_seconds(2.0, 0))
    with pytest.raises(ValueError, match="still active"):
        seg.finalize(99)
    with pytest.raises(ValueError, match="still active"):
        seg.append(2, _pcm_seconds(1.0, 0))
    # Original task buffer remains intact.
    assert seg.buffered_bytes == AudioFormat.seconds_to_bytes(2.0)
