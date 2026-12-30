using System.Diagnostics;
using System.Threading.Channels;
using VoiceInput.Ipc;

namespace VoiceInput.Process;

public enum WorkerState
{
    Stopped,
    Starting,
    Ready,
    Error,
}

public sealed record WorkerResultEvent(uint TaskId, ResultPayload Payload);

/// <summary>
/// Manages the full lifecycle of the local Python ASR worker: Named Pipe server setup,
/// direct CPython launch under a Job Object, decoupled single-writer/reader IPC frame dispatch,
/// hotword reload, bounded graceful SHUTDOWN with termination fallback, stale/failed TaskId
/// filtering, privacy-sanitized error reporting, and exponential-backoff fault recovery.
/// </summary>
public sealed class WorkerManager : IDisposable
{
    private const int DefaultOutboundQueueCapacity = 128;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GracefulShutdownTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan ShutdownWriteTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(15);

    private sealed class OutboundWakeupSignal : IDisposable
    {
        private readonly SemaphoreSlim _sem = new(0, 1);
        private int _pending;
        private int _disposed;

        public void Signal()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            if (Interlocked.Exchange(ref _pending, 1) == 0)
            {
                try
                {
                    _sem.Release();
                }
                catch (ObjectDisposedException) { }
                catch (SemaphoreFullException) { }
            }
        }

        public async Task WaitAsync(CancellationToken ct)
        {
            await _sem.WaitAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _pending, 0);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _sem.Dispose();
            }
        }
    }

    private readonly AppConfig _config;
    private readonly AppLogger _logger;
    private readonly IReadOnlyList<string>? _extraWorkerArgs;
    private readonly int _outboundQueueCapacity;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private readonly object _stateLock = new();
    private Win32NamedPipeServer? _pipe;
    private WorkerProcessHost? _host;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _startupCts;
    private CancellationTokenSource? _restartCts;
    private Channel<IpcFrame>? _outboundChannel;
    private OutboundWakeupSignal? _writerSignal;
    private Task? _writerTask;
    private Task? _readerTask;
    private Task? _monitorTask;

    private WorkerState _state = WorkerState.Stopped;
    private bool _manuallyStopped;
    private bool _shuttingDown;
    private bool _disposed;
    private int _consecutiveFailures;
    private long _generation;
    private uint _nextTaskId;
    private uint _nextReloadId = 0x80000000U;

    private readonly HashSet<uint> _pendingFinalTasks = [];
    private readonly HashSet<uint> _invalidatedTasks = [];
    private readonly HashSet<uint> _emittedChunkTasks = [];
    private readonly Queue<uint> _pendingCancelQueue = new();
    private readonly HashSet<uint> _pendingCancelSet = [];
    private TaskCompletionSource<ReadyPayload>? _initialReadyTcs;
    private readonly Dictionary<uint, TaskCompletionSource<ReadyPayload>> _pendingReloads = [];

    public event Action<WorkerState>? StateChanged;
    public event Action<WorkerResultEvent>? ResultReceived;
    public event Action<uint, ErrorPayload>? ErrorReceived;

    public WorkerState State
    {
        get { lock (_stateLock) return _state; }
    }

    public int? WorkerProcessId
    {
        get { lock (_stateLock) return _host?.ProcessId; }
    }

    public bool HasPendingProcessing
    {
        get { lock (_stateLock) return _pendingFinalTasks.Count > 0; }
    }

    public WorkerManager(AppConfig config, AppLogger logger, IReadOnlyList<string>? extraWorkerArgs = null)
        : this(config, logger, extraWorkerArgs, DefaultOutboundQueueCapacity)
    {
    }

    internal WorkerManager(
        AppConfig config,
        AppLogger logger,
        IReadOnlyList<string>? extraWorkerArgs,
        int outboundQueueCapacity)
    {
        _config = config;
        _logger = logger;
        _extraWorkerArgs = extraWorkerArgs;
        _outboundQueueCapacity = Math.Max(1, outboundQueueCapacity);
    }

    public uint AllocateTaskId()
    {
        uint id = Interlocked.Increment(ref _nextTaskId);
        // Reserve 0 for session control and keep dictation IDs in [1, 0x7FFFFFFF].
        if (id == 0 || id >= 0x80000000U)
        {
            Interlocked.Exchange(ref _nextTaskId, 1);
            id = 1;
        }
        return id;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        CancelPendingAutoRestart();
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            _manuallyStopped = false;
            await StartWorkerLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        lock (_stateLock)
        {
            _manuallyStopped = true;
        }
        CancelPendingAutoRestart();
        CancelInFlightStartup();

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _manuallyStopped = true;
            await StopWorkerLockedAsync(WorkerState.Stopped).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        CancelPendingAutoRestart();
        CancelInFlightStartup();

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _shuttingDown)
            {
                return;
            }

            _manuallyStopped = false;
            _consecutiveFailures = 0;
            await StopWorkerLockedAsync(WorkerState.Starting).ConfigureAwait(false);
            await StartWorkerLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ShutdownAsync()
    {
        lock (_stateLock)
        {
            _shuttingDown = true;
            _manuallyStopped = true;
        }
        CancelPendingAutoRestart();
        CancelInFlightStartup();

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _shuttingDown = true;
            _manuallyStopped = true;
            await StopWorkerLockedAsync(WorkerState.Stopped).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public bool TrySendAudioChunk(uint taskId, byte[] pcmBytes)
    {
        if (taskId == 0 || pcmBytes.Length == 0 || (pcmBytes.Length & 3) != 0)
        {
            return false;
        }

        OutboundWakeupSignal? signal = null;
        bool enqueued = false;
        bool saturated = false;

        lock (_stateLock)
        {
            if (_state != WorkerState.Ready || _outboundChannel is null || _writerSignal is null || _invalidatedTasks.Contains(taskId))
            {
                return false;
            }

            if (_outboundChannel.Writer.TryWrite(new IpcFrame(MsgType.AudioChunk, taskId, pcmBytes)))
            {
                _emittedChunkTasks.Add(taskId);
                signal = _writerSignal;
                enqueued = true;
            }
            else
            {
                // Outbound pipe queue is saturated (worker stalled); invalidate task and guarantee a
                // prioritized CANCEL reaches the worker if any prior chunk for this task was accepted.
                _invalidatedTasks.Add(taskId);
                _pendingFinalTasks.Remove(taskId);
                if (_emittedChunkTasks.Remove(taskId))
                {
                    EnqueuePriorityCancelLocked(taskId);
                    signal = _writerSignal;
                }
                saturated = true;
            }
        }

        signal?.Signal();
        if (saturated)
        {
            _logger.Warning("WorkerManager", $"Outbound IPC queue full; dropped AUDIO_CHUNK and invalidated task {taskId}.");
        }
        return enqueued;
    }

    public bool TrySendFinal(uint taskId)
    {
        if (taskId == 0)
        {
            return false;
        }

        OutboundWakeupSignal? signal = null;
        bool enqueued = false;
        bool saturated = false;

        lock (_stateLock)
        {
            if (_state != WorkerState.Ready || _outboundChannel is null || _writerSignal is null || _invalidatedTasks.Contains(taskId))
            {
                return false;
            }

            if (_outboundChannel.Writer.TryWrite(IpcFrame.Empty(MsgType.Final, taskId)))
            {
                _pendingFinalTasks.Add(taskId);
                _emittedChunkTasks.Remove(taskId);
                signal = _writerSignal;
                enqueued = true;
            }
            else
            {
                _pendingFinalTasks.Remove(taskId);
                _invalidatedTasks.Add(taskId);
                if (_emittedChunkTasks.Remove(taskId))
                {
                    EnqueuePriorityCancelLocked(taskId);
                    signal = _writerSignal;
                }
                saturated = true;
            }
        }

        signal?.Signal();
        if (saturated)
        {
            _logger.Warning("WorkerManager", $"Outbound IPC queue full; failed to enqueue FINAL for task {taskId}.");
        }
        return enqueued;
    }

    public bool TrySendCancel(uint taskId)
    {
        if (taskId == 0)
        {
            return false;
        }

        OutboundWakeupSignal? signal = null;
        lock (_stateLock)
        {
            _pendingFinalTasks.Remove(taskId);
            _invalidatedTasks.Add(taskId);
            _emittedChunkTasks.Remove(taskId);
            if (_state == WorkerState.Ready && _writerSignal is not null)
            {
                // Route CANCEL through the unbounded prioritized cancel queue so channel saturation never drops it.
                EnqueuePriorityCancelLocked(taskId);
                signal = _writerSignal;
            }
        }

        if (signal is null)
        {
            return false;
        }

        signal.Signal();
        return true;
    }

    public async Task<ReadyPayload> ReloadHotwordsAsync(CancellationToken cancellationToken = default)
    {
        uint reloadId = Interlocked.Increment(ref _nextReloadId);
        if (reloadId < 0x80000000U)
        {
            reloadId = 0x80000001U;
            Interlocked.Exchange(ref _nextReloadId, reloadId);
        }

        var tcs = new TaskCompletionSource<ReadyPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        OutboundWakeupSignal? signal;

        lock (_stateLock)
        {
            if (_state != WorkerState.Ready || _outboundChannel is null || _writerSignal is null)
            {
                throw new InvalidOperationException("Cannot reload hotwords while worker is not ready.");
            }
            if (!_outboundChannel.Writer.TryWrite(IpcFrame.Empty(MsgType.ReloadHotwords, reloadId)))
            {
                throw new IOException("Outbound IPC queue is full.");
            }
            _pendingReloads[reloadId] = tcs;
            signal = _writerSignal;
        }

        signal.Signal();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ReloadTimeout);
        using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
        {
            lock (_stateLock)
            {
                if (_pendingReloads.Remove(reloadId, out var pending))
                {
                    pending.TrySetException(cancellationToken.IsCancellationRequested
                        ? new OperationCanceledException(cancellationToken)
                        : new TimeoutException("Timed out waiting for hotword reload acknowledgement."));
                }
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task StartWorkerLockedAsync(CancellationToken cancellationToken)
    {
        if (_host is not null && !_host.HasExited)
        {
            return;
        }

        SetState(WorkerState.Starting);
        long generation;
        var sessionCts = new CancellationTokenSource();
        var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionCts.Token);
        var readyTcs = new TaskCompletionSource<ReadyPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        Win32NamedPipeServer? pipe = null;
        WorkerProcessHost? host = null;

        lock (_stateLock)
        {
            _startupCts = startupCts;
        }

        try
        {
            PythonRuntimePaths runtime = PythonRuntimeResolver.Resolve(_config);
            string pipeName = $"voice-input-{Guid.NewGuid():N}";
            pipe = new Win32NamedPipeServer(pipeName);

            _logger.Info("WorkerManager", $"Launching CPython worker via '{runtime.PythonExecutable}' on pipe '{pipeName}'.");
            host = WorkerProcessHost.Launch(
                runtime,
                _config.BaseDirectory,
                _config.ConfigPath,
                pipeName,
                _extraWorkerArgs);

            var outboundChannel = Channel.CreateBounded<IpcFrame>(new BoundedChannelOptions(_outboundQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
            var writerSignal = new OutboundWakeupSignal();

            lock (_stateLock)
            {
                generation = ++_generation;
                _pipe = pipe;
                _host = host;
                _sessionCts = sessionCts;
                _outboundChannel = outboundChannel;
                _writerSignal = writerSignal;
                _initialReadyTcs = readyTcs;
                ClearPerSessionTrackingLocked();
            }

            _logger.Info("WorkerManager", $"Worker process started (PID={host.ProcessId}, generation={generation}).");

            using var connectLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(startupCts.Token);

            Task<bool> earlyExitTask = host.WaitForExitAsync(ConnectTimeout, connectLinkedCts.Token);
            Task connectTask = pipe.WaitForClientAsync(ConnectTimeout, connectLinkedCts.Token);

            Task firstDone = await Task.WhenAny(connectTask, earlyExitTask).ConfigureAwait(false);
            if (firstDone == earlyExitTask && await earlyExitTask.ConfigureAwait(false))
            {
                connectLinkedCts.Cancel();
                try { await connectTask.ConfigureAwait(false); } catch { }
                int? code = host.TryGetExitCode();
                throw new InvalidOperationException(
                    $"Worker process exited prematurely before pipe connect (exit code={code?.ToString() ?? "unknown"}).");
            }

            await connectTask.ConfigureAwait(false);
            connectLinkedCts.Cancel();
            try { await earlyExitTask.ConfigureAwait(false); } catch { }

            Task writerTask = Task.Run(
                () => PipeWriterLoopAsync(
                    (frame, token) => pipe.WriteFrame(frame, token),
                    outboundChannel.Reader,
                    writerSignal,
                    generation,
                    sessionCts.Token),
                CancellationToken.None);
            Task readerTask = Task.Run(() => PipeReaderLoop(pipe, generation, sessionCts.Token), CancellationToken.None);
            Task monitorTask = Task.Run(() => MonitorProcessExitAsync(host, generation, sessionCts.Token), CancellationToken.None);

            lock (_stateLock)
            {
                _writerTask = writerTask;
                _readerTask = readerTask;
                _monitorTask = monitorTask;
            }

            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(startupCts.Token);
            readyCts.CancelAfter(ReadyTimeout);
            using CancellationTokenRegistration readyReg = readyCts.Token.Register(() =>
            {
                readyTcs.TrySetException(startupCts.IsCancellationRequested
                    ? new OperationCanceledException(startupCts.Token)
                    : new TimeoutException("Timed out waiting for worker READY frame."));
            });

            ReadyPayload ready = await readyTcs.Task.ConfigureAwait(false);
            _consecutiveFailures = 0;
            SetState(WorkerState.Ready);
            _logger.Info(
                "WorkerManager",
                $"Worker READY (PID={host.ProcessId}, load={ready.LoadMs:F1}ms, warmup={ready.WarmupMs:F1}ms, hotwords={ready.HotwordCount}, rules={ready.RuleCount}).");
        }
        catch (Exception ex)
        {
            _logger.Error("WorkerManager", $"Failed to start worker ({ex.GetType().Name}).");
            await CleanupCurrentSessionLockedAsync(terminateProcess: true).ConfigureAwait(false);
            try { sessionCts.Dispose(); } catch { }
            if (pipe is not null && !pipe.IsClosed)
            {
                pipe.Dispose();
            }
            host?.Dispose();

            bool shouldRestart;
            lock (_stateLock)
            {
                shouldRestart = !cancellationToken.IsCancellationRequested &&
                                !_manuallyStopped && !_shuttingDown && !_disposed;
            }

            SetState(_manuallyStopped || _shuttingDown ? WorkerState.Stopped : WorkerState.Error);

            if (shouldRestart)
            {
                ScheduleAutoRestart();
            }

            throw;
        }
        finally
        {
            lock (_stateLock)
            {
                if (_startupCts == startupCts)
                {
                    _startupCts = null;
                }
            }
            startupCts.Dispose();
        }
    }

    private async Task StopWorkerLockedAsync(WorkerState targetState)
    {
        CancelPendingAutoRestart();
        Win32NamedPipeServer? pipe;
        WorkerProcessHost? host;
        CancellationTokenSource? sessionCts;
        Channel<IpcFrame>? outboundChannel;
        OutboundWakeupSignal? writerSignal;
        Task? writerTask;
        Task? readerTask;
        Task? monitorTask;

        lock (_stateLock)
        {
            _generation++;
            pipe = _pipe;
            host = _host;
            sessionCts = _sessionCts;
            outboundChannel = _outboundChannel;
            writerSignal = _writerSignal;
            writerTask = _writerTask;
            readerTask = _readerTask;
            monitorTask = _monitorTask;

            _pipe = null;
            _host = null;
            _sessionCts = null;
            _outboundChannel = null;
            _writerSignal = null;
            _writerTask = null;
            _readerTask = null;
            _monitorTask = null;
            ClearPerSessionTrackingLocked();
            FailAllPendingWaitersLocked(new OperationCanceledException("Worker stopped."));
        }

        // Stop accepting new frames, cancel any stuck queued writes, and enforce one total deadline
        // covering both SHUTDOWN dispatch and graceful process exit.
        outboundChannel?.Writer.TryComplete();
        var deadlineWatch = Stopwatch.StartNew();

        if (pipe is not null && host is not null && !host.HasExited)
        {
            // Cancel background writer/reader/monitor so SHUTDOWN cannot wait behind a blocked pipe write.
            try { sessionCts?.Cancel(); } catch { }
            if (writerTask is not null)
            {
                try { await writerTask.WaitAsync(ShutdownWriteTimeout).ConfigureAwait(false); } catch { }
            }

            try
            {
                _logger.Info("WorkerManager", $"Sending SHUTDOWN to worker (PID={host.ProcessId}).");
                using var writeCts = new CancellationTokenSource(ShutdownWriteTimeout);
                await Task.Run(() => pipe.WriteFrame(IpcFrame.Empty(MsgType.Shutdown, 0), writeCts.Token)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore broken or stalled pipe during shutdown; fall through to wait/terminate.
            }

            TimeSpan remaining = GracefulShutdownTimeout - deadlineWatch.Elapsed;
            bool exitedGracefully = remaining > TimeSpan.Zero &&
                                    await host.WaitForExitAsync(remaining).ConfigureAwait(false);
            if (!exitedGracefully)
            {
                _logger.Warning(
                    "WorkerManager",
                    $"Worker (PID={host.ProcessId}) did not exit within {GracefulShutdownTimeout.TotalMilliseconds:F0}ms; terminating.");
                host.Terminate(1);
                host.WaitForExit(TimeSpan.FromSeconds(1));
            }
            else
            {
                _logger.Info("WorkerManager", $"Worker (PID={host.ProcessId}) exited cleanly.");
            }
        }
        else
        {
            try { sessionCts?.Cancel(); } catch { }
        }

        pipe?.Dispose();

        // Wait for background tasks (especially monitorTask holding SafeProcessHandle) before disposing host.
        await AwaitTaskQuietlyAsync(writerTask, 500).ConfigureAwait(false);
        await AwaitTaskQuietlyAsync(readerTask, 500).ConfigureAwait(false);
        await AwaitTaskQuietlyAsync(monitorTask, 500).ConfigureAwait(false);

        writerSignal?.Dispose();
        host?.Dispose();
        sessionCts?.Dispose();

        SetState(targetState);
    }

    private async Task CleanupCurrentSessionLockedAsync(bool terminateProcess)
    {
        Win32NamedPipeServer? pipe;
        WorkerProcessHost? host;
        CancellationTokenSource? sessionCts;
        Channel<IpcFrame>? outboundChannel;
        OutboundWakeupSignal? writerSignal;
        Task? writerTask;
        Task? readerTask;
        Task? monitorTask;

        lock (_stateLock)
        {
            _generation++;
            pipe = _pipe;
            host = _host;
            sessionCts = _sessionCts;
            outboundChannel = _outboundChannel;
            writerSignal = _writerSignal;
            writerTask = _writerTask;
            readerTask = _readerTask;
            monitorTask = _monitorTask;

            _pipe = null;
            _host = null;
            _sessionCts = null;
            _outboundChannel = null;
            _writerSignal = null;
            _writerTask = null;
            _readerTask = null;
            _monitorTask = null;
            ClearPerSessionTrackingLocked();
            FailAllPendingWaitersLocked(new IOException("Worker session terminated."));
        }

        outboundChannel?.Writer.TryComplete();
        try { sessionCts?.Cancel(); } catch { }
        if (terminateProcess && host is not null && !host.HasExited)
        {
            host.Terminate(1);
            host.WaitForExit(TimeSpan.FromSeconds(1));
        }

        pipe?.Dispose();

        await AwaitTaskQuietlyAsync(writerTask, 500).ConfigureAwait(false);
        await AwaitTaskQuietlyAsync(readerTask, 500).ConfigureAwait(false);
        await AwaitTaskQuietlyAsync(monitorTask, 500).ConfigureAwait(false);

        writerSignal?.Dispose();
        host?.Dispose();
        sessionCts?.Dispose();
    }

    private void ClearPerSessionTrackingLocked()
    {
        _pendingFinalTasks.Clear();
        _invalidatedTasks.Clear();
        _emittedChunkTasks.Clear();
        _pendingCancelQueue.Clear();
        _pendingCancelSet.Clear();
    }

    private void EnqueuePriorityCancelLocked(uint taskId)
    {
        if (_pendingCancelSet.Add(taskId))
        {
            _pendingCancelQueue.Enqueue(taskId);
        }
    }

    private bool TryDequeuePendingCancel(long generation, out uint taskId)
    {
        lock (_stateLock)
        {
            if (_generation == generation && _pendingCancelQueue.Count > 0)
            {
                taskId = _pendingCancelQueue.Dequeue();
                _pendingCancelSet.Remove(taskId);
                return true;
            }
        }

        taskId = 0;
        return false;
    }

    private bool ShouldSkipOutboundFrame(long generation, in IpcFrame frame)
    {
        if (frame.Type is not (MsgType.AudioChunk or MsgType.Final))
        {
            return false;
        }

        lock (_stateLock)
        {
            return _generation != generation || _invalidatedTasks.Contains(frame.TaskId);
        }
    }

    /// <summary>
    /// Test-only helper attaching a synthetic ready session backed by a custom frame writer
    /// so deterministic unit tests can exercise outbound queue saturation and prioritized CANCEL delivery.
    /// </summary>
    internal long AttachSyntheticWriterSession(Action<IpcFrame, CancellationToken> writeFrame)
    {
        var sessionCts = new CancellationTokenSource();
        var outboundChannel = Channel.CreateBounded<IpcFrame>(new BoundedChannelOptions(_outboundQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        var writerSignal = new OutboundWakeupSignal();
        long generation;

        lock (_stateLock)
        {
            generation = ++_generation;
            _sessionCts = sessionCts;
            _outboundChannel = outboundChannel;
            _writerSignal = writerSignal;
            ClearPerSessionTrackingLocked();
            _state = WorkerState.Ready;
            _writerTask = Task.Run(
                () => PipeWriterLoopAsync(writeFrame, outboundChannel.Reader, writerSignal, generation, sessionCts.Token),
                CancellationToken.None);
        }

        return generation;
    }

    private static async Task AwaitTaskQuietlyAsync(Task? task, int timeoutMs)
    {
        if (task is null)
        {
            return;
        }
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation/timeout during teardown.
        }
    }

    private async Task PipeWriterLoopAsync(
        Action<IpcFrame, CancellationToken> writeFrame,
        ChannelReader<IpcFrame> reader,
        OutboundWakeupSignal signal,
        long generation,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await signal.WaitAsync(ct).ConfigureAwait(false);

                while (TryDequeuePendingCancel(generation, out uint cancelTaskId))
                {
                    writeFrame(IpcFrame.Empty(MsgType.Cancel, cancelTaskId), ct);
                }

                while (reader.TryRead(out IpcFrame frame))
                {
                    while (TryDequeuePendingCancel(generation, out uint cancelTaskId))
                    {
                        writeFrame(IpcFrame.Empty(MsgType.Cancel, cancelTaskId), ct);
                    }

                    if (ShouldSkipOutboundFrame(generation, frame))
                    {
                        continue;
                    }

                    writeFrame(frame, ct);
                }

                while (TryDequeuePendingCancel(generation, out uint cancelTaskId))
                {
                    writeFrame(IpcFrame.Empty(MsgType.Cancel, cancelTaskId), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal teardown.
        }
        catch (PipeClosedException)
        {
            _logger.Info("WorkerManager", $"Named Pipe writer closed for worker generation {generation}.");
        }
        catch (Exception ex)
        {
            _logger.Error("WorkerManager", $"Named Pipe writer error ({ex.GetType().Name}).");
            TriggerSessionFaultRecovery(generation, "Pipe writer failed");
        }
    }

    private void PipeReaderLoop(Win32NamedPipeServer pipe, long generation, CancellationToken ct)
    {
        bool unexpectedFailure = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                IpcFrame frame = pipe.ReadFrame(ct);
                HandleInboundFrame(frame, generation);
            }
        }
        catch (PipeClosedException)
        {
            _logger.Info("WorkerManager", $"Named Pipe closed for worker generation {generation}.");
            unexpectedFailure = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            // Normal teardown.
        }
        catch (Exception ex)
        {
            _logger.Error("WorkerManager", $"Named Pipe reader error ({ex.GetType().Name}).");
            unexpectedFailure = !ct.IsCancellationRequested;
        }

        if (unexpectedFailure)
        {
            TriggerSessionFaultRecovery(generation, "Named Pipe reader terminated unexpectedly");
        }
    }

    internal void HandleInboundFrame(in IpcFrame frame, long generation)
    {
        switch (frame.Type)
        {
            case MsgType.Ready:
            {
                ReadyPayload payload = IpcProtocol.DecodeJsonPayload<ReadyPayload>(frame.Payload);
                if (string.Equals(payload.Status, "reloaded", StringComparison.OrdinalIgnoreCase))
                {
                    TaskCompletionSource<ReadyPayload>? reloadTcs = null;
                    lock (_stateLock)
                    {
                        if (_generation == generation)
                        {
                            _pendingReloads.Remove(frame.TaskId, out reloadTcs);
                        }
                    }
                    _logger.Info(
                        "WorkerManager",
                        $"Hotwords reloaded (hotwords={payload.HotwordCount}, rules={payload.RuleCount}, reload={payload.ReloadMs:F1}ms).");
                    reloadTcs?.TrySetResult(payload);
                }
                else if (string.Equals(payload.Status, "ready", StringComparison.OrdinalIgnoreCase) && frame.TaskId == 0)
                {
                    TaskCompletionSource<ReadyPayload>? initTcs = null;
                    lock (_stateLock)
                    {
                        if (_generation == generation)
                        {
                            initTcs = _initialReadyTcs;
                            _initialReadyTcs = null;
                        }
                    }
                    initTcs?.TrySetResult(payload);
                }
                else
                {
                    throw new IpcProtocolException(
                        $"Invalid READY frame (task={frame.TaskId}, status_len={payload.Status.Length}).");
                }
                break;
            }

            case MsgType.Result:
            {
                ResultPayload payload = IpcProtocol.DecodeJsonPayload<ResultPayload>(frame.Payload);
                bool accepted;
                lock (_stateLock)
                {
                    accepted = _generation == generation &&
                               !_invalidatedTasks.Contains(frame.TaskId) &&
                               _pendingFinalTasks.Remove(frame.TaskId);
                }

                if (!accepted)
                {
                    _logger.Info("WorkerManager", $"Discarded stale RESULT for task {frame.TaskId}.");
                    return;
                }

                _logger.Info(
                    "WorkerManager",
                    $"Received RESULT for task {frame.TaskId}: audio={payload.AudioDurationSec:F2}s, asr={payload.AsrMs:F1}ms, post={payload.PostprocessMs:F1}ms, final_latency={payload.FinalLatencyMs:F1}ms, chars={payload.TextNormal.Length}.");

                try
                {
                    ResultReceived?.Invoke(new WorkerResultEvent(frame.TaskId, payload));
                }
                catch (Exception ex)
                {
                    _logger.Error("WorkerManager", $"Result handler threw {ex.GetType().Name}.");
                }
                break;
            }

            case MsgType.Error:
            {
                ErrorPayload rawPayload = IpcProtocol.DecodeJsonPayload<ErrorPayload>(frame.Payload);
                // Privacy defense-in-depth: never log or propagate untrusted worker error message strings.
                (string safeCode, string safeMessage) = SanitizeWorkerError(rawPayload.Code);
                var sanitized = new ErrorPayload { Code = safeCode, Message = safeMessage };

                _logger.Warning("WorkerManager", $"Worker ERROR (task={frame.TaskId}, code={safeCode}): {safeMessage}");

                TaskCompletionSource<ReadyPayload>? reloadTcs = null;
                TaskCompletionSource<ReadyPayload>? initTcs = null;
                lock (_stateLock)
                {
                    if (_generation == generation)
                    {
                        if (frame.TaskId != 0 && frame.TaskId < 0x80000000U)
                        {
                            _pendingFinalTasks.Remove(frame.TaskId);
                            _emittedChunkTasks.Remove(frame.TaskId);
                            _invalidatedTasks.Add(frame.TaskId);
                        }
                        _pendingReloads.Remove(frame.TaskId, out reloadTcs);
                        if (safeCode == "STARTUP_ERROR")
                        {
                            initTcs = _initialReadyTcs;
                            _initialReadyTcs = null;
                        }
                    }
                }

                var errEx = new InvalidOperationException($"Worker error ({safeCode}): {safeMessage}");
                reloadTcs?.TrySetException(errEx);
                initTcs?.TrySetException(errEx);
                ErrorReceived?.Invoke(frame.TaskId, sanitized);
                break;
            }

            default:
                _logger.Warning("WorkerManager", $"Ignoring unexpected inbound IPC frame type 0x{(byte)frame.Type:X2}.");
                break;
        }
    }

    internal static (string Code, string Message) SanitizeWorkerError(string? rawCode)
    {
        return rawCode?.Trim().ToUpperInvariant() switch
        {
            "PROTOCOL_ERROR" => ("PROTOCOL_ERROR", "IPC protocol violation"),
            "INVALID_AUDIO" => ("INVALID_AUDIO", "Invalid PCM audio payload"),
            "INFERENCE_ERROR" => ("INFERENCE_ERROR", "ASR inference failed"),
            "RELOAD_ERROR" => ("RELOAD_ERROR", "Failed to reload hotwords or rules"),
            "STARTUP_ERROR" => ("STARTUP_ERROR", "Worker failed to initialize"),
            "QUEUE_OVERFLOW" => ("QUEUE_OVERFLOW", "Worker inference queue is full"),
            _ => ("UNKNOWN_ERROR", "Unrecognized worker error code"),
        };
    }

    private async Task MonitorProcessExitAsync(WorkerProcessHost host, long generation, CancellationToken ct)
    {
        try
        {
            await host.WaitForExitAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        int? exitCode = host.TryGetExitCode();
        bool isCurrent;
        lock (_stateLock)
        {
            isCurrent = _generation == generation && !_manuallyStopped && !_shuttingDown && !_disposed;
            if (isCurrent)
            {
                // Wake any StartWorkerLockedAsync awaiting initial READY immediately without waiting on _lifecycleLock.
                FailAllPendingWaitersLocked(
                    new IOException($"Worker process exited unexpectedly (exit code={exitCode?.ToString() ?? "unknown"})."));
            }
        }

        if (!isCurrent)
        {
            return;
        }

        _logger.Error("WorkerManager", $"Worker process (PID={host.ProcessId}) exited unexpectedly (exit code={exitCode?.ToString() ?? "unknown"}).");
        TriggerSessionFaultRecovery(generation, "Worker process exited unexpectedly");
    }

    private void TriggerSessionFaultRecovery(long generation, string reason)
    {
        lock (_stateLock)
        {
            if (_generation != generation || _manuallyStopped || _shuttingDown || _disposed)
            {
                return;
            }
            // Immediately fail in-flight READY/reload waiters so StartWorkerLockedAsync releases _lifecycleLock.
            FailAllPendingWaitersLocked(new IOException(reason));
        }

        _ = Task.Run(async () =>
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                bool stillCurrent;
                lock (_stateLock)
                {
                    stillCurrent = _generation == generation && !_manuallyStopped && !_shuttingDown && !_disposed;
                }

                if (!stillCurrent)
                {
                    return;
                }

                await CleanupCurrentSessionLockedAsync(terminateProcess: true).ConfigureAwait(false);
                SetState(WorkerState.Error);
                ScheduleAutoRestart();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    private void CancelInFlightStartup()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _startupCts;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void CancelPendingAutoRestart()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _restartCts;
            _restartCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void ScheduleAutoRestart()
    {
        CancelPendingAutoRestart();
        var restartCts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _restartCts = restartCts;
        }

        int attempt = ++_consecutiveFailures;
        double delaySec = Math.Min(15.0, Math.Pow(2, Math.Min(attempt - 1, 4)));
        _logger.Info("WorkerManager", $"Scheduling automatic worker restart #{attempt} in {delaySec:F1}s.");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySec), restartCts.Token).ConfigureAwait(false);
                await _lifecycleLock.WaitAsync(restartCts.Token).ConfigureAwait(false);
                try
                {
                    if (_manuallyStopped || _shuttingDown || _disposed || _state == WorkerState.Ready)
                    {
                        return;
                    }
                    await StartWorkerLockedAsync(restartCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _lifecycleLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by Stop/Restart/Shutdown.
            }
            catch (Exception ex)
            {
                _logger.Warning("WorkerManager", $"Automatic worker restart #{attempt} failed: {ex.GetType().Name}");
            }
        });
    }

    private void FailAllPendingWaitersLocked(Exception ex)
    {
        _initialReadyTcs?.TrySetException(ex);
        _initialReadyTcs = null;

        foreach (var kv in _pendingReloads)
        {
            kv.Value.TrySetException(ex);
        }
        _pendingReloads.Clear();
    }

    private void SetState(WorkerState newState)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _state != newState;
            _state = newState;
        }

        if (changed)
        {
            StateChanged?.Invoke(newState);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            ShutdownAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore errors during final disposal.
        }
        _lifecycleLock.Dispose();
    }
}
