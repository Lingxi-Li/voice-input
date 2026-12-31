using System.Diagnostics;

namespace VoiceInput.Input;

/// <summary>
/// Converts high-resolution QueryPerformanceCounter ticks to 100-nanosecond units
/// matching WASAPI IAudioCaptureClient::GetBuffer pu64QPCPosition.
/// </summary>
public static class QpcClock
{
    public const long TicksPerSecond = 10_000_000L;

    public static long GetTimestampHns()
    {
        long qpc = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        if (freq == TicksPerSecond)
        {
            return qpc;
        }

        // Split quotient and remainder to avoid 64-bit overflow at high uptimes.
        long wholeSeconds = qpc / freq;
        long remainder = qpc % freq;
        return wholeSeconds * TicksPerSecond + (remainder * TicksPerSecond) / freq;
    }
}

public interface IKeyStateProbe
{
    bool IsCapsLockDown();
}

public interface IRestoreScheduler
{
    IDisposable Schedule(TimeSpan delay, Action callback);
}

internal sealed class Win32KeyStateProbe : IKeyStateProbe
{
    public bool IsCapsLockDown() => (Native.Win32.GetAsyncKeyState(Native.Win32.VK_CAPITAL) & 0x8000) != 0;
}

internal sealed class ThreadingTimerScheduler : IRestoreScheduler
{
    public IDisposable Schedule(TimeSpan delay, Action callback)
    {
        return new System.Threading.Timer(_ => callback(), null, delay, Timeout.InfiniteTimeSpan);
    }
}

/// <summary>
/// Pure, deterministic CapsLock (VK_CAPITAL) hold-to-dictate state machine.
///
/// Key invariants:
/// - State-machine self-capture filtering checks SelfRestoreExtraInfoTag (never rejecting generic LLKHF_INJECTED);
///   LowLevelKeyboardHook layers a brief generation-scoped restore fallback window upstream for RDP re-injection.
/// - Short press (&lt; holdThresholdSec) cancels recording and preserves the OS CapsLock toggle.
/// - Long press (&gt;= holdThresholdSec) finishes recording and schedules a 50ms toggle restore.
/// - Parity tracking cleanly handles initial CapsLock ON/OFF and rapid re-presses inside the 50ms restore window.
/// - Periodic key-state polling recovers cleanly from missed KeyUp events (e.g., UAC/RDP focus transitions).
/// </summary>
public sealed class KeyboardHookStateMachine : IDisposable
{
    private readonly object _lock = new();
    private readonly long _holdThresholdHns;
    private readonly TimeSpan _restoreDelay;
    private readonly nuint _selfRestoreTag;
    private readonly IKeyStateProbe _keyStateProbe;
    private readonly IRestoreScheduler _restoreScheduler;
    private readonly long _missedKeyUpGraceHns;

    private bool _isRecording;
    private long _recordingStartHns;
    private bool _pendingRestoreParity;
    private long _restoreTimerToken;
    private IDisposable? _restoreTimer;
    private int _missedKeyUpConsecutiveUpPolls;
    private bool _disposed;

    public event Action<long>? RecordingStarted;
    public event Action<long>? RecordingCancelled;
    public event Action<long>? RecordingFinished;
    public event Action? RestoreCapsLockRequested;

    public bool IsRecording
    {
        get { lock (_lock) return _isRecording; }
    }

    public bool HasPendingRestore
    {
        get { lock (_lock) return _pendingRestoreParity; }
    }

    public KeyboardHookStateMachine(
        double holdThresholdSec = 0.3,
        int restoreDelayMs = 50,
        nuint? selfRestoreTag = null,
        IKeyStateProbe? keyStateProbe = null,
        IRestoreScheduler? restoreScheduler = null,
        int missedKeyUpGraceMs = 250)
    {
        if (holdThresholdSec <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(holdThresholdSec));
        }

        _holdThresholdHns = (long)Math.Round(holdThresholdSec * QpcClock.TicksPerSecond);
        _restoreDelay = TimeSpan.FromMilliseconds(Math.Max(1, restoreDelayMs));
        _selfRestoreTag = selfRestoreTag ?? Native.Win32.SelfRestoreExtraInfoTag;
        _keyStateProbe = keyStateProbe ?? new Win32KeyStateProbe();
        _restoreScheduler = restoreScheduler ?? new ThreadingTimerScheduler();
        _missedKeyUpGraceHns = Math.Max(0, missedKeyUpGraceMs) * 10_000L;
    }

    /// <summary>
    /// Processes a VK_CAPITAL event. Returns true if the event was handled by the state machine,
    /// or false if ignored (wrong key or self-synthesized restore tag).
    /// </summary>
    public bool HandleKeyEvent(uint vkCode, bool isKeyDown, nuint extraInfo, long timestampHns)
    {
        if (vkCode != Native.Win32.VK_CAPITAL)
        {
            return false;
        }

        // State-machine defense-in-depth: ignore our own dwExtraInfo tag without rejecting third-party injected events.
        if (extraInfo == _selfRestoreTag)
        {
            return false;
        }

        Action? toInvoke = null;

        lock (_lock)
        {
            if (_disposed)
            {
                return false;
            }

            if (isKeyDown)
            {
                if (_isRecording)
                {
                    // Ignore OS key auto-repeat while already holding VK_CAPITAL.
                    _missedKeyUpConsecutiveUpPolls = 0;
                    return true;
                }

                // Cancel any pending restore timer without changing _pendingRestoreParity,
                // because the physical toggle from this new KeyDown flips CapsLock directly.
                CancelRestoreTimerLocked();

                _isRecording = true;
                _recordingStartHns = timestampHns;
                _missedKeyUpConsecutiveUpPolls = 0;
                toInvoke = () => RecordingStarted?.Invoke(timestampHns);
            }
            else
            {
                if (!_isRecording)
                {
                    return true;
                }

                _isRecording = false;
                _missedKeyUpConsecutiveUpPolls = 0;
                long elapsedHns = Math.Max(0L, timestampHns - _recordingStartHns);

                if (elapsedHns < _holdThresholdHns)
                {
                    // Short press keeps its own OS toggle; if a prior long-press restore was deferred
                    // across a rapid re-press, schedule it now so net toggle parity stays exact.
                    if (_pendingRestoreParity)
                    {
                        ScheduleRestoreTimerLocked();
                    }

                    toInvoke = () => RecordingCancelled?.Invoke(timestampHns);
                }
                else
                {
                    // Long press owes one undo toggle (mod 2 across rapid re-presses).
                    _pendingRestoreParity = !_pendingRestoreParity;
                    if (_pendingRestoreParity)
                    {
                        ScheduleRestoreTimerLocked();
                    }

                    toInvoke = () => RecordingFinished?.Invoke(timestampHns);
                }
            }
        }

        toInvoke?.Invoke();
        return true;
    }

    /// <summary>
    /// Checks whether a KeyUp event was missed while in the Recording state.
    /// Requires 2 consecutive polls reporting VK_CAPITAL is up after the initial grace period.
    /// </summary>
    public bool PollMissedKeyUp(long nowHns)
    {
        bool recovered = false;

        lock (_lock)
        {
            if (_disposed || !_isRecording)
            {
                _missedKeyUpConsecutiveUpPolls = 0;
                return false;
            }

            if (nowHns - _recordingStartHns < _missedKeyUpGraceHns)
            {
                return false;
            }

            if (_keyStateProbe.IsCapsLockDown())
            {
                _missedKeyUpConsecutiveUpPolls = 0;
                return false;
            }

            _missedKeyUpConsecutiveUpPolls++;
            if (_missedKeyUpConsecutiveUpPolls < 2)
            {
                return false;
            }

            // Missed KeyUp confirmed: reset state safely without synthesizing unexpected keystrokes.
            _isRecording = false;
            _missedKeyUpConsecutiveUpPolls = 0;
            _pendingRestoreParity = false;
            CancelRestoreTimerLocked();
            recovered = true;
        }

        if (recovered)
        {
            RecordingCancelled?.Invoke(nowHns);
        }

        return recovered;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _isRecording = false;
            _missedKeyUpConsecutiveUpPolls = 0;
            _pendingRestoreParity = false;
            CancelRestoreTimerLocked();
        }
    }

    private void ScheduleRestoreTimerLocked()
    {
        CancelRestoreTimerLocked();
        long token = ++_restoreTimerToken;
        _restoreTimer = _restoreScheduler.Schedule(_restoreDelay, () => OnRestoreTimerFired(token));
    }

    private void CancelRestoreTimerLocked()
    {
        _restoreTimerToken++;
        _restoreTimer?.Dispose();
        _restoreTimer = null;
    }

    private void OnRestoreTimerFired(long token)
    {
        bool shouldSynthesize;
        lock (_lock)
        {
            if (_disposed || token != _restoreTimerToken || _isRecording || !_pendingRestoreParity)
            {
                return;
            }

            // If VK_CAPITAL is already physically down again (KeyDown still in flight),
            // preserve _pendingRestoreParity without synthesizing an interrupting KeyUp.
            if (_keyStateProbe.IsCapsLockDown())
            {
                _restoreTimer?.Dispose();
                _restoreTimer = null;
                return;
            }

            _pendingRestoreParity = false;
            _restoreTimer?.Dispose();
            _restoreTimer = null;
            shouldSynthesize = true;
        }

        if (shouldSynthesize)
        {
            RestoreCapsLockRequested?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _isRecording = false;
            _pendingRestoreParity = false;
            CancelRestoreTimerLocked();
        }
    }
}
