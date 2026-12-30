using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using VoiceInput.Native;

namespace VoiceInput.Ipc;

public sealed class PipeClosedException : IOException
{
    public PipeClosedException(string message) : base(message) { }
}

/// <summary>
/// Local-only full-duplex Windows Named Pipe server created directly via Win32 CreateNamedPipeW
/// with PIPE_REJECT_REMOTE_CLIENTS, FILE_FLAG_OVERLAPPED, nMaxInstances = 1, bInheritHandle = false,
/// and a protected current-user-only DACL (D:P(A;;GA;;;&lt;USER_SID&gt;)).
/// </summary>
public sealed class Win32NamedPipeServer : IDisposable
{
    private const uint PipeBufferSize = 256 * 1024;

    private readonly object _closeLock = new();
    private readonly object _readLock = new();
    private readonly object _writeLock = new();

    private IntPtr _handle;
    private IntPtr _readEvent;
    private IntPtr _writeEvent;
    private IntPtr _connectEvent;
    private int _activeOps;
    private bool _connected;
    private bool _closed;

    public string PipeName { get; }
    public string PipePath { get; }
    public bool IsClosed => Volatile.Read(ref _closed);

    public Win32NamedPipeServer(string pipeName)
    {
        PipePath = NormalizePipeName(pipeName);
        PipeName = PipePath[@"\\.\pipe\".Length..];

        string sddl = BuildCurrentUserSddl();
        if (!Win32.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl, Win32.SDDL_REVISION_1, out IntPtr sd, out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to build Named Pipe security descriptor.");
        }

        try
        {
            var sa = new Win32.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<Win32.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };

            _handle = Win32.CreateNamedPipeW(
                PipePath,
                Win32.PIPE_ACCESS_DUPLEX | Win32.FILE_FLAG_OVERLAPPED,
                Win32.PIPE_TYPE_BYTE | Win32.PIPE_READMODE_BYTE | Win32.PIPE_WAIT | Win32.PIPE_REJECT_REMOTE_CLIENTS,
                1,
                PipeBufferSize,
                PipeBufferSize,
                0,
                ref sa);

            if (_handle == Win32.InvalidHandleValue)
            {
                int err = Marshal.GetLastWin32Error();
                _handle = IntPtr.Zero;
                throw new Win32Exception(err, $"CreateNamedPipeW failed for '{PipePath}'.");
            }
        }
        finally
        {
            Win32.LocalFree(sd);
        }

        _readEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
        _writeEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
        _connectEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
        if (_readEvent == IntPtr.Zero || _writeEvent == IntPtr.Zero || _connectEvent == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            Dispose();
            throw new Win32Exception(err, "Failed to create overlapped I/O event handles.");
        }
    }

    public static string NormalizePipeName(string pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));
        }

        string cleaned = pipeName.Trim();
        const string prefix = @"\\.\pipe\";
        if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string bare = cleaned[prefix.Length..];
            if (string.IsNullOrEmpty(bare) || bare.Contains('\\') || bare.Contains('/'))
            {
                throw new ArgumentException($"Invalid Named Pipe path: '{pipeName}'.", nameof(pipeName));
            }
            return prefix + bare;
        }

        if (cleaned.Contains('\\') || cleaned.Contains('/'))
        {
            throw new ArgumentException($"Invalid Named Pipe name: '{pipeName}'.", nameof(pipeName));
        }

        return prefix + cleaned;
    }

    public static string BuildCurrentUserSddl()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string? sid = identity.User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new InvalidOperationException("Unable to determine current Windows user SID.");
        }
        return $"D:P(A;;GA;;;{sid})";
    }

    private IntPtr BeginIo()
    {
        lock (_closeLock)
        {
            if (_closed || _handle == IntPtr.Zero)
            {
                throw new PipeClosedException("Named Pipe server is closed.");
            }
            _activeOps++;
            return _handle;
        }
    }

    private void EndIo()
    {
        IntPtr handleToClose = IntPtr.Zero;
        IntPtr readEv = IntPtr.Zero;
        IntPtr writeEv = IntPtr.Zero;
        IntPtr connectEv = IntPtr.Zero;
        bool disconnect = false;

        lock (_closeLock)
        {
            _activeOps--;
            if (_activeOps == 0)
            {
                Monitor.PulseAll(_closeLock);
                // If Dispose() timed out earlier while this op was still unwinding, retire handles now.
                if (_closed && _handle != IntPtr.Zero)
                {
                    handleToClose = _handle;
                    readEv = _readEvent;
                    writeEv = _writeEvent;
                    connectEv = _connectEvent;
                    disconnect = Volatile.Read(ref _connected);
                    _handle = IntPtr.Zero;
                    _readEvent = IntPtr.Zero;
                    _writeEvent = IntPtr.Zero;
                    _connectEvent = IntPtr.Zero;
                }
            }
        }

        CloseRetiredHandles(handleToClose, readEv, writeEv, connectEv, disconnect);
    }

    private static void CloseRetiredHandles(
        IntPtr pipeHandle,
        IntPtr readEv,
        IntPtr writeEv,
        IntPtr connectEv,
        bool disconnect)
    {
        if (pipeHandle != IntPtr.Zero)
        {
            if (disconnect)
            {
                Win32.DisconnectNamedPipe(pipeHandle);
            }
            Win32.CloseHandle(pipeHandle);
        }

        if (readEv != IntPtr.Zero) Win32.CloseHandle(readEv);
        if (writeEv != IntPtr.Zero) Win32.CloseHandle(writeEv);
        if (connectEv != IntPtr.Zero) Win32.CloseHandle(connectEv);
    }

    private static bool IsPipeClosedError(int err) => err is
        Win32.ERROR_BROKEN_PIPE or
        Win32.ERROR_NO_DATA or
        Win32.ERROR_PIPE_NOT_CONNECTED or
        Win32.ERROR_OPERATION_ABORTED;

    public void WaitForClient(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        IntPtr handle = BeginIo();
        IntPtr cancelEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
        if (cancelEvent == IntPtr.Zero)
        {
            EndIo();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create cancel event.");
        }

        CancellationTokenRegistration reg = cancellationToken.Register(static state =>
        {
            Win32.SetEvent((IntPtr)state!);
        }, cancelEvent);

        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            Win32.ResetEvent(_connectEvent);
            var ov = new Win32.OVERLAPPED { hEvent = _connectEvent };

            bool ok = Win32.ConnectNamedPipe(handle, ref ov);
            if (ok)
            {
                Volatile.Write(ref _connected, true);
                return;
            }

            int err = Marshal.GetLastWin32Error();
            if (err == Win32.ERROR_PIPE_CONNECTED)
            {
                Volatile.Write(ref _connected, true);
                return;
            }

            if (err != Win32.ERROR_IO_PENDING)
            {
                if (IsPipeClosedError(err))
                {
                    throw new PipeClosedException($"ConnectNamedPipe aborted (winerror={err}).");
                }
                throw new Win32Exception(err, "ConnectNamedPipe failed.");
            }

            uint timeoutMs = timeout < TimeSpan.Zero
                ? Win32.INFINITE
                : (uint)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);

            IntPtr[] waitHandles = [_connectEvent, cancelEvent];
            uint waitResult = Win32.WaitForMultipleObjects(2, waitHandles, false, timeoutMs);

            if (waitResult == Win32.WAIT_OBJECT_0)
            {
                if (!Win32.GetOverlappedResult(handle, ref ov, out _, false))
                {
                    int ovErr = Marshal.GetLastWin32Error();
                    if (ovErr == Win32.ERROR_PIPE_CONNECTED)
                    {
                        Volatile.Write(ref _connected, true);
                        return;
                    }
                    if (IsPipeClosedError(ovErr))
                    {
                        throw new PipeClosedException($"ConnectNamedPipe ended (winerror={ovErr}).");
                    }
                    throw new Win32Exception(ovErr, "GetOverlappedResult failed for ConnectNamedPipe.");
                }

                Volatile.Write(ref _connected, true);
                return;
            }

            // Timeout, cancellation, or wait failure: cancel overlapped connect and wait for retirement
            // so the kernel never writes to our stack-allocated OVERLAPPED after we return.
            Win32.CancelIoEx(handle, ref ov);
            Win32.GetOverlappedResult(handle, ref ov, out _, true);

            if (waitResult == Win32.WAIT_TIMEOUT)
            {
                throw new TimeoutException($"Timed out waiting for worker connection on '{PipePath}'.");
            }

            if (waitResult == Win32.WAIT_OBJECT_0 + 1 || cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new Win32Exception(Marshal.GetLastWin32Error(), "WaitForMultipleObjects failed during ConnectNamedPipe.");
        }
        finally
        {
            // Dispose registration BEFORE closing cancelEvent so a racing cancellation cannot touch a closed handle.
            reg.Dispose();
            Win32.CloseHandle(cancelEvent);
            EndIo();
        }
    }

    public Task WaitForClientAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => WaitForClient(timeout, cancellationToken), CancellationToken.None);
    }

    public unsafe void ReadExact(byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
    {
        if (count == 0)
        {
            return;
        }

        lock (_readLock)
        {
            IntPtr handle = BeginIo();
            IntPtr cancelEvent = cancellationToken.CanBeCanceled
                ? Win32.CreateEventW(IntPtr.Zero, true, false, null)
                : IntPtr.Zero;

            CancellationTokenRegistration reg = default;
            if (cancelEvent != IntPtr.Zero)
            {
                reg = cancellationToken.Register(static state => Win32.SetEvent((IntPtr)state!), cancelEvent);
            }

            try
            {
                int totalRead = 0;
                fixed (byte* basePtr = buffer)
                {
                    while (totalRead < count)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(cancellationToken);
                        }

                        Win32.ResetEvent(_readEvent);
                        var ov = new Win32.OVERLAPPED { hEvent = _readEvent };
                        byte* ptr = basePtr + offset + totalRead;
                        uint remaining = (uint)(count - totalRead);

                        bool ok = Win32.ReadFile(handle, ptr, remaining, out uint bytesRead, ref ov);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == Win32.ERROR_IO_PENDING)
                            {
                                if (cancelEvent != IntPtr.Zero)
                                {
                                    uint waitResult = Win32.WaitForMultipleObjects(
                                        2, [_readEvent, cancelEvent], false, Win32.INFINITE);
                                    if (waitResult != Win32.WAIT_OBJECT_0)
                                    {
                                        Win32.CancelIoEx(handle, ref ov);
                                        Win32.GetOverlappedResult(handle, ref ov, out _, true);
                                        if (cancellationToken.IsCancellationRequested)
                                        {
                                            throw new OperationCanceledException(cancellationToken);
                                        }
                                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Pipe read wait failed.");
                                    }
                                }

                                if (!Win32.GetOverlappedResult(handle, ref ov, out bytesRead, true))
                                {
                                    int ovErr = Marshal.GetLastWin32Error();
                                    if (IsPipeClosedError(ovErr))
                                    {
                                        throw new PipeClosedException($"Named Pipe read ended (winerror={ovErr}).");
                                    }
                                    throw new Win32Exception(ovErr, "GetOverlappedResult failed on ReadFile.");
                                }
                            }
                            else if (IsPipeClosedError(err))
                            {
                                throw new PipeClosedException($"Named Pipe read ended (winerror={err}).");
                            }
                            else
                            {
                                throw new Win32Exception(err, "ReadFile failed on Named Pipe.");
                            }
                        }

                        if (bytesRead == 0)
                        {
                            throw new PipeClosedException("Named Pipe reached EOF.");
                        }

                        totalRead += (int)bytesRead;
                    }
                }
            }
            finally
            {
                reg.Dispose();
                if (cancelEvent != IntPtr.Zero)
                {
                    Win32.CloseHandle(cancelEvent);
                }
                EndIo();
            }
        }
    }

    public unsafe void WriteAll(byte[] data, int offset, int count, CancellationToken cancellationToken = default)
    {
        if (count == 0)
        {
            return;
        }

        lock (_writeLock)
        {
            IntPtr handle = BeginIo();
            IntPtr cancelEvent = cancellationToken.CanBeCanceled
                ? Win32.CreateEventW(IntPtr.Zero, true, false, null)
                : IntPtr.Zero;

            CancellationTokenRegistration reg = default;
            if (cancelEvent != IntPtr.Zero)
            {
                reg = cancellationToken.Register(static state => Win32.SetEvent((IntPtr)state!), cancelEvent);
            }

            try
            {
                int totalWritten = 0;
                fixed (byte* basePtr = data)
                {
                    while (totalWritten < count)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(cancellationToken);
                        }

                        Win32.ResetEvent(_writeEvent);
                        var ov = new Win32.OVERLAPPED { hEvent = _writeEvent };
                        byte* ptr = basePtr + offset + totalWritten;
                        uint remaining = (uint)(count - totalWritten);

                        bool ok = Win32.WriteFile(handle, ptr, remaining, out uint bytesWritten, ref ov);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == Win32.ERROR_IO_PENDING)
                            {
                                if (cancelEvent != IntPtr.Zero)
                                {
                                    uint waitResult = Win32.WaitForMultipleObjects(
                                        2, [_writeEvent, cancelEvent], false, Win32.INFINITE);
                                    if (waitResult != Win32.WAIT_OBJECT_0)
                                    {
                                        Win32.CancelIoEx(handle, ref ov);
                                        Win32.GetOverlappedResult(handle, ref ov, out _, true);
                                        if (cancellationToken.IsCancellationRequested)
                                        {
                                            throw new OperationCanceledException(cancellationToken);
                                        }
                                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Pipe write wait failed.");
                                    }
                                }

                                if (!Win32.GetOverlappedResult(handle, ref ov, out bytesWritten, true))
                                {
                                    int ovErr = Marshal.GetLastWin32Error();
                                    if (IsPipeClosedError(ovErr))
                                    {
                                        throw new PipeClosedException($"Named Pipe write ended (winerror={ovErr}).");
                                    }
                                    throw new Win32Exception(ovErr, "GetOverlappedResult failed on WriteFile.");
                                }
                            }
                            else if (IsPipeClosedError(err))
                            {
                                throw new PipeClosedException($"Named Pipe write ended (winerror={err}).");
                            }
                            else
                            {
                                throw new Win32Exception(err, "WriteFile failed on Named Pipe.");
                            }
                        }

                        if (bytesWritten == 0)
                        {
                            throw new PipeClosedException("Named Pipe write returned 0 bytes.");
                        }

                        totalWritten += (int)bytesWritten;
                    }
                }
            }
            finally
            {
                reg.Dispose();
                if (cancelEvent != IntPtr.Zero)
                {
                    Win32.CloseHandle(cancelEvent);
                }
                EndIo();
            }
        }
    }

    public IpcFrame ReadFrame(CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[IpcProtocol.HeaderSize];
        ReadExact(header, 0, header.Length, cancellationToken);
        var (msgType, taskId, length) = IpcProtocol.ParseHeader(header);

        byte[] payload = length > 0 ? new byte[length] : [];
        if (length > 0)
        {
            ReadExact(payload, 0, length, cancellationToken);
        }

        return new IpcFrame(msgType, taskId, payload);
    }

    public void WriteFrame(in IpcFrame frame, CancellationToken cancellationToken = default)
    {
        byte[] encoded = IpcProtocol.EncodeFrame(frame);
        WriteAll(encoded, 0, encoded.Length, cancellationToken);
    }

    public void Dispose()
    {
        IntPtr handleToClose = IntPtr.Zero;
        IntPtr readEv = IntPtr.Zero;
        IntPtr writeEv = IntPtr.Zero;
        IntPtr connectEv = IntPtr.Zero;
        bool disconnect = false;

        lock (_closeLock)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;

            if (_handle != IntPtr.Zero)
            {
                Win32.CancelIoEx(_handle, IntPtr.Zero);
            }

            long deadline = Environment.TickCount64 + 2000;
            while (_activeOps > 0)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    break;
                }
                if (_handle != IntPtr.Zero)
                {
                    Win32.CancelIoEx(_handle, IntPtr.Zero);
                }
                Monitor.Wait(_closeLock, (int)Math.Min(50, remaining));
            }

            // Only retire OS handles once all overlapped operations have drained; otherwise EndIo() retires them.
            if (_activeOps == 0 && _handle != IntPtr.Zero)
            {
                handleToClose = _handle;
                readEv = _readEvent;
                writeEv = _writeEvent;
                connectEv = _connectEvent;
                disconnect = Volatile.Read(ref _connected);
                _handle = IntPtr.Zero;
                _readEvent = IntPtr.Zero;
                _writeEvent = IntPtr.Zero;
                _connectEvent = IntPtr.Zero;
            }
        }

        CloseRetiredHandles(handleToClose, readEv, writeEv, connectEv, disconnect);
    }
}
