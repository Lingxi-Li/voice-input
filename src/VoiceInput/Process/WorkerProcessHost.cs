using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using VoiceInput.Native;

namespace VoiceInput.Process;

/// <summary>
/// Launches and supervises the Python worker directly via Win32 CreateProcessW, atomically bound
/// to a Windows Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) via PROC_THREAD_ATTRIBUTE_JOB_LIST
/// with handle inheritance strictly restricted to redirected stdio via PROC_THREAD_ATTRIBUTE_HANDLE_LIST.
/// </summary>
public sealed class WorkerProcessHost : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _jobHandle;
    private SafeProcessHandle? _processHandle;
    private readonly Task _stdoutDrainTask;
    private readonly Task _stderrDrainTask;
    private bool _disposed;

    public int ProcessId { get; }

    private WorkerProcessHost(
        int processId,
        IntPtr jobHandle,
        SafeProcessHandle processHandle,
        Task stdoutDrainTask,
        Task stderrDrainTask)
    {
        ProcessId = processId;
        _jobHandle = jobHandle;
        _processHandle = processHandle;
        _stdoutDrainTask = stdoutDrainTask;
        _stderrDrainTask = stderrDrainTask;
    }

    public bool HasExited
    {
        get
        {
            SafeProcessHandle? proc = AcquireProcessHandle();
            if (proc is null)
            {
                return true;
            }
            try
            {
                return Win32.WaitForSingleObject(proc.DangerousGetHandle(), 0) == Win32.WAIT_OBJECT_0;
            }
            finally
            {
                proc.DangerousRelease();
            }
        }
    }

    public int? TryGetExitCode()
    {
        SafeProcessHandle? proc = AcquireProcessHandle();
        if (proc is null)
        {
            return null;
        }
        try
        {
            IntPtr h = proc.DangerousGetHandle();
            if (Win32.WaitForSingleObject(h, 0) != Win32.WAIT_OBJECT_0)
            {
                return null;
            }
            return Win32.GetExitCodeProcess(h, out uint code) ? (int)code : null;
        }
        finally
        {
            proc.DangerousRelease();
        }
    }

    private SafeProcessHandle? AcquireProcessHandle()
    {
        lock (_lock)
        {
            if (_processHandle is null || _processHandle.IsInvalid || _processHandle.IsClosed)
            {
                return null;
            }
            bool added = false;
            _processHandle.DangerousAddRef(ref added);
            return added ? _processHandle : null;
        }
    }

    public static WorkerProcessHost Launch(
        PythonRuntimePaths runtime,
        string appRoot,
        string configPath,
        string pipeName,
        IReadOnlyList<string>? extraWorkerArgs = null)
    {
        var args = new List<string>
        {
            "-m", "worker",
            "--pipe", pipeName,
            "--config", configPath,
        };
        if (extraWorkerArgs is not null)
        {
            args.AddRange(extraWorkerArgs);
        }

        return LaunchWithArgs(runtime, appRoot, args);
    }

    internal static WorkerProcessHost LaunchWithArgs(
        PythonRuntimePaths runtime,
        string appRoot,
        IReadOnlyList<string> args)
    {
        IntPtr jobHandle = CreateKillOnCloseJobObject();

        IntPtr stdinNull = IntPtr.Zero;
        IntPtr stdoutRead = IntPtr.Zero;
        IntPtr stdoutWrite = IntPtr.Zero;
        IntPtr stderrRead = IntPtr.Zero;
        IntPtr stderrWrite = IntPtr.Zero;

        IntPtr attrList = IntPtr.Zero;
        bool attrListInitialized = false;
        IntPtr jobArrayPtr = IntPtr.Zero;
        IntPtr handleArrayPtr = IntPtr.Zero;
        IntPtr envBlockPtr = IntPtr.Zero;

        try
        {
            var inheritableSa = new Win32.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<Win32.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = true,
            };

            if (!Win32.CreatePipe(out stdoutRead, out stdoutWrite, ref inheritableSa, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create worker stdout pipe.");
            }
            if (!Win32.SetHandleInformation(stdoutRead, Win32.HANDLE_FLAG_INHERIT, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to mark stdoutRead non-inheritable.");
            }

            if (!Win32.CreatePipe(out stderrRead, out stderrWrite, ref inheritableSa, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create worker stderr pipe.");
            }
            if (!Win32.SetHandleInformation(stderrRead, Win32.HANDLE_FLAG_INHERIT, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to mark stderrRead non-inheritable.");
            }

            stdinNull = Win32.CreateFileW(
                "NUL",
                Win32.GENERIC_READ,
                Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE,
                ref inheritableSa,
                Win32.OPEN_EXISTING,
                Win32.FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);
            if (stdinNull == Win32.InvalidHandleValue)
            {
                stdinNull = IntPtr.Zero;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open NUL handle for worker stdin.");
            }

            // Initialize PROC_THREAD_ATTRIBUTE_LIST with 2 attributes: JOB_LIST + HANDLE_LIST.
            nint attrListSize = 0;
            Win32.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attrListSize);
            if (attrListSize <= 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList sizing failed.");
            }

            attrList = Marshal.AllocHGlobal(attrListSize);
            if (!Win32.InitializeProcThreadAttributeList(attrList, 2, 0, ref attrListSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            }
            attrListInitialized = true;

            jobArrayPtr = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobArrayPtr, jobHandle);
            if (!Win32.UpdateProcThreadAttribute(
                    attrList,
                    0,
                    Win32.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                    jobArrayPtr,
                    IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(JOB_LIST) failed.");
            }

            IntPtr[] inheritedHandles = [stdinNull, stdoutWrite, stderrWrite];
            handleArrayPtr = Marshal.AllocHGlobal(IntPtr.Size * inheritedHandles.Length);
            for (int i = 0; i < inheritedHandles.Length; i++)
            {
                Marshal.WriteIntPtr(handleArrayPtr, i * IntPtr.Size, inheritedHandles[i]);
            }

            if (!Win32.UpdateProcThreadAttribute(
                    attrList,
                    0,
                    Win32.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                    handleArrayPtr,
                    IntPtr.Size * inheritedHandles.Length,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(HANDLE_LIST) failed.");
            }

            string envBlock = BuildUnicodeEnvironmentBlock(appRoot, runtime.SitePackagesDirectory);
            envBlockPtr = Marshal.StringToHGlobalUni(envBlock);

            var commandLine = new StringBuilder(BuildCommandLine(runtime.PythonExecutable, args));

            var startupInfoEx = new Win32.STARTUPINFOEX
            {
                StartupInfo = new Win32.STARTUPINFO
                {
                    cb = (uint)Marshal.SizeOf<Win32.STARTUPINFOEX>(),
                    dwFlags = Win32.STARTF_USESTDHANDLES,
                    hStdInput = stdinNull,
                    hStdOutput = stdoutWrite,
                    hStdError = stderrWrite,
                },
                lpAttributeList = attrList,
            };

            // GUI-subsystem pythonw.exe with CREATE_NO_WINDOW spawns zero conhost.exe; if a console
            // python.exe is explicitly configured, DETACHED_PROCESS likewise prevents conhost.exe creation.
            bool isGuiPython = Path.GetFileName(runtime.PythonExecutable)
                .Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase);
            uint consoleFlag = isGuiPython ? Win32.CREATE_NO_WINDOW : Win32.DETACHED_PROCESS;
            uint creationFlags = consoleFlag |
                                 Win32.EXTENDED_STARTUPINFO_PRESENT |
                                 Win32.CREATE_UNICODE_ENVIRONMENT;

            if (!Win32.CreateProcessW(
                    runtime.PythonExecutable,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: true,
                    creationFlags,
                    envBlockPtr,
                    appRoot,
                    ref startupInfoEx,
                    out Win32.PROCESS_INFORMATION procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW failed to launch Python worker.");
            }

            // Close main thread handle immediately; keep SafeProcessHandle and job handle.
            Win32.CloseHandle(procInfo.hThread);
            var safeProcHandle = new SafeProcessHandle(procInfo.hProcess, ownsHandle: true);

            // Close child-side stdio handles in parent so EOF triggers immediately when child exits.
            CloseIfValid(ref stdinNull);
            CloseIfValid(ref stdoutWrite);
            CloseIfValid(ref stderrWrite);

            // Transfer ownership of read pipe handles to silent background drain tasks.
            IntPtr ownedStdoutRead = stdoutRead;
            IntPtr ownedStderrRead = stderrRead;
            stdoutRead = IntPtr.Zero;
            stderrRead = IntPtr.Zero;

            Task stdoutDrain = StartSilentDrainTask(ownedStdoutRead);
            Task stderrDrain = StartSilentDrainTask(ownedStderrRead);

            IntPtr ownedJob = jobHandle;
            jobHandle = IntPtr.Zero;

            return new WorkerProcessHost(
                (int)procInfo.dwProcessId,
                ownedJob,
                safeProcHandle,
                stdoutDrain,
                stderrDrain);
        }
        finally
        {
            if (attrListInitialized)
            {
                Win32.DeleteProcThreadAttributeList(attrList);
            }
            if (attrList != IntPtr.Zero) Marshal.FreeHGlobal(attrList);
            if (jobArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(jobArrayPtr);
            if (handleArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(handleArrayPtr);
            if (envBlockPtr != IntPtr.Zero) Marshal.FreeHGlobal(envBlockPtr);

            CloseIfValid(ref stdinNull);
            CloseIfValid(ref stdoutWrite);
            CloseIfValid(ref stderrWrite);
            CloseIfValid(ref stdoutRead);
            CloseIfValid(ref stderrRead);
            CloseIfValid(ref jobHandle);
        }
    }

    public static IntPtr CreateKillOnCloseJobObject()
    {
        IntPtr job = Win32.CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");
        }

        var limits = new Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new Win32.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = Win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };

        if (!Win32.SetInformationJobObject(
                job,
                Win32.JobObjectExtendedLimitInformation,
                ref limits,
                (uint)Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            int err = Marshal.GetLastWin32Error();
            Win32.CloseHandle(job);
            throw new Win32Exception(err, "SetInformationJobObject(KILL_ON_JOB_CLOSE) failed.");
        }

        return job;
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        SafeProcessHandle? proc = AcquireProcessHandle();
        if (proc is null)
        {
            return true;
        }
        try
        {
            uint ms = timeout < TimeSpan.Zero
                ? Win32.INFINITE
                : (uint)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
            return Win32.WaitForSingleObject(proc.DangerousGetHandle(), ms) == Win32.WAIT_OBJECT_0;
        }
        finally
        {
            proc.DangerousRelease();
        }
    }

    public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            SafeProcessHandle? proc = AcquireProcessHandle();
            if (proc is null)
            {
                return true;
            }

            try
            {
                IntPtr procHandle = proc.DangerousGetHandle();
                uint ms = timeout < TimeSpan.Zero
                    ? Win32.INFINITE
                    : (uint)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);

                if (!cancellationToken.CanBeCanceled)
                {
                    return Win32.WaitForSingleObject(procHandle, ms) == Win32.WAIT_OBJECT_0;
                }

                IntPtr cancelEv = Win32.CreateEventW(IntPtr.Zero, true, false, null);
                if (cancelEv == IntPtr.Zero)
                {
                    return Win32.WaitForSingleObject(procHandle, ms) == Win32.WAIT_OBJECT_0;
                }

                CancellationTokenRegistration reg = cancellationToken.Register(
                    static s => Win32.SetEvent((IntPtr)s!), cancelEv);
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    uint rc = Win32.WaitForMultipleObjects(2, [procHandle, cancelEv], false, ms);
                    if (rc == Win32.WAIT_OBJECT_0)
                    {
                        return true;
                    }
                    if (rc == Win32.WAIT_OBJECT_0 + 1)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    return false;
                }
                finally
                {
                    // Dispose registration BEFORE closing cancelEv to avoid handle-after-close races.
                    reg.Dispose();
                    Win32.CloseHandle(cancelEv);
                }
            }
            finally
            {
                proc.DangerousRelease();
            }
        }, CancellationToken.None);
    }

    public void Terminate(uint exitCode = 1)
    {
        SafeProcessHandle? proc = AcquireProcessHandle();
        if (proc is null)
        {
            return;
        }
        try
        {
            IntPtr h = proc.DangerousGetHandle();
            if (Win32.WaitForSingleObject(h, 0) != Win32.WAIT_OBJECT_0)
            {
                Win32.TerminateProcess(h, exitCode);
            }
        }
        finally
        {
            proc.DangerousRelease();
        }
    }

    public void Dispose()
    {
        SafeProcessHandle? proc;
        IntPtr job;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            proc = _processHandle;
            job = _jobHandle;
            _processHandle = null;
            _jobHandle = IntPtr.Zero;
        }

        // Closing the Job Object triggers JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE if still running.
        if (job != IntPtr.Zero)
        {
            Win32.CloseHandle(job);
        }

        proc?.Dispose();

        // Give drain tasks a brief moment to observe EOF without blocking shutdown.
        try
        {
            Task.WhenAll(_stdoutDrainTask, _stderrDrainTask).Wait(250);
        }
        catch
        {
            // Ignore drain completion errors during shutdown.
        }
    }

    /// <summary>
    /// Asynchronously drains redirected child stdout/stderr to prevent pipe buffer deadlocks
    /// without writing raw native output to logs.
    /// </summary>
    private static Task StartSilentDrainTask(IntPtr pipeReadHandle)
    {
        return Task.Run(() =>
        {
            using var safeHandle = new SafeFileHandle(pipeReadHandle, ownsHandle: true);
            using var stream = new FileStream(safeHandle, FileAccess.Read, 4096, isAsync: false);
            byte[] discard = new byte[4096];
            try
            {
                while (stream.Read(discard, 0, discard.Length) > 0)
                {
                    // Intentionally discard native child stdout/stderr to prevent buffer deadlock.
                }
            }
            catch
            {
                // Pipe closed on worker exit.
            }
        });
    }

    internal static string BuildUnicodeEnvironmentBlock(string appRoot, string sitePackages)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v && !string.IsNullOrEmpty(k))
            {
                env[k] = v;
            }
        }

        env.Remove("PYTHONHOME");
        env["PYTHONPATH"] = $"{Path.GetFullPath(appRoot)};{Path.GetFullPath(sitePackages)}";
        env["PYTHONUTF8"] = "1";
        env["PYTHONNOUSERSITE"] = "1";
        env["PYTHONUNBUFFERED"] = "1";

        var sb = new StringBuilder();
        foreach (var kv in env)
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');
        return sb.ToString();
    }

    internal static string BuildCommandLine(string executable, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteWindowsArg(executable));
        foreach (string arg in args)
        {
            sb.Append(' ').Append(QuoteWindowsArg(arg));
        }
        return sb.ToString();
    }

    internal static string QuoteWindowsArg(string arg)
    {
        if (arg.Length > 0 && !arg.Any(static c => c is ' ' or '\t' or '"'))
        {
            return arg;
        }

        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static void CloseIfValid(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero && handle != Win32.InvalidHandleValue)
        {
            Win32.CloseHandle(handle);
        }
        handle = IntPtr.Zero;
    }
}
