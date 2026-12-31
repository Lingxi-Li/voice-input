using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using VoiceInput.Native;
using VoiceInput.Output;

namespace VoiceInput.Input;

/// <summary>
/// Dedicated-thread Win32 WH_KEYBOARD_LL hook monitoring logical VK_CAPITAL only.
/// Always invokes CallNextHookEx (non-blocking) and performs zero I/O or locks on the hook thread.
/// </summary>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private enum DispatchItemKind : byte
    {
        KeyEvent,
        DiagnosticSelfTagEvent,
        RestoreCallback,
    }

    private readonly record struct DispatchItem(
        DispatchItemKind Kind,
        bool IsKeyDown,
        uint ScanCode,
        uint Flags,
        nuint ExtraInfo,
        long TimestampHns,
        Action? Callback);

    private sealed class ChannelRestoreScheduler(ChannelWriter<DispatchItem> writer) : IRestoreScheduler
    {
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            return new System.Threading.Timer(_ =>
            {
                writer.TryWrite(new DispatchItem(DispatchItemKind.RestoreCallback, false, 0, 0, 0, 0, callback));
            }, null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private readonly KeyboardHookStateMachine _stateMachine;
    private readonly AppLogger _logger;
    private readonly Action<long>? _onRawKeyDownArmed;
    private readonly IForegroundWindowProvider _foregroundWindowProvider;
    private readonly Func<uint> _synthesizeCapsLockRestore;
    private readonly Channel<DispatchItem> _eventChannel;
    private readonly Win32.LowLevelKeyboardProc _hookProcDelegate;
    private readonly CancellationTokenSource _cts = new();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookHandle;
    private Task? _dispatchTask;
    private System.Threading.Timer? _watchdogTimer;
    private bool _disposed;

    public KeyboardHookStateMachine StateMachine => _stateMachine;

    public static LowLevelKeyboardHook Create(
        double holdThresholdSec,
        AppLogger logger,
        Action<long>? onRawKeyDownArmed = null,
        IForegroundWindowProvider? foregroundWindowProvider = null)
    {
        var channel = Channel.CreateUnbounded<DispatchItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        var stateMachine = new KeyboardHookStateMachine(
            holdThresholdSec,
            restoreScheduler: new ChannelRestoreScheduler(channel.Writer));
        return new LowLevelKeyboardHook(
            stateMachine,
            channel,
            logger,
            onRawKeyDownArmed,
            foregroundWindowProvider,
            synthesizeCapsLockRestore: null);
    }

    public LowLevelKeyboardHook(
        KeyboardHookStateMachine stateMachine,
        AppLogger logger,
        Action<long>? onRawKeyDownArmed = null,
        IForegroundWindowProvider? foregroundWindowProvider = null)
        : this(
            stateMachine,
            Channel.CreateUnbounded<DispatchItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            }),
            logger,
            onRawKeyDownArmed,
            foregroundWindowProvider,
            synthesizeCapsLockRestore: null)
    {
    }

    internal LowLevelKeyboardHook(
        KeyboardHookStateMachine stateMachine,
        AppLogger logger,
        Action<long>? onRawKeyDownArmed,
        IForegroundWindowProvider? foregroundWindowProvider,
        Func<uint>? synthesizeCapsLockRestore)
        : this(
            stateMachine,
            Channel.CreateUnbounded<DispatchItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            }),
            logger,
            onRawKeyDownArmed,
            foregroundWindowProvider,
            synthesizeCapsLockRestore)
    {
    }

    private LowLevelKeyboardHook(
        KeyboardHookStateMachine stateMachine,
        Channel<DispatchItem> channel,
        AppLogger logger,
        Action<long>? onRawKeyDownArmed,
        IForegroundWindowProvider? foregroundWindowProvider,
        Func<uint>? synthesizeCapsLockRestore)
    {
        _stateMachine = stateMachine;
        _eventChannel = channel;
        _logger = logger;
        _onRawKeyDownArmed = onRawKeyDownArmed;
        _foregroundWindowProvider = foregroundWindowProvider ?? new Win32ForegroundWindowProvider();
        _synthesizeCapsLockRestore = synthesizeCapsLockRestore ?? SynthesizeCapsLockRestore;
        _hookProcDelegate = HookCallback;

        _stateMachine.RestoreCapsLockRequested += OnRestoreCapsLockRequested;
    }

    public void Start()
    {
        if (_hookThread is not null)
        {
            return;
        }

        _dispatchTask = Task.Run(() => DispatchLoopAsync(_cts.Token), CancellationToken.None);

        var started = new ManualResetEventSlim(false);
        Exception? startError = null;

        _hookThread = new Thread(() =>
        {
            _hookThreadId = Win32.GetCurrentThreadId();
            IntPtr hMod = Win32.GetModuleHandleW(null);
            _hookHandle = Win32.SetWindowsHookExW(Win32.WH_KEYBOARD_LL, _hookProcDelegate, hMod, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                startError = new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookExW(WH_KEYBOARD_LL) failed.");
                started.Set();
                return;
            }

            started.Set();

            // Dedicated Win32 message pump required for WH_KEYBOARD_LL delivery.
            while (Win32.GetMessageW(out _, IntPtr.Zero, 0, 0) > 0)
            {
            }

            if (_hookHandle != IntPtr.Zero)
            {
                Win32.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
        })
        {
            IsBackground = true,
            Name = "voice-input-kbd-hook",
        };

        _hookThread.Start();
        started.Wait();
        started.Dispose();

        if (startError is not null)
        {
            throw startError;
        }

        // Poll every 250ms to detect and recover cleanly if a KeyUp event was swallowed (UAC/RDP/lock).
        _watchdogTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                if (_stateMachine.PollMissedKeyUp(QpcClock.GetTimestampHns()))
                {
                    _logger.Warning("KeyboardHook", "Recovered from missed VK_CAPITAL KeyUp event.");
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("KeyboardHook", $"Missed-KeyUp watchdog error: {ex.GetType().Name}");
            }
        }, null, 250, 250);

        _logger.Info("KeyboardHook", "WH_KEYBOARD_LL hook started for logical VK_CAPITAL.");
    }

    private unsafe IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == Win32.HC_ACTION && lParam != IntPtr.Zero)
        {
            HandleHookNotification(nCode, unchecked((int)wParam), in *(Win32.KBDLLHOOKSTRUCT*)lParam);
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    /// <summary>
    /// Hook-thread entry point: filters strictly for VK_CAPITAL and performs zero I/O, locks,
    /// or Win32 foreground queries.
    /// </summary>
    internal void HandleHookNotification(int nCode, int msg, in Win32.KBDLLHOOKSTRUCT kb, long? timestampHns = null)
    {
        if (nCode != Win32.HC_ACTION)
        {
            return;
        }

        bool isDown = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
        bool isUp = msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP;
        if (!isDown && !isUp)
        {
            return;
        }

        if (kb.vkCode != Win32.VK_CAPITAL)
        {
            return;
        }

        if (kb.dwExtraInfo == Win32.SelfRestoreExtraInfoTag)
        {
            // Never arm audio or forward self-tagged events to the state machine.
            // Enqueue off-thread diagnostic logging only when DEBUG level is enabled.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _eventChannel.Writer.TryWrite(new DispatchItem(
                    DispatchItemKind.DiagnosticSelfTagEvent,
                    isDown,
                    kb.scanCode,
                    kb.flags,
                    kb.dwExtraInfo,
                    0,
                    null));
            }
            return;
        }

        long nowHns = timestampHns ?? QpcClock.GetTimestampHns();
        if (isDown)
        {
            // Wait-free atomic hint so WASAPI retains first-syllable packets immediately.
            _onRawKeyDownArmed?.Invoke(nowHns);
        }

        _eventChannel.Writer.TryWrite(new DispatchItem(
            DispatchItemKind.KeyEvent,
            isDown,
            kb.scanCode,
            kb.flags,
            kb.dwExtraInfo,
            nowHns,
            null));
    }

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (DispatchItem item in _eventChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ProcessDispatchItem(in item);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    internal int DrainPendingItemsForTests()
    {
        int processed = 0;
        while (_eventChannel.Reader.TryRead(out DispatchItem item))
        {
            ProcessDispatchItem(in item);
            processed++;
        }
        return processed;
    }

    private void ProcessDispatchItem(in DispatchItem item)
    {
        try
        {
            switch (item.Kind)
            {
                case DispatchItemKind.RestoreCallback:
                    item.Callback?.Invoke();
                    break;

                case DispatchItemKind.DiagnosticSelfTagEvent:
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        LogKeyEventDebug(in item, isSelfTag: true);
                    }
                    break;

                case DispatchItemKind.KeyEvent:
                    _stateMachine.HandleKeyEvent(Win32.VK_CAPITAL, item.IsKeyDown, item.ExtraInfo, item.TimestampHns);
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        LogKeyEventDebug(in item, isSelfTag: false);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Error("KeyboardHook", $"Keyboard event handler threw {ex.GetType().Name}.");
        }
    }

    private void LogKeyEventDebug(in DispatchItem item, bool isSelfTag)
    {
        string dir = item.IsKeyDown ? "Down" : "Up";
        bool injected = (item.Flags & (Win32.LLKHF_INJECTED | Win32.LLKHF_LOWER_IL_INJECTED)) != 0;
        string fg = _foregroundWindowProvider.GetForegroundProcessNameOrNone();
        _logger.Debug(
            "KeyboardHook",
            $"VK_CAPITAL dir={dir} scan=0x{item.ScanCode:X2} flags=0x{item.Flags:X2} injected={injected} extraInfo=0x{item.ExtraInfo:X} selfTag={isSelfTag} fg={fg}");
    }

    private void OnRestoreCapsLockRequested()
    {
        try
        {
            uint sent = _synthesizeCapsLockRestore();
            int winError = sent != 2 ? Marshal.GetLastWin32Error() : 0;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string fg = _foregroundWindowProvider.GetForegroundProcessNameOrNone();
                _logger.Debug(
                    "KeyboardHook",
                    $"Synthesizing VK_CAPITAL restore (tag=0x{Win32.SelfRestoreExtraInfoTag:X}, fg={fg}, sent={sent}/2)");
            }

            if (sent != 2)
            {
                _logger.Warning("KeyboardHook", $"CapsLock restore SendInput sent {sent}/2 events (winerror={winError}).");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("KeyboardHook", $"CapsLock restore failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Synthesizes VK_CAPITAL Down+Up with pynput-compatible scan code semantics (no KEYEVENTF_SCANCODE),
    /// tagged exclusively with SelfRestoreExtraInfoTag to prevent self-capture.
    /// </summary>
    public static uint SynthesizeCapsLockRestore()
    {
        Win32.INPUT[] inputs = BuildCapsLockRestoreInputs(Win32.SelfRestoreExtraInfoTag);
        return Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    internal static Win32.INPUT[] BuildCapsLockRestoreInputs(nuint extraInfoTag)
    {
        ushort scan = (ushort)Win32.MapVirtualKeyW(Win32.VK_CAPITAL, Win32.MAPVK_VK_TO_VSC);
        return
        [
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT
                    {
                        wVk = Win32.VK_CAPITAL,
                        wScan = scan,
                        dwFlags = 0,
                        time = 0,
                        dwExtraInfo = extraInfoTag,
                    },
                },
            },
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT
                    {
                        wVk = Win32.VK_CAPITAL,
                        wScan = scan,
                        dwFlags = Win32.KEYEVENTF_KEYUP,
                        time = 0,
                        dwExtraInfo = extraInfoTag,
                    },
                },
            },
        ];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _stateMachine.RestoreCapsLockRequested -= OnRestoreCapsLockRequested;
        _watchdogTimer?.Dispose();
        _watchdogTimer = null;

        _eventChannel.Writer.TryComplete();
        _cts.Cancel();

        uint threadId = _hookThreadId;
        if (threadId != 0)
        {
            Win32.PostThreadMessageW(threadId, Win32.WM_QUIT, 0, 0);
        }

        if (_hookThread is not null && _hookThread.IsAlive)
        {
            _hookThread.Join(1000);
        }

        if (_dispatchTask is not null)
        {
            try { _dispatchTask.Wait(500); } catch { }
        }

        _cts.Dispose();
    }
}
