"""ctypes Windows Named Pipe client and reference/test server.

Uses FILE_FLAG_OVERLAPPED on duplex pipe handles so concurrent full-duplex
ReadFile and WriteFile calls from separate threads never serialize or deadlock,
and CancelIoEx immediately unblocks pending reads during shutdown.
"""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wintypes
import threading
import time
from typing import Optional

from .protocol import Frame, read_frame

# Win32 constants
INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
OPEN_EXISTING = 3
FILE_FLAG_OVERLAPPED = 0x40000000
SECURITY_SQOS_PRESENT = 0x00100000
SECURITY_IDENTIFICATION = 0x00010000

PIPE_ACCESS_DUPLEX = 0x00000003
PIPE_TYPE_BYTE = 0x00000000
PIPE_READMODE_BYTE = 0x00000000
PIPE_WAIT = 0x00000000
PIPE_REJECT_REMOTE_CLIENTS = 0x00000008

WAIT_OBJECT_0 = 0x00000000
WAIT_TIMEOUT = 0x00000102
INFINITE = 0xFFFFFFFF

ERROR_FILE_NOT_FOUND = 2
ERROR_BROKEN_PIPE = 109
ERROR_PIPE_BUSY = 231
ERROR_NO_DATA = 232
ERROR_PIPE_NOT_CONNECTED = 233
ERROR_PIPE_CONNECTED = 535
ERROR_OPERATION_ABORTED = 995
ERROR_IO_PENDING = 997
ERROR_INSUFFICIENT_BUFFER = 122

_PIPE_CLOSED_ERRORS = (
    ERROR_BROKEN_PIPE,
    ERROR_NO_DATA,
    ERROR_PIPE_NOT_CONNECTED,
    ERROR_OPERATION_ABORTED,
)

TOKEN_QUERY = 0x0008
TOKEN_USER_CLASS = 1
SDDL_REVISION_1 = 1

_PIPE_BUFFER_SIZE = 256 * 1024


class PipeClosedError(EOFError):
    """Raised when the peer closes the Named Pipe or the local handle is closed."""


class _OVERLAPPED(ctypes.Structure):
    _fields_ = [
        ("Internal", ctypes.c_size_t),
        ("InternalHigh", ctypes.c_size_t),
        ("Offset", wintypes.DWORD),
        ("OffsetHigh", wintypes.DWORD),
        ("hEvent", wintypes.HANDLE),
    ]


class _SECURITY_ATTRIBUTES(ctypes.Structure):
    _fields_ = [
        ("nLength", wintypes.DWORD),
        ("lpSecurityDescriptor", ctypes.c_void_p),
        ("bInheritHandle", wintypes.BOOL),
    ]


class _SID_AND_ATTRIBUTES(ctypes.Structure):
    _fields_ = [
        ("Sid", ctypes.c_void_p),
        ("Attributes", wintypes.DWORD),
    ]


class _TOKEN_USER(ctypes.Structure):
    _fields_ = [
        ("User", _SID_AND_ATTRIBUTES),
    ]


_kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
_advapi32 = ctypes.WinDLL("advapi32", use_last_error=True)

_kernel32.CreateFileW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    wintypes.DWORD,
    ctypes.c_void_p,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.HANDLE,
]
_kernel32.CreateFileW.restype = wintypes.HANDLE

_kernel32.CreateNamedPipeW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.DWORD,
    ctypes.POINTER(_SECURITY_ATTRIBUTES),
]
_kernel32.CreateNamedPipeW.restype = wintypes.HANDLE

_kernel32.ConnectNamedPipe.argtypes = [wintypes.HANDLE, ctypes.POINTER(_OVERLAPPED)]
_kernel32.ConnectNamedPipe.restype = wintypes.BOOL

_kernel32.DisconnectNamedPipe.argtypes = [wintypes.HANDLE]
_kernel32.DisconnectNamedPipe.restype = wintypes.BOOL

_kernel32.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
_kernel32.WaitNamedPipeW.restype = wintypes.BOOL

_kernel32.ReadFile.argtypes = [
    wintypes.HANDLE,
    ctypes.c_void_p,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    ctypes.POINTER(_OVERLAPPED),
]
_kernel32.ReadFile.restype = wintypes.BOOL

_kernel32.WriteFile.argtypes = [
    wintypes.HANDLE,
    ctypes.c_void_p,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    ctypes.POINTER(_OVERLAPPED),
]
_kernel32.WriteFile.restype = wintypes.BOOL

_kernel32.FlushFileBuffers.argtypes = [wintypes.HANDLE]
_kernel32.FlushFileBuffers.restype = wintypes.BOOL

_kernel32.GetOverlappedResult.argtypes = [
    wintypes.HANDLE,
    ctypes.POINTER(_OVERLAPPED),
    ctypes.POINTER(wintypes.DWORD),
    wintypes.BOOL,
]
_kernel32.GetOverlappedResult.restype = wintypes.BOOL

_kernel32.CancelIoEx.argtypes = [wintypes.HANDLE, ctypes.POINTER(_OVERLAPPED)]
_kernel32.CancelIoEx.restype = wintypes.BOOL

_kernel32.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
_kernel32.CreateEventW.restype = wintypes.HANDLE

_kernel32.ResetEvent.argtypes = [wintypes.HANDLE]
_kernel32.ResetEvent.restype = wintypes.BOOL

_kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
_kernel32.WaitForSingleObject.restype = wintypes.DWORD

_kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
_kernel32.CloseHandle.restype = wintypes.BOOL

_kernel32.GetCurrentProcess.argtypes = []
_kernel32.GetCurrentProcess.restype = wintypes.HANDLE

_kernel32.LocalFree.argtypes = [ctypes.c_void_p]
_kernel32.LocalFree.restype = ctypes.c_void_p

_advapi32.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
_advapi32.OpenProcessToken.restype = wintypes.BOOL

_advapi32.GetTokenInformation.argtypes = [
    wintypes.HANDLE,
    wintypes.DWORD,
    ctypes.c_void_p,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
]
_advapi32.GetTokenInformation.restype = wintypes.BOOL

_advapi32.ConvertSidToStringSidW.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p)]
_advapi32.ConvertSidToStringSidW.restype = wintypes.BOOL

_advapi32.ConvertStringSecurityDescriptorToSecurityDescriptorW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    ctypes.POINTER(ctypes.c_void_p),
    ctypes.POINTER(wintypes.ULONG),
]
_advapi32.ConvertStringSecurityDescriptorToSecurityDescriptorW.restype = wintypes.BOOL


def normalize_pipe_name(pipe_name: str) -> str:
    """Normalize a bare pipe name or full Windows pipe path to \\\\.\\pipe\\<name>."""
    cleaned = pipe_name.strip()
    if not cleaned:
        raise ValueError("Pipe name must not be empty")
    prefix = "\\\\.\\pipe\\"
    if cleaned.lower().startswith(prefix):
        return cleaned
    if "\\" in cleaned or "/" in cleaned:
        raise ValueError(f"Invalid Named Pipe name: {pipe_name!r}")
    return prefix + cleaned


def _get_current_user_sid_string() -> str:
    token = wintypes.HANDLE()
    if not _advapi32.OpenProcessToken(_kernel32.GetCurrentProcess(), TOKEN_QUERY, ctypes.byref(token)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        needed = wintypes.DWORD(0)
        _advapi32.GetTokenInformation(token, TOKEN_USER_CLASS, None, 0, ctypes.byref(needed))
        err = ctypes.get_last_error()
        if err != ERROR_INSUFFICIENT_BUFFER:
            raise ctypes.WinError(err)

        buf = ctypes.create_string_buffer(needed.value)
        if not _advapi32.GetTokenInformation(token, TOKEN_USER_CLASS, buf, needed, ctypes.byref(needed)):
            raise ctypes.WinError(ctypes.get_last_error())

        token_user = ctypes.cast(buf, ctypes.POINTER(_TOKEN_USER)).contents
        sid_ptr = ctypes.c_void_p()
        if not _advapi32.ConvertSidToStringSidW(token_user.User.Sid, ctypes.byref(sid_ptr)):
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            return ctypes.wstring_at(sid_ptr.value)
        finally:
            _kernel32.LocalFree(sid_ptr)
    finally:
        _kernel32.CloseHandle(token)


def _create_current_user_security_descriptor() -> ctypes.c_void_p:
    """Build a protected DACL granting GENERIC_ALL exclusively to the current user SID."""
    sid_str = _get_current_user_sid_string()
    sddl = f"D:P(A;;GA;;;{sid_str})"
    sd = ctypes.c_void_p()
    if not _advapi32.ConvertStringSecurityDescriptorToSecurityDescriptorW(
        sddl, SDDL_REVISION_1, ctypes.byref(sd), None
    ):
        raise ctypes.WinError(ctypes.get_last_error())
    return sd


class _OverlappedPipeEndpoint:
    """Full-duplex overlapped I/O operations over a Windows Named Pipe HANDLE."""

    def __init__(self, handle: int) -> None:
        self._handle: Optional[int] = handle
        self._closed = False
        self._close_lock = threading.Lock()
        self._io_cond = threading.Condition(self._close_lock)
        self._active_ops = 0
        self._read_lock = threading.Lock()
        self._write_lock = threading.Lock()

        self._read_event = _kernel32.CreateEventW(None, True, False, None)
        self._write_event = _kernel32.CreateEventW(None, True, False, None)
        if not self._read_event or not self._write_event:
            self.close()
            raise ctypes.WinError(ctypes.get_last_error())

    @property
    def is_closed(self) -> bool:
        return self._closed

    def _begin_io(self) -> int:
        with self._close_lock:
            if self._closed or self._handle is None:
                raise PipeClosedError("Named Pipe is closed")
            self._active_ops += 1
            return self._handle

    def _end_io(self) -> None:
        with self._close_lock:
            self._active_ops -= 1
            if self._active_ops == 0:
                self._io_cond.notify_all()

    def _read_some(self, n: int) -> bytes:
        handle = self._begin_io()
        try:
            buf = (ctypes.c_char * n)()
            read_bytes = wintypes.DWORD(0)
            _kernel32.ResetEvent(self._read_event)
            ov = _OVERLAPPED()
            ov.hEvent = self._read_event

            ok = _kernel32.ReadFile(handle, buf, n, ctypes.byref(read_bytes), ctypes.byref(ov))
            if not ok:
                err = ctypes.get_last_error()
                if err == ERROR_IO_PENDING:
                    if not _kernel32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(read_bytes), True):
                        err = ctypes.get_last_error()
                        if err in _PIPE_CLOSED_ERRORS:
                            raise PipeClosedError(f"Pipe read ended (winerror={err})")
                        raise ctypes.WinError(err)
                elif err in _PIPE_CLOSED_ERRORS:
                    raise PipeClosedError(f"Pipe read ended (winerror={err})")
                else:
                    raise ctypes.WinError(err)

            if read_bytes.value == 0:
                raise PipeClosedError("Pipe reached EOF")
            return bytes(memoryview(buf)[: read_bytes.value])
        finally:
            self._end_io()

    def read_exact(self, n: int) -> bytes:
        """Read exactly n bytes from the pipe, looping across partial reads."""
        if n == 0:
            return b""
        with self._read_lock:
            chunks = bytearray()
            remaining = n
            while remaining > 0:
                piece = self._read_some(remaining)
                chunks.extend(piece)
                remaining -= len(piece)
            return bytes(chunks)

    def write_all(self, data: bytes) -> None:
        """Write all bytes atomically (serialized across callers), looping across partial writes."""
        if not data:
            return
        with self._write_lock:
            handle = self._begin_io()
            try:
                view = memoryview(data)
                total = len(data)
                sent = 0
                while sent < total:
                    chunk = view[sent:]
                    c_buf = (ctypes.c_char * len(chunk)).from_buffer_copy(chunk)
                    written = wintypes.DWORD(0)
                    _kernel32.ResetEvent(self._write_event)
                    ov = _OVERLAPPED()
                    ov.hEvent = self._write_event

                    ok = _kernel32.WriteFile(handle, c_buf, len(chunk), ctypes.byref(written), ctypes.byref(ov))
                    if not ok:
                        err = ctypes.get_last_error()
                        if err == ERROR_IO_PENDING:
                            if not _kernel32.GetOverlappedResult(
                                handle, ctypes.byref(ov), ctypes.byref(written), True
                            ):
                                err = ctypes.get_last_error()
                                if err in _PIPE_CLOSED_ERRORS:
                                    raise PipeClosedError(f"Pipe write ended (winerror={err})")
                                raise ctypes.WinError(err)
                        elif err in _PIPE_CLOSED_ERRORS:
                            raise PipeClosedError(f"Pipe write ended (winerror={err})")
                        else:
                            raise ctypes.WinError(err)

                    if written.value == 0:
                        raise PipeClosedError("Pipe write returned 0 bytes")
                    sent += written.value
            finally:
                self._end_io()

    def read_frame(self) -> Frame:
        """Read one complete <BII binary frame."""
        return read_frame(self.read_exact)

    def write_frame(self, frame: Frame) -> None:
        """Serialize and write one complete <BII binary frame."""
        self.write_all(frame.encode())

    def _before_close_handle(self, handle: int) -> None:
        """Hook invoked after all overlapped I/O finishes and right before CloseHandle."""

    def close(self) -> None:
        """Cancel pending overlapped I/O, wait for completion, and close OS handles safely."""
        with self._close_lock:
            if self._closed:
                return
            self._closed = True
            handle = self._handle
            if handle is not None and handle != INVALID_HANDLE_VALUE:
                _kernel32.CancelIoEx(handle, None)

            deadline = time.monotonic() + 2.0
            while self._active_ops > 0:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                # Re-issue CancelIoEx in case an op entered ReadFile/WriteFile right before cancellation.
                if handle is not None and handle != INVALID_HANDLE_VALUE:
                    _kernel32.CancelIoEx(handle, None)
                self._io_cond.wait(timeout=min(0.05, remaining))

            all_drained = self._active_ops == 0
            self._handle = None
            read_ev = self._read_event
            write_ev = self._write_event
            if all_drained:
                self._read_event = None
                self._write_event = None

        if handle is not None and handle != INVALID_HANDLE_VALUE:
            if all_drained:
                self._before_close_handle(handle)
            _kernel32.CloseHandle(handle)

        if all_drained:
            if read_ev:
                _kernel32.CloseHandle(read_ev)
            if write_ev:
                _kernel32.CloseHandle(write_ev)

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> None:
        self.close()


class Win32NamedPipeClient(_OverlappedPipeEndpoint):
    """Named Pipe client used by the Python worker to connect to the front-end server."""

    def __init__(self, pipe_name: str, handle: int) -> None:
        super().__init__(handle)
        self.pipe_path = normalize_pipe_name(pipe_name)

    @classmethod
    def connect(cls, pipe_name: str, timeout_sec: float = 10.0) -> Win32NamedPipeClient:
        pipe_path = normalize_pipe_name(pipe_name)
        deadline = time.monotonic() + timeout_sec

        while True:
            handle = _kernel32.CreateFileW(
                pipe_path,
                GENERIC_READ | GENERIC_WRITE,
                0,
                None,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                None,
            )
            if handle != INVALID_HANDLE_VALUE:
                return cls(pipe_path, handle)

            err = ctypes.get_last_error()
            remaining_sec = deadline - time.monotonic()
            if remaining_sec <= 0:
                raise TimeoutError(f"Timed out connecting to Named Pipe {pipe_path} (last error={err})")

            if err == ERROR_PIPE_BUSY:
                wait_ms = max(1, min(200, int(remaining_sec * 1000)))
                _kernel32.WaitNamedPipeW(pipe_path, wait_ms)
            elif err == ERROR_FILE_NOT_FOUND:
                time.sleep(min(0.02, remaining_sec))
            else:
                raise ctypes.WinError(err)


class Win32NamedPipeServer(_OverlappedPipeEndpoint):
    """Local-only Named Pipe server with PIPE_REJECT_REMOTE_CLIENTS and current-user DACL.

    Used by Stage 1 automated IPC tests and the Stage 1 benchmark harness;
    Stage 2's C# front-end creates the production pipe with the exact same security settings.
    """

    def __init__(self, pipe_name: str) -> None:
        self.pipe_path = normalize_pipe_name(pipe_name)
        sd = _create_current_user_security_descriptor()
        try:
            sa = _SECURITY_ATTRIBUTES(
                nLength=ctypes.sizeof(_SECURITY_ATTRIBUTES),
                lpSecurityDescriptor=sd,
                bInheritHandle=False,
            )
            handle = _kernel32.CreateNamedPipeW(
                self.pipe_path,
                PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                1,
                _PIPE_BUFFER_SIZE,
                _PIPE_BUFFER_SIZE,
                0,
                ctypes.byref(sa),
            )
            if handle == INVALID_HANDLE_VALUE:
                raise ctypes.WinError(ctypes.get_last_error())
        finally:
            _kernel32.LocalFree(sd)

        super().__init__(handle)

    def wait_for_client(self, timeout_sec: float = 15.0) -> None:
        """Wait for one local client to connect to the Named Pipe server."""
        handle = self._begin_io()
        ev = _kernel32.CreateEventW(None, True, False, None)
        if not ev:
            self._end_io()
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            ov = _OVERLAPPED()
            ov.hEvent = ev
            ok = _kernel32.ConnectNamedPipe(handle, ctypes.byref(ov))
            if ok:
                return
            err = ctypes.get_last_error()
            if err == ERROR_PIPE_CONNECTED:
                return
            if err != ERROR_IO_PENDING:
                raise ctypes.WinError(err)

            timeout_ms = INFINITE if timeout_sec < 0 else max(1, int(timeout_sec * 1000))
            wait_rc = _kernel32.WaitForSingleObject(ev, timeout_ms)
            transferred = wintypes.DWORD(0)
            if wait_rc == WAIT_TIMEOUT:
                _kernel32.CancelIoEx(handle, ctypes.byref(ov))
                # Always wait for the cancelled overlapped request to retire before freeing ov/ev.
                _kernel32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), True)
                raise TimeoutError(f"Timed out waiting for client on Named Pipe {self.pipe_path}")
            if wait_rc != WAIT_OBJECT_0:
                wait_err = ctypes.get_last_error()
                _kernel32.CancelIoEx(handle, ctypes.byref(ov))
                _kernel32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), True)
                raise ctypes.WinError(wait_err)

            if not _kernel32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), False):
                err = ctypes.get_last_error()
                if err != ERROR_PIPE_CONNECTED:
                    raise ctypes.WinError(err)
        finally:
            _kernel32.CloseHandle(ev)
            self._end_io()

    def _before_close_handle(self, handle: int) -> None:
        _kernel32.DisconnectNamedPipe(handle)
