using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Win32;
using VoiceInput.Audio;
using VoiceInput.Input;
using VoiceInput.Ipc;
using VoiceInput.Output;
using VoiceInput.Process;

namespace VoiceInput.Tray;

/// <summary>
/// Single-tray WinForms ApplicationContext owning the full front-end and worker lifecycle:
/// WorkerManager, WasapiAudioCapture, LowLevelKeyboardHook, TextOutputDispatcher, and NotifyIcon.
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly record struct QueuedOutput(ResultPayload Payload, ForegroundWindowInfo TargetWindow, long Generation);

    private readonly AppConfig _config;
    private readonly AppLogger _logger;
    private readonly SynchronizationContext _uiContext;
    private readonly TrayIconSet _icons;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _reloadHotwordsItem;
    private readonly ToolStripMenuItem _restartWorkerItem;
    private readonly ToolStripMenuItem _toggleWorkerItem;
    private readonly ToolStripMenuItem _openConfigItem;
    private readonly ToolStripMenuItem _exitItem;

    private readonly WorkerManager _worker;
    private readonly IForegroundWindowProvider _foregroundWindowProvider;
    private readonly WasapiAudioCapture _audioCapture;
    private readonly KeyboardHookStateMachine _keyboardStateMachine;
    private readonly LowLevelKeyboardHook _keyboardHook;
    private readonly TextOutputDispatcher _textOutput;

    private readonly Channel<QueuedOutput> _outputChannel;
    private readonly CancellationTokenSource _appCts = new();
    private readonly Task _outputTask;

    private uint _activeRecordingTaskId;
    private long _outputGeneration;
    private bool _hookReady;
    private bool _audioReady;
    private int _exiting;

    public TrayApplicationContext(AppConfig config, AppLogger logger)
    {
        _config = config;
        _logger = logger;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _icons = new TrayIconSet();

        _statusItem = new ToolStripMenuItem("Status: Starting") { Enabled = false };
        _reloadHotwordsItem = new ToolStripMenuItem("Reload Hotwords & Rules", null, OnReloadHotwordsClicked) { Enabled = false };
        _restartWorkerItem = new ToolStripMenuItem("Restart Worker", null, OnRestartWorkerClicked);
        _toggleWorkerItem = new ToolStripMenuItem("Stop Worker", null, OnToggleWorkerClicked);
        _openConfigItem = new ToolStripMenuItem("Open Config Folder", null, OnOpenConfigFolderClicked);
        _exitItem = new ToolStripMenuItem("Exit", null, OnExitClicked);

        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            _reloadHotwordsItem,
            _restartWorkerItem,
            _toggleWorkerItem,
            _openConfigItem,
            new ToolStripSeparator(),
            _exitItem,
        ]);

        _notifyIcon = new NotifyIcon
        {
            Icon = _icons.GetIcon(TrayStatus.Starting),
            Text = "Voice Input - Starting",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        _worker = new WorkerManager(_config, _logger);
        _foregroundWindowProvider = new Win32ForegroundWindowProvider();
        _textOutput = new TextOutputDispatcher(_config.Output, _logger, _foregroundWindowProvider);
        _audioCapture = new WasapiAudioCapture(
            _config.Hotkey.HoldThresholdSec,
            OnAudioChunkReady,
            _logger,
            onSessionFinished: OnAudioSessionFinalized);

        _keyboardHook = LowLevelKeyboardHook.Create(
            _config.Hotkey.HoldThresholdSec,
            _logger,
            _audioCapture.ArmCaptureFromHook,
            _foregroundWindowProvider);
        _keyboardStateMachine = _keyboardHook.StateMachine;

        _outputChannel = Channel.CreateUnbounded<QueuedOutput>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _outputTask = Task.Run(() => OutputDispatchLoopAsync(_appCts.Token), CancellationToken.None);

        _worker.StateChanged += OnWorkerStateChanged;
        _worker.ResultReceived += OnWorkerResultReceived;
        _worker.ErrorReceived += OnWorkerErrorReceived;
        _audioCapture.CaptureAvailabilityChanged += OnCaptureAvailabilityChanged;

        _keyboardStateMachine.RecordingStarted += OnRecordingStarted;
        _keyboardStateMachine.RecordingCancelled += OnRecordingCancelled;
        _keyboardStateMachine.RecordingFinished += OnRecordingFinished;

        SystemEvents.SessionEnding += OnSessionEnding;

        StartSubsystems();
    }

    private void StartSubsystems()
    {
        try
        {
            _audioCapture.Start();
            _keyboardHook.Start();
            Volatile.Write(ref _hookReady, true);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _hookReady, false);
            _logger.Error("TrayApp", $"Failed to initialize front-end subsystems ({ex.GetType().Name}).");
            UpdateTrayUi(TrayStatus.Error);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _worker.StartAsync(_appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning("TrayApp", $"Initial worker startup did not succeed: {ex.GetType().Name}");
            }
        });
    }

    private void OnCaptureAvailabilityChanged(bool open)
    {
        Volatile.Write(ref _audioReady, open);
        RefreshTrayStatus();
    }

    private void OnAudioChunkReady(uint taskId, byte[] pcmBytes)
    {
        if (!_worker.TrySendAudioChunk(taskId, pcmBytes) &&
            Interlocked.CompareExchange(ref _activeRecordingTaskId, 0, taskId) == taskId)
        {
            // Cancel capture asynchronously outside _audioCapture's session lock without affecting newer tasks.
            _ = Task.Run(() =>
            {
                _ = _audioCapture.CancelRecordingForTask(taskId);
                RefreshTrayStatus();
            });
        }
    }

    /// <summary>
    /// Invoked strictly serialized inside WasapiAudioCapture's session lock so FINAL/CANCEL for task N
    /// is always enqueued onto WorkerManager's single-writer queue before any AUDIO_CHUNK of task N+1.
    /// </summary>
    private void OnAudioSessionFinalized(AudioFinishResult finished)
    {
        if (finished.TaskId == 0)
        {
            return;
        }

        if (finished.TotalSamples > 0)
        {
            if (!_worker.TrySendFinal(finished.TaskId))
            {
                RefreshTrayStatus();
            }
        }
        else if (finished.EmittedAnyChunk)
        {
            _ = _worker.TrySendCancel(finished.TaskId);
            RefreshTrayStatus();
        }
        else
        {
            RefreshTrayStatus();
        }
    }

    private void OnRecordingStarted(long startHns)
    {
        if (_worker.State != WorkerState.Ready || !Volatile.Read(ref _audioReady))
        {
            _audioCapture.ClearArmedCapture();
            _logger.Info("TrayApp", $"Ignored hotkey while worker={_worker.State}, audioReady={Volatile.Read(ref _audioReady)}.");
            return;
        }

        uint taskId = _worker.AllocateTaskId();
        Volatile.Write(ref _activeRecordingTaskId, taskId);
        _audioCapture.BeginRecording(taskId, startHns);
        UpdateTrayUi(TrayStatus.Recording);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string fg = _foregroundWindowProvider.GetForegroundProcessNameOrNone();
            _logger.Debug("TrayApp", $"RecordingStarted taskId={taskId} fg={fg}");
        }
    }

    private void OnRecordingCancelled(long endHns)
    {
        Volatile.Write(ref _activeRecordingTaskId, 0);
        AudioCancelResult cancelled = _audioCapture.CancelRecording();
        if (cancelled.TaskId != 0 && cancelled.HadEmittedChunk)
        {
            _ = _worker.TrySendCancel(cancelled.TaskId);
        }
        RefreshTrayStatus();
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string fg = _foregroundWindowProvider.GetForegroundProcessNameOrNone();
            _logger.Debug(
                "TrayApp",
                $"RecordingCancelled taskId={cancelled.TaskId} emittedChunk={cancelled.HadEmittedChunk} fg={fg}");
        }
    }

    private void OnRecordingFinished(long endHns)
    {
        uint taskId = Interlocked.Exchange(ref _activeRecordingTaskId, 0);
        if (taskId == 0)
        {
            _audioCapture.ClearArmedCapture();
            RefreshTrayStatus();
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string fg = _foregroundWindowProvider.GetForegroundProcessNameOrNone();
                _logger.Debug("TrayApp", $"RecordingFinished taskId=0 totalSamples=0 emittedChunk=False fg={fg}");
            }
            return;
        }

        UpdateTrayUi(TrayStatus.Processing);

        Task<AudioFinishResult> finishTask = _audioCapture.FinishRecordingAsync(taskId, endHns);
        string? finishFg = _logger.IsEnabled(LogLevel.Debug)
            ? _foregroundWindowProvider.GetForegroundProcessNameOrNone()
            : null;

        _ = finishTask.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                _logger.Warning("TrayApp", $"Failed to finalize audio session: {t.Exception?.InnerException?.GetType().Name ?? "Unknown"}");
            }
            else if (t.IsCompletedSuccessfully && _logger.IsEnabled(LogLevel.Debug))
            {
                AudioFinishResult finished = t.Result;
                string fg = finishFg ?? _foregroundWindowProvider.GetForegroundProcessNameOrNone();
                _logger.Debug(
                    "TrayApp",
                    $"RecordingFinished taskId={taskId} totalSamples={finished.TotalSamples} emittedChunk={finished.EmittedAnyChunk} fg={fg}");
            }
            RefreshTrayStatus();
        }, TaskScheduler.Default);
    }

    private void OnWorkerStateChanged(WorkerState state)
    {
        if (state != WorkerState.Ready)
        {
            Interlocked.Increment(ref _outputGeneration);
            Volatile.Write(ref _activeRecordingTaskId, 0);
            _ = _audioCapture.CancelRecording();
            _keyboardStateMachine.Reset();
        }
        RefreshTrayStatus();
    }

    private void OnWorkerErrorReceived(uint taskId, ErrorPayload error)
    {
        if (taskId != 0 && taskId < 0x80000000U &&
            Interlocked.CompareExchange(ref _activeRecordingTaskId, 0, taskId) == taskId)
        {
            _ = _audioCapture.CancelRecordingForTask(taskId);
        }
        RefreshTrayStatus();
    }

    private void OnWorkerResultReceived(WorkerResultEvent ev)
    {
        // Capture foreground window immediately upon RESULT receipt and bind to current generation.
        ForegroundWindowInfo targetWindow = _textOutput.CaptureForegroundWindow();
        long gen = Volatile.Read(ref _outputGeneration);
        _outputChannel.Writer.TryWrite(new QueuedOutput(ev.Payload, targetWindow, gen));
        RefreshTrayStatus();
    }

    private async Task OutputDispatchLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (QueuedOutput item in _outputChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (item.Generation != Volatile.Read(ref _outputGeneration) || Volatile.Read(ref _exiting) != 0)
                {
                    _logger.Info("TrayApp", "Discarded stale queued output after worker state change.");
                    continue;
                }

                try
                {
                    _textOutput.Dispatch(item.Payload, item.TargetWindow);
                }
                catch (Exception ex)
                {
                    _logger.Error("TrayApp", $"Text output dispatch failed: {ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void RefreshTrayStatus()
    {
        TrayStatus status;
        if (!Volatile.Read(ref _hookReady))
        {
            status = TrayStatus.Error;
        }
        else
        {
            status = _worker.State switch
            {
                WorkerState.Starting => TrayStatus.Starting,
                WorkerState.Stopped => TrayStatus.Stopped,
                WorkerState.Error => TrayStatus.Error,
                WorkerState.Ready when !Volatile.Read(ref _audioReady) => TrayStatus.Error,
                WorkerState.Ready when _keyboardStateMachine.IsRecording && Volatile.Read(ref _activeRecordingTaskId) != 0 => TrayStatus.Recording,
                WorkerState.Ready when _worker.HasPendingProcessing => TrayStatus.Processing,
                WorkerState.Ready => TrayStatus.Ready,
                _ => TrayStatus.Error,
            };
        }

        UpdateTrayUi(status);
    }

    private void UpdateTrayUi(TrayStatus status)
    {
        if (Volatile.Read(ref _exiting) != 0)
        {
            return;
        }

        _uiContext.Post(_ =>
        {
            if (Volatile.Read(ref _exiting) != 0)
            {
                return;
            }

            string label = status switch
            {
                TrayStatus.Starting => "Starting",
                TrayStatus.Ready => "Ready",
                TrayStatus.Recording => "Recording",
                TrayStatus.Processing => "Processing",
                TrayStatus.Stopped => "Stopped",
                TrayStatus.Error => "Error",
                _ => "Unknown",
            };

            _notifyIcon.Icon = _icons.GetIcon(status);
            _notifyIcon.Text = $"Voice Input - {label}";
            _statusItem.Text = $"Status: {label}";
            _reloadHotwordsItem.Enabled = _worker.State == WorkerState.Ready;
            _toggleWorkerItem.Text = _worker.State == WorkerState.Stopped ? "Start Worker" : "Stop Worker";
        }, null);
    }

    private void OnReloadHotwordsClicked(object? sender, EventArgs e)
    {
        _reloadHotwordsItem.Enabled = false;
        _ = Task.Run(async () =>
        {
            try
            {
                await _worker.ReloadHotwordsAsync(_appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning("TrayApp", $"Reload hotwords failed ({ex.GetType().Name}).");
            }
            finally
            {
                RefreshTrayStatus();
            }
        });
    }

    private void OnRestartWorkerClicked(object? sender, EventArgs e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _worker.RestartAsync(_appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning("TrayApp", $"Restart worker failed: {ex.GetType().Name}");
            }
        });
    }

    private void OnToggleWorkerClicked(object? sender, EventArgs e)
    {
        bool shouldStart = _worker.State == WorkerState.Stopped;
        _ = Task.Run(async () =>
        {
            try
            {
                if (shouldStart)
                {
                    await _worker.StartAsync(_appCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await _worker.StopAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("TrayApp", $"Toggle worker failed: {ex.GetType().Name}");
            }
        });
    }

    private void OnOpenConfigFolderClicked(object? sender, EventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_config.BaseDirectory}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.Warning("TrayApp", $"Failed to open config folder: {ex.GetType().Name}");
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        BeginGracefulExit();
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        BeginGracefulExit();
    }

    private void BeginGracefulExit()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _outputGeneration);
        _logger.Info("TrayApp", "Exiting Voice Input gracefully.");
        SystemEvents.SessionEnding -= OnSessionEnding;
        _notifyIcon.Visible = false;

        _ = Task.Run(async () =>
        {
            try
            {
                _appCts.Cancel();
                _outputChannel.Writer.TryComplete();
                _keyboardHook.Dispose();
                _keyboardStateMachine.Dispose();
                _audioCapture.Dispose();
                await _worker.ShutdownAsync().ConfigureAwait(false);
                try { await _outputTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            }
            finally
            {
                _uiContext.Post(_ => ExitThread(), null);
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionEnding -= OnSessionEnding;
            _keyboardHook.Dispose();
            _keyboardStateMachine.Dispose();
            _audioCapture.Dispose();
            _worker.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _icons.Dispose();
            _appCts.Dispose();
        }
        base.Dispose(disposing);
    }
}
