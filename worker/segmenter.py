"""Worker-owned streaming long-audio segmenter for 16 kHz mono float32 PCM."""

from __future__ import annotations

from dataclasses import dataclass

from .constants import AudioFormat


@dataclass(frozen=True)
class AudioSegment:
    """A single PCM segment ready for ASR decoding."""

    task_id: int
    data: bytes
    offset_sec: float
    overlap_sec: float
    is_final: bool


class AudioSegmenter:
    """Buffers PCM chunks per task and emits overlapping segments for long utterances.

    With default parameters (seg_duration=60s, seg_overlap=4s):
    - Trigger threshold: 68s (seg_duration + 2 * seg_overlap)
    - Emitted segment window: leading 64s (seg_duration + seg_overlap)
    - Buffer advance (stride): 60s (seg_duration)
    This guarantees the remaining tail after any intermediate cut is at least 8s
    while staying well below the 80s Qwen3-ASR chunk_size truncation limit.
    """

    def __init__(self, seg_duration_sec: float = 60.0, seg_overlap_sec: float = 4.0) -> None:
        if seg_duration_sec <= 0:
            raise ValueError("seg_duration_sec must be positive")
        if seg_overlap_sec < 0:
            raise ValueError("seg_overlap_sec must be non-negative")

        self.seg_duration_sec = seg_duration_sec
        self.seg_overlap_sec = seg_overlap_sec
        self._trigger_bytes = AudioFormat.seconds_to_bytes(seg_duration_sec + 2.0 * seg_overlap_sec)
        self._window_bytes = AudioFormat.seconds_to_bytes(seg_duration_sec + seg_overlap_sec)
        self._stride_bytes = AudioFormat.seconds_to_bytes(seg_duration_sec)
        if self._stride_bytes <= 0 or self._window_bytes <= 0:
            raise ValueError("Segmentation duration is too small to span at least one 16 kHz sample")

        self._task_id: int | None = None
        self._buf = bytearray()
        self._offset_sec: float = 0.0
        self._total_bytes: int = 0

    @property
    def active_task_id(self) -> int | None:
        return self._task_id

    @property
    def buffered_bytes(self) -> int:
        return len(self._buf)

    @property
    def total_duration_sec(self) -> float:
        return AudioFormat.bytes_to_seconds(self._total_bytes)

    def _ensure_task(self, task_id: int) -> None:
        if self._task_id is None:
            self._task_id = task_id
        elif self._task_id != task_id:
            raise ValueError(
                f"Cannot append audio for task {task_id} while task {self._task_id} is still active"
            )

    def append(self, task_id: int, pcm_bytes: bytes) -> list[AudioSegment]:
        """Append raw float32 PCM bytes and return any intermediate segments triggered."""
        if len(pcm_bytes) % AudioFormat.BYTES_PER_SAMPLE != 0:
            raise ValueError(
                f"PCM payload length ({len(pcm_bytes)}) is not a multiple of {AudioFormat.BYTES_PER_SAMPLE} bytes"
            )

        self._ensure_task(task_id)
        if pcm_bytes:
            self._buf.extend(pcm_bytes)
            self._total_bytes += len(pcm_bytes)

        emitted: list[AudioSegment] = []
        while len(self._buf) >= self._trigger_bytes:
            segment_data = bytes(self._buf[: self._window_bytes])
            del self._buf[: self._stride_bytes]
            emitted.append(
                AudioSegment(
                    task_id=task_id,
                    data=segment_data,
                    offset_sec=self._offset_sec,
                    overlap_sec=self.seg_overlap_sec,
                    is_final=False,
                )
            )
            self._offset_sec += self.seg_duration_sec
        return emitted

    def finalize(self, task_id: int) -> tuple[AudioSegment, float]:
        """Flush any remaining buffered audio as the final segment and reset state."""
        if self._task_id is not None and self._task_id != task_id:
            raise ValueError(
                f"Cannot finalize task {task_id} while task {self._task_id} is still active"
            )
        self._task_id = task_id

        remaining = bytes(self._buf)
        offset = self._offset_sec
        total_duration = self.total_duration_sec
        self.reset()

        return (
            AudioSegment(
                task_id=task_id,
                data=remaining,
                offset_sec=offset,
                overlap_sec=self.seg_overlap_sec,
                is_final=True,
            ),
            total_duration,
        )

    def cancel(self, task_id: int | None = None) -> bool:
        """Discard buffered audio for task_id (or unconditionally when task_id is None)."""
        if task_id is not None and self._task_id is not None and self._task_id != task_id:
            return False
        had_state = self._task_id is not None or len(self._buf) > 0
        self.reset()
        return had_state

    def reset(self) -> None:
        self._task_id = None
        self._buf.clear()
        self._offset_sec = 0.0
        self._total_bytes = 0
