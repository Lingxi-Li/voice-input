"""Decoupled Named Pipe worker runtime (reader thread -> bounded queue -> inference loop)."""

from __future__ import annotations

import logging
import queue
import threading
import time
from dataclasses import dataclass
from typing import Protocol

import numpy as np

from .config import WorkerConfig
from .constants import AudioFormat
from .ipc import (
    ErrorCode,
    Frame,
    MsgType,
    PipeClosedError,
    ProtocolError,
    Win32NamedPipeClient,
    encode_json_payload,
)
from .postprocess import PostProcessor, merge_segment_text
from .segmenter import AudioSegment, AudioSegmenter

logger = logging.getLogger(__name__)

_DEFAULT_WORK_QUEUE_SIZE = 16


class ASREngineLike(Protocol):
    """Minimal engine protocol so unit tests can inject a deterministic mock ASR engine."""

    load_sec: float

    def transcribe_segment(
        self,
        samples: np.ndarray,
        *,
        context: str | None = None,
        language: str | None = None,
        temperature: float = 0.0,
    ) -> str: ...

    def warmup(self) -> float: ...

    def shutdown(self) -> None: ...


class PipeEndpointLike(Protocol):
    def read_frame(self) -> Frame: ...
    def write_frame(self, frame: Frame) -> None: ...
    def close(self) -> None: ...


@dataclass
class _DecodeSegmentWork:
    segment: AudioSegment
    total_duration_sec: float = 0.0
    final_received_at: float = 0.0


@dataclass
class _CancelWork:
    task_id: int


@dataclass
class _ReloadWork:
    task_id: int


@dataclass
class _ShutdownWork:
    pass


@dataclass
class _TaskSession:
    merged_text: str = ""
    asr_sec: float = 0.0


_WorkItem = _DecodeSegmentWork | _CancelWork | _ReloadWork | _ShutdownWork


class WorkerRuntime:
    """Coordinates Named Pipe IPC, long-audio segmentation, ASR inference, and post-processing."""

    def __init__(
        self,
        config: WorkerConfig,
        pipe: PipeEndpointLike,
        *,
        engine: ASREngineLike | None = None,
        postprocessor: PostProcessor | None = None,
        max_queue_size: int = _DEFAULT_WORK_QUEUE_SIZE,
    ) -> None:
        self.config = config
        self.pipe = pipe
        self._engine = engine
        self._postprocessor = postprocessor
        self._segmenter = AudioSegmenter(
            seg_duration_sec=config.segmentation.seg_duration_sec,
            seg_overlap_sec=config.segmentation.seg_overlap_sec,
        )

        self._work_queue: queue.Queue[_WorkItem] = queue.Queue(maxsize=max_queue_size)
        self._shutdown_event = threading.Event()

        # Shared task lifecycle state synchronized between reader and inference threads.
        self._state_lock = threading.Lock()
        self._invalidated_tasks: set[int] = set()
        self._pending_work_counts: dict[int, int] = {}
        self._active_reader_task_id: int | None = None
        self._highest_task_id: int = 0

        self._sessions: dict[int, _TaskSession] = {}
        self._reader_thread: threading.Thread | None = None

    def _mark_invalidated(self, task_id: int) -> None:
        """Mark task_id terminally cancelled or failed until all queued work for it retires."""
        with self._state_lock:
            self._invalidated_tasks.add(task_id)

    def _is_invalidated(self, task_id: int) -> bool:
        with self._state_lock:
            return task_id in self._invalidated_tasks

    def _cleanup_retired_invalidated(self, task_id: int) -> None:
        """Release invalidated tracking once a newer task has superseded it and no queued work remains."""
        with self._state_lock:
            if (
                task_id in self._invalidated_tasks
                and task_id < self._highest_task_id
                and self._active_reader_task_id != task_id
                and self._pending_work_counts.get(task_id, 0) == 0
            ):
                self._invalidated_tasks.discard(task_id)

    def _begin_work_tracking(self, task_id: int) -> None:
        with self._state_lock:
            self._pending_work_counts[task_id] = self._pending_work_counts.get(task_id, 0) + 1

    def _retire_work_tracking(self, task_id: int) -> None:
        with self._state_lock:
            remaining = self._pending_work_counts.get(task_id, 0) - 1
            if remaining <= 0:
                self._pending_work_counts.pop(task_id, None)
                if task_id < self._highest_task_id and self._active_reader_task_id != task_id:
                    self._invalidated_tasks.discard(task_id)
            else:
                self._pending_work_counts[task_id] = remaining

    def _prune_superseded_invalidated_locked(self) -> None:
        """Drop invalidated IDs strictly older than _highest_task_id with zero pending work."""
        drop = [
            tid
            for tid in self._invalidated_tasks
            if tid < self._highest_task_id
            and tid != self._active_reader_task_id
            and self._pending_work_counts.get(tid, 0) == 0
        ]
        for tid in drop:
            self._invalidated_tasks.discard(tid)

    def _send_error(self, task_id: int, code: ErrorCode, message: str) -> None:
        payload = encode_json_payload({"code": str(code), "message": message})
        try:
            self.pipe.write_frame(Frame(msg_type=MsgType.ERROR, task_id=task_id, payload=payload))
        except PipeClosedError:
            pass
        except Exception as exc:
            logger.warning("Failed to send ERROR frame (code=%s, %s)", code, type(exc).__name__)

    def _enqueue_decode_work(self, work: _DecodeSegmentWork) -> bool:
        task_id = work.segment.task_id
        self._begin_work_tracking(task_id)
        try:
            self._work_queue.put_nowait(work)
            return True
        except queue.Full:
            self._mark_invalidated(task_id)
            self._retire_work_tracking(task_id)
            logger.error("Inference queue full; invalidating task %d", task_id)
            self._send_error(
                task_id,
                ErrorCode.QUEUE_OVERFLOW,
                "Worker inference queue is full",
            )
            return False

    def _enqueue_reload_work(self, work: _ReloadWork) -> bool:
        try:
            self._work_queue.put_nowait(work)
            return True
        except queue.Full:
            logger.error("Inference queue full; rejecting hotword reload (task_id=%d)", work.task_id)
            self._send_error(
                work.task_id,
                ErrorCode.QUEUE_OVERFLOW,
                "Worker inference queue is full",
            )
            return False

    def _enqueue_shutdown(self) -> None:
        """Signal immediate shutdown, discard pending unstarted items, and enqueue sentinel."""
        self._shutdown_event.set()
        while True:
            try:
                drained = self._work_queue.get_nowait()
                if isinstance(drained, _DecodeSegmentWork):
                    self._retire_work_tracking(drained.segment.task_id)
            except queue.Empty:
                break
        try:
            self._work_queue.put_nowait(_ShutdownWork())
        except queue.Full:
            pass

    def _clear_invalidated_active_reader_locked(self) -> None:
        """Release an invalidated active reader task so a newer task can start cleanly (reader thread only)."""
        active = self._active_reader_task_id
        if active is not None and active in self._invalidated_tasks:
            self._segmenter.cancel(active)
            self._active_reader_task_id = None
            self._prune_superseded_invalidated_locked()

    def _abort_reader_task(self, task_id: int) -> None:
        """Invalidate and clear reader-side segmenter state if task_id is currently active."""
        self._mark_invalidated(task_id)
        with self._state_lock:
            if self._active_reader_task_id == task_id:
                self._segmenter.cancel(task_id)
                self._active_reader_task_id = None
        self._cleanup_retired_invalidated(task_id)

    def _reader_loop(self) -> None:
        """Continuously read IPC frames without blocking on ASR inference."""
        try:
            while not self._shutdown_event.is_set():
                try:
                    frame = self.pipe.read_frame()
                except PipeClosedError:
                    logger.info("Named Pipe closed by peer; stopping worker")
                    break
                except ProtocolError as exc:
                    logger.warning("IPC protocol error (%s): %s", exc.code, exc.message)
                    self._send_error(0, exc.code, exc.message)
                    break
                except Exception as exc:
                    if self._shutdown_event.is_set():
                        break
                    logger.error("Unexpected Named Pipe read failure (%s)", type(exc).__name__)
                    break

                if frame.msg_type == MsgType.AUDIO_CHUNK:
                    self._on_audio_chunk(frame)
                elif frame.msg_type == MsgType.FINAL:
                    self._on_final(frame, time.perf_counter())
                elif frame.msg_type == MsgType.CANCEL:
                    self._on_cancel(frame)
                elif frame.msg_type == MsgType.RELOAD_HOTWORDS:
                    if frame.payload:
                        self._send_error(
                            frame.task_id,
                            ErrorCode.PROTOCOL_ERROR,
                            "RELOAD_HOTWORDS payload must be empty",
                        )
                        continue
                    self._enqueue_reload_work(_ReloadWork(task_id=frame.task_id))
                elif frame.msg_type == MsgType.SHUTDOWN:
                    if frame.task_id != 0 or frame.payload:
                        self._send_error(
                            frame.task_id,
                            ErrorCode.PROTOCOL_ERROR,
                            "SHUTDOWN requires task_id=0 and empty payload",
                        )
                        continue
                    logger.info("Received SHUTDOWN frame")
                    break
                else:
                    self._send_error(
                        frame.task_id,
                        ErrorCode.PROTOCOL_ERROR,
                        f"Unexpected inbound message type: 0x{int(frame.msg_type):02X}",
                    )
        finally:
            self._enqueue_shutdown()

    def _on_audio_chunk(self, frame: Frame) -> None:
        task_id = frame.task_id
        if task_id == 0:
            self._send_error(0, ErrorCode.PROTOCOL_ERROR, "AUDIO_CHUNK requires non-zero task_id")
            return

        with self._state_lock:
            self._clear_invalidated_active_reader_locked()
            if task_id in self._invalidated_tasks:
                return

            active = self._active_reader_task_id
            if active is None:
                if task_id <= self._highest_task_id:
                    self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "Stale or duplicate task_id")
                    return
                if len(frame.payload) % AudioFormat.BYTES_PER_SAMPLE != 0:
                    self._highest_task_id = task_id
                    self._invalidated_tasks.add(task_id)
                    self._prune_superseded_invalidated_locked()
                    bad_audio = True
                else:
                    self._highest_task_id = task_id
                    self._active_reader_task_id = task_id
                    self._prune_superseded_invalidated_locked()
                    bad_audio = False
            elif active != task_id:
                self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "Another task is currently active")
                return
            else:
                bad_audio = len(frame.payload) % AudioFormat.BYTES_PER_SAMPLE != 0

        if bad_audio:
            self._abort_reader_task(task_id)
            self._send_error(
                task_id,
                ErrorCode.INVALID_AUDIO,
                "PCM payload length must be a multiple of 4 bytes (float32)",
            )
            return

        segments = self._segmenter.append(task_id, frame.payload)
        for seg in segments:
            if not self._enqueue_decode_work(_DecodeSegmentWork(segment=seg)):
                self._abort_reader_task(task_id)
                return

    def _on_final(self, frame: Frame, t_received: float) -> None:
        task_id = frame.task_id
        if task_id == 0:
            self._send_error(0, ErrorCode.PROTOCOL_ERROR, "FINAL requires non-zero task_id")
            return
        if frame.payload:
            self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "FINAL payload must be empty")
            return

        with self._state_lock:
            self._clear_invalidated_active_reader_locked()
            if task_id in self._invalidated_tasks:
                return

            active = self._active_reader_task_id
            if active is None:
                if task_id <= self._highest_task_id:
                    self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "Stale or duplicate FINAL for task_id")
                    return
                self._highest_task_id = task_id
                self._prune_superseded_invalidated_locked()
            elif active != task_id:
                self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "FINAL task_id does not match active task")
                return

            segment, total_duration = self._segmenter.finalize(task_id)
            self._active_reader_task_id = None

        self._enqueue_decode_work(
            _DecodeSegmentWork(
                segment=segment,
                total_duration_sec=total_duration,
                final_received_at=t_received,
            )
        )

    def _on_cancel(self, frame: Frame) -> None:
        task_id = frame.task_id
        if task_id == 0:
            self._send_error(0, ErrorCode.PROTOCOL_ERROR, "CANCEL requires non-zero task_id")
            return
        if frame.payload:
            self._send_error(task_id, ErrorCode.PROTOCOL_ERROR, "CANCEL payload must be empty")
            return

        with self._state_lock:
            self._clear_invalidated_active_reader_locked()
            if task_id > self._highest_task_id:
                self._highest_task_id = task_id
            self._invalidated_tasks.add(task_id)
            if self._active_reader_task_id == task_id:
                self._segmenter.cancel(task_id)
                self._active_reader_task_id = None
            self._prune_superseded_invalidated_locked()

        self._cleanup_retired_invalidated(task_id)
        logger.info("Cancelled task %d", task_id)
        try:
            self._work_queue.put_nowait(_CancelWork(task_id=task_id))
        except queue.Full:
            pass

    def _purge_invalidated_sessions(self) -> None:
        if not self._sessions:
            return
        with self._state_lock:
            stale_ids = [tid for tid in self._sessions if tid in self._invalidated_tasks]
        for tid in stale_ids:
            self._sessions.pop(tid, None)

    def _handle_decode_work(self, work: _DecodeSegmentWork) -> None:
        assert self._engine is not None and self._postprocessor is not None
        seg = work.segment
        task_id = seg.task_id

        try:
            if self._shutdown_event.is_set() or self._is_invalidated(task_id):
                self._sessions.pop(task_id, None)
                return

            session = self._sessions.setdefault(task_id, _TaskSession())

            samples = np.frombuffer(seg.data, dtype=np.float32)
            if samples.size >= AudioFormat.MIN_SEGMENT_SAMPLES:
                t_asr = time.perf_counter()
                raw_text = self._engine.transcribe_segment(
                    samples,
                    context=self.config.model.context,
                    language=self.config.model.language,
                    temperature=0.0,
                )
                session.asr_sec += time.perf_counter() - t_asr

                if self._shutdown_event.is_set() or self._is_invalidated(task_id):
                    self._sessions.pop(task_id, None)
                    return

                session.merged_text = merge_segment_text(session.merged_text, raw_text)

            if not seg.is_final:
                logger.info(
                    "Decoded intermediate segment for task %d (offset=%.1fs, cumulative_asr=%.1fms)",
                    task_id,
                    seg.offset_sec,
                    session.asr_sec * 1000.0,
                )
                return

            self._sessions.pop(task_id, None)
            if self._shutdown_event.is_set() or self._is_invalidated(task_id):
                return

            post_res = self._postprocessor.process(session.merged_text)
            if self._shutdown_event.is_set() or self._is_invalidated(task_id):
                return

            final_latency_ms = (
                (time.perf_counter() - work.final_received_at) * 1000.0
                if work.final_received_at > 0.0
                else 0.0
            )
            payload = encode_json_payload(
                {
                    "text_normal": post_res.text_normal,
                    "text_stripped": post_res.text_stripped,
                    "audio_duration_sec": round(work.total_duration_sec, 4),
                    "asr_ms": round(session.asr_sec * 1000.0, 2),
                    "postprocess_ms": round(post_res.elapsed_sec * 1000.0, 2),
                    "final_latency_ms": round(final_latency_ms, 2),
                }
            )
            self.pipe.write_frame(Frame(msg_type=MsgType.RESULT, task_id=task_id, payload=payload))
            logger.info(
                "Completed task %d: audio=%.2fs, asr=%.1fms, post=%.1fms, final_latency=%.1fms, chars=%d",
                task_id,
                work.total_duration_sec,
                session.asr_sec * 1000.0,
                post_res.elapsed_sec * 1000.0,
                final_latency_ms,
                len(post_res.text_normal),
            )
        except PipeClosedError:
            self._shutdown_event.set()
        except Exception as exc:
            self._mark_invalidated(task_id)
            self._sessions.pop(task_id, None)
            # Never log or emit raw exception messages from text-bearing paths to guarantee privacy.
            logger.error("Inference error for task %d (%s)", task_id, type(exc).__name__)
            if not self._shutdown_event.is_set():
                self._send_error(task_id, ErrorCode.INFERENCE_ERROR, "ASR inference failed")
        finally:
            self._retire_work_tracking(task_id)

    def _handle_reload_work(self, work: _ReloadWork) -> None:
        assert self._postprocessor is not None
        if self._shutdown_event.is_set():
            return
        t0 = time.perf_counter()
        try:
            hot_count, rule_count = self._postprocessor.reload_wordlists(strict=True)
            reload_ms = (time.perf_counter() - t0) * 1000.0
            payload = encode_json_payload(
                {
                    "status": "reloaded",
                    "hotword_count": hot_count,
                    "rule_count": rule_count,
                    "reload_ms": round(reload_ms, 2),
                }
            )
            self.pipe.write_frame(Frame(msg_type=MsgType.READY, task_id=work.task_id, payload=payload))
        except PipeClosedError:
            self._shutdown_event.set()
        except Exception as exc:
            logger.error("Hotword reload failed (%s)", type(exc).__name__)
            self._send_error(work.task_id, ErrorCode.RELOAD_ERROR, f"Hotword reload failed ({type(exc).__name__})")

    def _create_default_engine(self) -> ASREngineLike:
        from .inference import ASREngineConfig, Qwen3ASREngine

        engine_cfg = ASREngineConfig(
            model_dir=str(self.config.model.dir),
            llama_bin_dir=str(self.config.runtime.llama_bin_dir),
            encoder_frontend_fn=self.config.model.encoder_frontend,
            encoder_backend_fn=self.config.model.encoder_backend,
            llm_fn=self.config.model.llm_gguf,
            onnx_provider=self.config.model.onnx_provider,
            llm_use_gpu=self.config.model.llm_use_gpu,
            n_ctx=self.config.model.n_ctx,
            chunk_size=self.config.model.chunk_size,
            punctuation_logit_bias=self.config.model.punctuation_logit_bias,
            verbose=False,
        )
        return Qwen3ASREngine(engine_cfg)

    def run(self) -> int:
        """Load models, run full warmup, emit READY, serve requests until SHUTDOWN, and release resources."""
        try:
            t_load_start = time.perf_counter()
            if self._postprocessor is None:
                self._postprocessor = PostProcessor(self.config.postprocess, load_files=True)
            if self._engine is None:
                self._engine = self._create_default_engine()
            load_ms = (time.perf_counter() - t_load_start) * 1000.0

            t_warm_start = time.perf_counter()
            self._engine.warmup()
            self._postprocessor.warmup()
            warmup_ms = (time.perf_counter() - t_warm_start) * 1000.0

            hot_count = len(self._postprocessor.phoneme_corrector.hotwords)
            rule_count = len(self._postprocessor.rule_corrector.patterns)

            self._reader_thread = threading.Thread(
                target=self._reader_loop,
                name="worker-pipe-reader",
                daemon=True,
            )
            self._reader_thread.start()

            ready_payload = encode_json_payload(
                {
                    "status": "ready",
                    "load_ms": round(load_ms, 2),
                    "warmup_ms": round(warmup_ms, 2),
                    "hotword_count": hot_count,
                    "rule_count": rule_count,
                }
            )
            self.pipe.write_frame(Frame(msg_type=MsgType.READY, task_id=0, payload=ready_payload))
            logger.info(
                "Worker READY (load=%.1fms, warmup=%.1fms, hotwords=%d, rules=%d)",
                load_ms,
                warmup_ms,
                hot_count,
                rule_count,
            )

            while not self._shutdown_event.is_set():
                item = self._work_queue.get()
                self._purge_invalidated_sessions()
                if isinstance(item, _ShutdownWork) or self._shutdown_event.is_set():
                    if isinstance(item, _DecodeSegmentWork):
                        self._retire_work_tracking(item.segment.task_id)
                    break
                if isinstance(item, _CancelWork):
                    self._sessions.pop(item.task_id, None)
                    continue
                if isinstance(item, _ReloadWork):
                    self._handle_reload_work(item)
                    continue
                if isinstance(item, _DecodeSegmentWork):
                    self._handle_decode_work(item)

            return 0
        except Exception as exc:
            logger.error("Worker fatal startup/runtime error (%s)", type(exc).__name__)
            self._send_error(0, ErrorCode.STARTUP_ERROR, f"Worker failed to start ({type(exc).__name__})")
            return 1
        finally:
            self._shutdown_event.set()
            try:
                self.pipe.close()
            except Exception:
                pass
            if self._reader_thread is not None and self._reader_thread.is_alive():
                self._reader_thread.join(timeout=2.0)
            if self._engine is not None:
                try:
                    self._engine.shutdown()
                except Exception as exc:
                    logger.warning("Engine shutdown error (%s)", type(exc).__name__)
            logger.info("Worker exited cleanly")


def run_worker(pipe_name: str, config: WorkerConfig, connect_timeout_sec: float = 15.0) -> int:
    """Connect to the front-end Named Pipe server and run the worker loop."""
    logger.info("Connecting to Named Pipe %s", pipe_name)
    pipe = Win32NamedPipeClient.connect(pipe_name, timeout_sec=connect_timeout_sec)
    runtime = WorkerRuntime(config=config, pipe=pipe)
    return runtime.run()
