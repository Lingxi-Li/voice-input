"""End-to-end Windows Named Pipe IPC, concurrency, reload, cancel, and privacy tests."""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wintypes
import logging
import threading
import time
import uuid
from pathlib import Path

import numpy as np

from worker.config import (
    LoggingConfig,
    ModelConfig,
    PostprocessConfig,
    RuntimeConfig,
    SegmentationConfig,
    WorkerConfig,
    load_config,
)
from worker.constants import AudioFormat
from worker.ipc import (
    ErrorCode,
    Frame,
    MsgType,
    Win32NamedPipeClient,
    Win32NamedPipeServer,
    decode_json_payload,
)
from worker.ipc.win32_pipe import _get_current_user_sid_string
from worker.logging_setup import setup_logging
from worker.runtime import WorkerRuntime

REPO_ROOT = Path(__file__).resolve().parent.parent


class _MockASREngine:
    """Deterministic mock ASR engine for fast Named Pipe IPC tests."""

    def __init__(self, responses: list[str] | None = None, delay_sec: float = 0.0) -> None:
        self.load_sec = 0.01
        self.responses = list(responses or ["測試一下千問3ASR。"])
        self.delay_sec = delay_sec
        self.warmup_called = False
        self.shutdown_called = False
        self.decoded_sample_counts: list[int] = []
        self._call_idx = 0

    def transcribe_segment(
        self,
        samples: np.ndarray,
        *,
        context: str | None = None,
        language: str | None = None,
        temperature: float = 0.0,
    ) -> str:
        self.decoded_sample_counts.append(int(samples.size))
        if self.delay_sec > 0:
            time.sleep(self.delay_sec)
        if self._call_idx < len(self.responses):
            text = self.responses[self._call_idx]
        else:
            text = self.responses[-1]
        self._call_idx += 1
        return text

    def warmup(self) -> float:
        self.warmup_called = True
        return 0.005

    def shutdown(self) -> None:
        self.shutdown_called = True


def _make_test_config(tmp_path: Path, *, seg_duration: float = 60.0, seg_overlap: float = 4.0) -> WorkerConfig:
    hot_file = tmp_path / "hot.txt"
    rule_file = tmp_path / "hot-rule.txt"
    hot_file.write_text((REPO_ROOT / "config" / "hot.txt").read_text(encoding="utf-8"), encoding="utf-8")
    rule_file.write_text((REPO_ROOT / "config" / "hot-rule.txt").read_text(encoding="utf-8"), encoding="utf-8")

    return WorkerConfig(
        model=ModelConfig(dir=tmp_path),
        runtime=RuntimeConfig(llama_bin_dir=tmp_path),
        segmentation=SegmentationConfig(seg_duration_sec=seg_duration, seg_overlap_sec=seg_overlap),
        postprocess=PostprocessConfig(hot_path=hot_file, hot_rule_path=rule_file),
        logging=LoggingConfig(level="INFO", dir=tmp_path / "logs"),
        base_dir=tmp_path,
    )


def _start_worker_pair(config: WorkerConfig, engine: _MockASREngine):
    pipe_name = f"voice-input-test-{uuid.uuid4().hex}"
    server = Win32NamedPipeServer(pipe_name)
    exit_codes: list[int] = []

    def _worker_thread_fn() -> None:
        client = Win32NamedPipeClient.connect(pipe_name, timeout_sec=5.0)
        runtime = WorkerRuntime(config=config, pipe=client, engine=engine)
        exit_codes.append(runtime.run())

    t = threading.Thread(target=_worker_thread_fn, daemon=True)
    t.start()
    server.wait_for_client(timeout_sec=5.0)
    return server, t, exit_codes


def test_worker_load_config_ignores_audio_section_cleanly(tmp_path: Path) -> None:
    """Verify worker.config.load_config cleanly ignores the front-end audio section."""
    repo_cfg = load_config(REPO_ROOT / "config.json")
    assert repo_cfg.logging.level == "INFO"

    custom_cfg_path = tmp_path / "config.json"
    raw = (REPO_ROOT / "config.json").read_text(encoding="utf-8")
    custom_cfg_path.write_text(
        raw.replace('"input_device_id": ""', '"input_device_id": "{0.0.1.00000000}.{11111111-2222-3333-4444-555555555555}"'),
        encoding="utf-8",
    )
    loaded = load_config(custom_cfg_path)
    assert loaded.model.n_ctx == repo_cfg.model.n_ctx
    assert loaded.segmentation.seg_duration_sec == repo_cfg.segmentation.seg_duration_sec


def test_named_pipe_server_enforces_current_user_only_dacl() -> None:
    """Verify the Named Pipe server has a protected DACL granting access only to the current user SID."""
    pipe_name = f"voice-input-dacl-{uuid.uuid4().hex}"
    advapi32 = ctypes.WinDLL("advapi32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    advapi32.GetSecurityInfo.argtypes = [
        wintypes.HANDLE,
        wintypes.DWORD,
        wintypes.DWORD,
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(ctypes.c_void_p),
    ]
    advapi32.GetSecurityInfo.restype = wintypes.DWORD
    advapi32.ConvertSecurityDescriptorToStringSecurityDescriptorW.argtypes = [
        ctypes.c_void_p,
        wintypes.DWORD,
        wintypes.DWORD,
        ctypes.POINTER(ctypes.c_void_p),
        ctypes.POINTER(wintypes.ULONG),
    ]
    advapi32.ConvertSecurityDescriptorToStringSecurityDescriptorW.restype = wintypes.BOOL
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p

    SE_KERNEL_OBJECT = 6
    DACL_SECURITY_INFORMATION = 0x00000004
    SDDL_REVISION_1 = 1

    with Win32NamedPipeServer(pipe_name) as server:
        sd_ptr = ctypes.c_void_p()
        rc = advapi32.GetSecurityInfo(
            server._handle,
            SE_KERNEL_OBJECT,
            DACL_SECURITY_INFORMATION,
            None,
            None,
            None,
            None,
            ctypes.byref(sd_ptr),
        )
        assert rc == 0
        try:
            str_ptr = ctypes.c_void_p()
            ok = advapi32.ConvertSecurityDescriptorToStringSecurityDescriptorW(
                sd_ptr, SDDL_REVISION_1, DACL_SECURITY_INFORMATION, ctypes.byref(str_ptr), None
            )
            assert ok
            try:
                sddl = ctypes.wstring_at(str_ptr.value)
            finally:
                kernel32.LocalFree(str_ptr)
        finally:
            kernel32.LocalFree(sd_ptr)

    current_sid = _get_current_user_sid_string()
    assert sddl.startswith("D:P(")
    assert current_sid in sddl
    assert "WD" not in sddl  # No Everyone ACE
    assert "BU" not in sddl  # No Builtin Users ACE


def test_ipc_roundtrip_reload_cancel_errors_and_shutdown(tmp_path: Path) -> None:
    cfg = _make_test_config(tmp_path)
    engine = _MockASREngine(
        responses=[
            "今天我們在Kusto查詢五千條A P I日誌和子會話 /sil。",
            "启动旧目标名称。",
            "启动旧目标名称。",
        ]
    )

    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        # 1. Startup READY frame after warmup.
        ready = server.read_frame()
        assert ready.msg_type is MsgType.READY
        assert ready.task_id == 0
        ready_data = decode_json_payload(ready.payload)
        assert ready_data["status"] == "ready"
        assert ready_data["hotword_count"] == 3
        assert ready_data["rule_count"] == 5
        assert engine.warmup_called is True

        # 2. Normal dictation round-trip (multiple AUDIO_CHUNK frames + FINAL).
        pcm = np.zeros(AudioFormat.SAMPLE_RATE * 2, dtype=np.float32).tobytes()
        half = len(pcm) // 2
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm[:half]))
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm[half:]))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))

        res1 = server.read_frame()
        assert res1.msg_type is MsgType.RESULT
        assert res1.task_id == 1
        data1 = decode_json_payload(res1.payload)
        assert data1["text_normal"].endswith("。")
        assert not data1["text_stripped"].endswith("。")
        assert "Kusto" in data1["text_normal"]
        assert "5000 条" in data1["text_normal"]
        assert "API" in data1["text_normal"]
        assert "子会话" in data1["text_normal"]
        assert "/sil" not in data1["text_normal"]
        assert abs(data1["audio_duration_sec"] - 2.0) < 1e-4

        # 3. CANCEL discards buffered audio and emits no RESULT.
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=pcm[:half]))
        server.write_frame(Frame(MsgType.CANCEL, task_id=2))
        server.write_frame(Frame(MsgType.FINAL, task_id=2))  # Stale FINAL after CANCEL must be ignored.

        # 4. Invalid audio payload produces INVALID_AUDIO ERROR without breaking the session.
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=3, payload=b"\x01\x02\x03"))
        err_frame = server.read_frame()
        assert err_frame.msg_type is MsgType.ERROR
        assert err_frame.task_id == 3
        err_data = decode_json_payload(err_frame.payload)
        assert err_data["code"] == ErrorCode.INVALID_AUDIO

        # 5. RELOAD_HOTWORDS reloads updated wordlists without restarting the engine.
        cfg.postprocess.hot_path.write_text("NewTarget | 旧目标名称\n", encoding="utf-8")
        cfg.postprocess.hot_rule_path.write_text("启动 = 运行\n", encoding="utf-8")
        server.write_frame(Frame(MsgType.RELOAD_HOTWORDS, task_id=99))

        reloaded = server.read_frame()
        assert reloaded.msg_type is MsgType.READY
        assert reloaded.task_id == 99
        reloaded_data = decode_json_payload(reloaded.payload)
        assert reloaded_data["status"] == "reloaded"
        assert reloaded_data["hotword_count"] == 1
        assert reloaded_data["rule_count"] == 1

        # 6. Verify reloaded hotword and rule take effect immediately on task 4.
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=4, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=4))
        res4 = server.read_frame()
        assert res4.msg_type is MsgType.RESULT
        assert res4.task_id == 4
        data4 = decode_json_payload(res4.payload)
        assert data4["text_normal"] == "运行NewTarget"
        assert data4["text_stripped"] == "运行NewTarget"

        # 7. Reloading a 0-byte empty hot.txt (0 hotwords) succeeds and clears prior aliases.
        cfg.postprocess.hot_path.write_text("", encoding="utf-8")
        server.write_frame(Frame(MsgType.RELOAD_HOTWORDS, task_id=100))
        reloaded_empty = server.read_frame()
        assert reloaded_empty.msg_type is MsgType.READY
        assert reloaded_empty.task_id == 100
        reloaded_empty_data = decode_json_payload(reloaded_empty.payload)
        assert reloaded_empty_data["status"] == "reloaded"
        assert reloaded_empty_data["hotword_count"] == 0
        assert reloaded_empty_data["rule_count"] == 1

        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=5, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=5))
        res5 = server.read_frame()
        assert res5.msg_type is MsgType.RESULT
        assert res5.task_id == 5
        assert decode_json_payload(res5.payload)["text_normal"] == "运行旧目标名称"

        # 8. SHUTDOWN exits cleanly and invokes engine.shutdown().
        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert not worker_thread.is_alive()
        assert exit_codes == [0]
        assert engine.shutdown_called is True
    finally:
        server.close()


def test_long_audio_segmentation_over_named_pipe(tmp_path: Path) -> None:
    # Use smaller segmentation parameters (2s duration, 0.5s overlap -> 3s trigger, 2.5s window)
    # so the test executes quickly while verifying multi-segment overlap merging end-to-end.
    cfg = _make_test_config(tmp_path, seg_duration=2.0, seg_overlap=0.5)
    engine = _MockASREngine(
        responses=[
            "第一段@@内容重合部分",
            "重合部分继续第二段测试。",
        ]
    )

    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        ready = server.read_frame()
        assert ready.msg_type is MsgType.READY

        # 3.5s audio >= 3.0s trigger -> emits 2.5s intermediate segment + 1.5s final tail.
        pcm = np.zeros(int(AudioFormat.SAMPLE_RATE * 3.5), dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))

        res = server.read_frame()
        assert res.msg_type is MsgType.RESULT
        data = decode_json_payload(res.payload)
        assert data["text_normal"] == "第一段内容重合部分继续第二段测试。"
        assert data["text_stripped"] == "第一段内容重合部分继续第二段测试"
        assert abs(data["audio_duration_sec"] - 3.5) < 1e-4
        assert engine.decoded_sample_counts == [
            int(2.5 * AudioFormat.SAMPLE_RATE),
            int(1.5 * AudioFormat.SAMPLE_RATE),
        ]

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()


def test_privacy_no_dictated_text_in_logs(tmp_path: Path) -> None:
    """Verify neither INFO nor DEBUG logs ever contain dictated text."""
    secret_phrase = "CONFIDENTIAL_SECRET_PHRASE_987654"
    secret_zh = "高度机密听写正文测试"
    cfg = _make_test_config(tmp_path)
    log_dir = tmp_path / "privacy_logs"
    setup_logging(level="DEBUG", log_dir=log_dir, to_stderr=False)

    engine = _MockASREngine(responses=[f"{secret_zh} {secret_phrase}。"])
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        _ = server.read_frame()  # READY
        pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))

        res = server.read_frame()
        assert res.msg_type is MsgType.RESULT
        data = decode_json_payload(res.payload)
        assert secret_phrase in data["text_normal"]
        assert secret_zh in data["text_normal"]

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()
        # Flush and close file handlers before reading the log file.
        for h in list(logging.getLogger("worker").handlers):
            h.flush()
            h.close()
            logging.getLogger("worker").removeHandler(h)

    log_content = (log_dir / "worker.log").read_text(encoding="utf-8")
    assert "Completed task 1" in log_content
    assert secret_phrase not in log_content
    assert secret_zh not in log_content


def test_decoupled_reader_cancels_queued_task_while_inference_busy(tmp_path: Path) -> None:
    """Verify pipe reader accepts new chunks and cancels queued tasks while inference is busy."""
    cfg = _make_test_config(tmp_path)
    engine = _MockASREngine(responses=["任务一。", "任务三。"], delay_sec=0.25)

    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY
        pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()

        # Submit task 1 (takes ~0.25s), immediately queue task 2 + CANCEL task 2, then queue task 3.
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=2))
        server.write_frame(Frame(MsgType.CANCEL, task_id=2))
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=3, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=3))

        r1 = server.read_frame()
        r3 = server.read_frame()
        assert r1.msg_type is MsgType.RESULT and r1.task_id == 1
        assert r3.msg_type is MsgType.RESULT and r3.task_id == 3
        assert decode_json_payload(r1.payload)["text_normal"] == "任务一"
        assert decode_json_payload(r3.payload)["text_normal"] == "任务三"
        assert len(engine.decoded_sample_counts) == 2  # Task 2 was never decoded!

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()


def test_stale_final_does_not_clobber_active_task_and_nonzero_shutdown_rejected(tmp_path: Path) -> None:
    cfg = _make_test_config(tmp_path)
    engine = _MockASREngine(responses=["任务一。", "任务二。"])
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY
        pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()

        # Complete task 1.
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))
        r1 = server.read_frame()
        assert r1.msg_type is MsgType.RESULT and r1.task_id == 1

        # Start task 2, then send stale FINAL(1) -> must get PROTOCOL_ERROR and preserve task 2 audio!
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))
        err_stale = server.read_frame()
        assert err_stale.msg_type is MsgType.ERROR and err_stale.task_id == 1
        assert decode_json_payload(err_stale.payload)["code"] == ErrorCode.PROTOCOL_ERROR

        # Non-zero SHUTDOWN must be rejected with PROTOCOL_ERROR without stopping the worker.
        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=7))
        err_shut = server.read_frame()
        assert err_shut.msg_type is MsgType.ERROR and err_shut.task_id == 7
        assert decode_json_payload(err_shut.payload)["code"] == ErrorCode.PROTOCOL_ERROR

        # Task 2 finishes cleanly with its full buffered audio intact.
        server.write_frame(Frame(MsgType.FINAL, task_id=2))
        r2 = server.read_frame()
        assert r2.msg_type is MsgType.RESULT and r2.task_id == 2
        d2 = decode_json_payload(r2.payload)
        assert d2["text_normal"] == "任务二"
        assert abs(d2["audio_duration_sec"] - 1.0) < 1e-4

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()


def test_failed_intermediate_segment_invalidates_task_and_hides_exception_text(tmp_path: Path) -> None:
    """Verify intermediate INFERENCE_ERROR prevents partial RESULT and never leaks exception text."""
    secret_text = "SECRET_LEAK_TOKEN_424242"

    class _FailingSegmentEngine(_MockASREngine):
        def transcribe_segment(self, samples, *, context=None, language=None, temperature=0.0) -> str:
            self.decoded_sample_counts.append(int(samples.size))
            if len(self.decoded_sample_counts) == 1:
                raise RuntimeError(f"boom containing {secret_text}")
            return "后续任务成功。"

    cfg = _make_test_config(tmp_path, seg_duration=2.0, seg_overlap=0.5)
    log_dir = tmp_path / "err_privacy_logs"
    setup_logging(level="DEBUG", log_dir=log_dir, to_stderr=False)

    engine = _FailingSegmentEngine()
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY
        # 3.5s triggers intermediate 2.5s segment (which raises) + 1.5s final tail (must be skipped!).
        long_pcm = np.zeros(int(AudioFormat.SAMPLE_RATE * 3.5), dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=long_pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=1))

        err = server.read_frame()
        assert err.msg_type is MsgType.ERROR and err.task_id == 1
        err_data = decode_json_payload(err.payload)
        assert err_data["code"] == ErrorCode.INFERENCE_ERROR
        assert secret_text not in err_data["message"]

        # Next task succeeds immediately (proving no bogus partial RESULT for task 1 was emitted).
        short_pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=short_pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=2))
        r2 = server.read_frame()
        assert r2.msg_type is MsgType.RESULT and r2.task_id == 2
        assert decode_json_payload(r2.payload)["text_normal"] == "后续任务成功"

        # Invalid regex reload returns RELOAD_ERROR without breaking existing rules.
        cfg.postprocess.hot_rule_path.write_text("[invalid = broken\n", encoding="utf-8")
        server.write_frame(Frame(MsgType.RELOAD_HOTWORDS, task_id=50))
        reload_err = server.read_frame()
        assert reload_err.msg_type is MsgType.ERROR and reload_err.task_id == 50
        assert decode_json_payload(reload_err.payload)["code"] == ErrorCode.RELOAD_ERROR

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()
        for h in list(logging.getLogger("worker").handlers):
            h.flush()
            h.close()
            logging.getLogger("worker").removeHandler(h)

    log_text = (log_dir / "worker.log").read_text(encoding="utf-8")
    assert secret_text not in log_text


def test_intermediate_inference_error_before_final_does_not_wedge_subsequent_task(tmp_path: Path) -> None:
    """Verify intermediate INFERENCE_ERROR before FINAL/CANCEL clears active reader state cleanly."""

    class _FailFirstSegmentEngine(_MockASREngine):
        def transcribe_segment(self, samples, *, context=None, language=None, temperature=0.0) -> str:
            self.decoded_sample_counts.append(int(samples.size))
            if len(self.decoded_sample_counts) == 1:
                raise RuntimeError("intermediate failure")
            return "新任务正常完成。"

    cfg = _make_test_config(tmp_path, seg_duration=2.0, seg_overlap=0.5)
    engine = _FailFirstSegmentEngine()
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY

        # Send 3.1s for task 1 (>= 3.0s trigger) without sending FINAL(1) or CANCEL(1).
        trigger_pcm = np.zeros(int(AudioFormat.SAMPLE_RATE * 3.1), dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=trigger_pcm))

        err = server.read_frame()
        assert err.msg_type is MsgType.ERROR and err.task_id == 1
        assert decode_json_payload(err.payload)["code"] == ErrorCode.INFERENCE_ERROR

        # Late AUDIO_CHUNK for already-invalidated task 1 must be ignored silently (no PROTOCOL_ERROR).
        short_pcm = np.zeros(AudioFormat.SAMPLE_RATE // 2, dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=short_pcm))

        # Immediately start task 2 without ever sending FINAL(1) or CANCEL(1).
        task2_pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=task2_pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=2))

        res2 = server.read_frame()
        assert res2.msg_type is MsgType.RESULT and res2.task_id == 2
        assert decode_json_payload(res2.payload)["text_normal"] == "新任务正常完成"

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()


def test_intermediate_error_followed_directly_by_new_task_without_late_frames(tmp_path: Path) -> None:
    """Verify task 2 starts cleanly even when zero late frames for failed task 1 arrive."""

    class _FailFirstEngine(_MockASREngine):
        def transcribe_segment(self, samples, *, context=None, language=None, temperature=0.0) -> str:
            self.decoded_sample_counts.append(int(samples.size))
            if len(self.decoded_sample_counts) == 1:
                raise RuntimeError("boom")
            return "直接恢复。"

    cfg = _make_test_config(tmp_path, seg_duration=2.0, seg_overlap=0.5)
    engine = _FailFirstEngine()
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY
        trigger_pcm = np.zeros(int(AudioFormat.SAMPLE_RATE * 3.1), dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=1, payload=trigger_pcm))

        err = server.read_frame()
        assert err.msg_type is MsgType.ERROR and err.task_id == 1
        assert decode_json_payload(err.payload)["code"] == ErrorCode.INFERENCE_ERROR

        # Go straight to task 2 with no late chunk/FINAL/CANCEL for task 1.
        pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()
        server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=2, payload=pcm))
        server.write_frame(Frame(MsgType.FINAL, task_id=2))

        res2 = server.read_frame()
        assert res2.msg_type is MsgType.RESULT and res2.task_id == 2
        assert decode_json_payload(res2.payload)["text_normal"] == "直接恢复"

        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=5.0)
        assert exit_codes == [0]
    finally:
        server.close()


def test_shutdown_drains_queued_tasks_immediately(tmp_path: Path) -> None:
    cfg = _make_test_config(tmp_path)
    engine = _MockASREngine(responses=["一。", "二。", "三。"], delay_sec=0.25)
    server, worker_thread, exit_codes = _start_worker_pair(cfg, engine)
    try:
        assert server.read_frame().msg_type is MsgType.READY
        pcm = np.zeros(AudioFormat.SAMPLE_RATE, dtype=np.float32).tobytes()

        for tid in (1, 2, 3):
            server.write_frame(Frame(MsgType.AUDIO_CHUNK, task_id=tid, payload=pcm))
            server.write_frame(Frame(MsgType.FINAL, task_id=tid))
        time.sleep(0.05)  # Allow task 1 to start decoding while tasks 2 and 3 sit queued.
        t0 = time.perf_counter()
        server.write_frame(Frame(MsgType.SHUTDOWN, task_id=0))
        worker_thread.join(timeout=3.0)
        elapsed = time.perf_counter() - t0

        assert not worker_thread.is_alive()
        assert exit_codes == [0]
        assert elapsed < 0.6  # Finished task 1 and skipped tasks 2 & 3 immediately.
        assert len(engine.decoded_sample_counts) <= 1
    finally:
        server.close()
