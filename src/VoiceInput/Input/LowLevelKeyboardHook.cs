using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using VoiceInput.Native;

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
        RestoreCallback,
    }

    private readonly record struct DispatchItem(
        DispatchItemKind Kind,
        bool IsKeyDown,
        nuint ExtraInfo,
        long TimestampHns,
        Action? Callback);

    private sealed class ChannelRestoreScheduler(ChannelWriter<DispatchItem> writer) : IRestoreScheduler
    {
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            return new System.Threading.Timer(_ =>
            {
                writer.TryWrite(new DispatchItem(DispatchItemKind.RestoreCallback, false, 0, 0, callback));
            }, null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private readonly KeyboardHookStateMachine _stateMachine;
    private readonly AppLogger _logger;
    private readonly Action<long>? _onRawKeyDownArmed;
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
        Action<long>? onRawKeyDownArmed = null)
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
        return new LowLevelKeyboardHook(stateMachine, channel, logger, onRawKeyDownArmed);
    }

    public LowLevelKeyboardHook(KeyboardHookStateMachine stateMachine, AppLogger logger, Action<long>? onRawKeyDownArmed = null)
        : this(
            stateMachine,
            Channel.CreateUnbounded<DispatchItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            }),
            logger,
            onRawKeyDownArmed)
    {
    }

    private LowLevelKeyboardHook(
        KeyboardHookStateMachine stateMachine,
        Channel<DispatchItem> channel,
        AppLogger logger,
        Action<long>? onRawKeyDownArmed)
    {
        _stateMachine = stateMachine;
        _eventChannel = channel;
        _logger = logger;
        _onRawKeyDownArmed = onRawKeyDownArmed;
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
            int msg = unchecked((int)wParam);
            bool isDown = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
            bool isUp = msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP;

            if (isDown || isUp)
            {
                Win32.KBDLLHOOKSTRUCT* kb = (Win32.KBDLLHOOKSTRUCT*)lParam;
                if (kb->vkCode == Win32.VK_CAPITAL && kb->dwExtraInfo != Win32.SelfRestoreExtraInfoTag)
                {
                    long nowHns = QpcClock.GetTimestampHns();
                    if (isDown)
                    {
                        // Wait-free atomic hint so WASAPI retains first-syllable packets immediately.
                        _onRawKeyDownArmed?.Invoke(nowHns);
                    }
                    _eventChannel.Writer.TryWrite(new DispatchItem(
                        DispatchItemKind.KeyEvent,
                        isDown,
                        kb->dwExtraInfo,
                        nowHns,
                        null));
                }
            }
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (DispatchItem item in _eventChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (item.Kind == DispatchItemKind.RestoreCallback)
                    {
                        item.Callback?.Invoke();
                    }
                    else
                    {
                        _stateMachine.HandleKeyEvent(Win32.VK_CAPITAL, item.IsKeyDown, item.ExtraInfo, item.TimestampHns);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error("KeyboardHook", $"Keyboard event handler threw {ex.GetType().Name}.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void OnRestoreCapsLockRequested()
    {
        try
        {
            uint sent = SynthesizeCapsLockRestore();
            if (sent != 2)
            {
                _logger.Warning("KeyboardHook", $"CapsLock restore SendInput sent {sent}/2 events (winerror={Marshal.GetLastWin32Error()}).");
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
