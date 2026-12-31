using VoiceInput.Native;

namespace VoiceInput.Input;

/// <summary>
/// Outcome of checking an incoming VK_CAPITAL low-level hook event for self-capture suppression.
/// </summary>
public enum RestoreSuppressionResult : byte
{
    NotSuppressed = 0,
    SuppressedBySelfTag = 1,
    SuppressedByFallback = 2,
}

/// <summary>
/// Lock-free, deterministic self-capture filter for synthesized VK_CAPITAL restore events.
///
/// Primary mechanism: any VK_CAPITAL event carrying SelfRestoreExtraInfoTag is always suppressed.
/// Fallback mechanism: strictly around our own restore SendInput call, a narrow generation-scoped
/// single-pair (Down -> Up) window suppresses rewritten LLKHF_INJECTED events when remote desktop
/// clients (such as mstsc.exe / msrdc.exe) overwrite dwExtraInfo on re-injection, without broadly
/// blocking injected keys or coupling to any third-party tool.
/// </summary>
public sealed class RestoreSelfCaptureFilter
{
    public const int DefaultInitialTtlMs = 80;
    public const int DefaultPostReturnGraceMs = 30;
    public const int DefaultUpDeadlineAfterDownMs = 50;

    private const long HnsPerMs = 10_000L;
    private const long StateArmed = -1L;
    private const long StateClosed = -2L;

    private sealed class SynthesisWindow(long generation, long startHns, long armedDeadlineOffsetHns)
    {
        public readonly long Generation = generation;
        public readonly long StartHns = startHns;
        public long ArmedDeadlineOffsetHns = armedDeadlineOffsetHns;
        public long State = StateArmed;

        public void TightenArmedDeadlineOffset(long newDeadlineOffsetHns)
        {
            while (true)
            {
                long current = Volatile.Read(ref ArmedDeadlineOffsetHns);
                if (newDeadlineOffsetHns >= current)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref ArmedDeadlineOffsetHns, newDeadlineOffsetHns, current) == current)
                {
                    return;
                }
            }
        }

        public void Close()
        {
            Interlocked.Exchange(ref State, StateClosed);
        }
    }

    private readonly Func<long> _getTimestampHns;
    private readonly nuint _selfRestoreTag;
    private readonly long _initialTtlHns;
    private readonly long _postReturnGraceHns;
    private readonly long _upDeadlineAfterDownHns;

    private long _nextGeneration;
    private SynthesisWindow? _activeWindow;

    public RestoreSelfCaptureFilter(
        Func<long>? getTimestampHns = null,
        nuint? selfRestoreTag = null,
        int initialTtlMs = DefaultInitialTtlMs,
        int postReturnGraceMs = DefaultPostReturnGraceMs,
        int upDeadlineAfterDownMs = DefaultUpDeadlineAfterDownMs)
    {
        if (initialTtlMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTtlMs));
        }

        if (postReturnGraceMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(postReturnGraceMs));
        }

        if (upDeadlineAfterDownMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(upDeadlineAfterDownMs));
        }

        _getTimestampHns = getTimestampHns ?? QpcClock.GetTimestampHns;
        _selfRestoreTag = selfRestoreTag ?? Win32.SelfRestoreExtraInfoTag;
        _initialTtlHns = initialTtlMs * HnsPerMs;
        _postReturnGraceHns = postReturnGraceMs * HnsPerMs;
        _upDeadlineAfterDownHns = upDeadlineAfterDownMs * HnsPerMs;
    }

    internal bool HasActiveFallbackWindow
    {
        get
        {
            SynthesisWindow? current = Volatile.Read(ref _activeWindow);
            return current is not null && Volatile.Read(ref current.State) != StateClosed;
        }
    }

    internal bool IsGenerationActive(long generation)
    {
        SynthesisWindow? current = Volatile.Read(ref _activeWindow);
        return current is not null &&
            current.Generation == generation &&
            Volatile.Read(ref current.State) != StateClosed;
    }

    /// <summary>
    /// Arms a new generation-scoped fallback window immediately before invoking SendInput
    /// for a synthesized VK_CAPITAL restore. Never holds any lock across SendInput.
    /// </summary>
    public long BeginRestoreSynthesis()
    {
        long nowHns = _getTimestampHns();
        long gen = Interlocked.Increment(ref _nextGeneration);
        var window = new SynthesisWindow(gen, nowHns, _initialTtlHns);

        while (true)
        {
            if (Volatile.Read(ref _nextGeneration) != gen)
            {
                window.Close();
                return gen;
            }

            SynthesisWindow? previous = Volatile.Read(ref _activeWindow);
            if (previous is not null && previous.Generation > gen)
            {
                window.Close();
                return gen;
            }

            if (Interlocked.CompareExchange(ref _activeWindow, window, previous) == previous)
            {
                previous?.Close();

                if (Volatile.Read(ref _nextGeneration) != gen)
                {
                    window.Close();
                    Interlocked.CompareExchange(ref _activeWindow, null, window);
                }

                return gen;
            }
        }
    }

    /// <summary>
    /// Tightens the armed TTL for the specified generation to the short post-return grace window
    /// after SendInput returns. Guarded by generation so it never modifies a newer synthesis.
    /// </summary>
    public void CompleteRestoreSynthesis(long generation)
    {
        SynthesisWindow? current = Volatile.Read(ref _activeWindow);
        if (current is null || current.Generation != generation)
        {
            return;
        }

        long nowHns = _getTimestampHns();
        long elapsedHns = nowHns >= current.StartHns ? SaturatingDeltaNonNegative(nowHns, current.StartHns) : 0L;
        long postReturnOffsetHns = AddSaturating(elapsedHns, _postReturnGraceHns);
        current.TightenArmedDeadlineOffset(postReturnOffsetHns);

        // If SendInput was preempted beyond the initial TTL, clean up an untouched Armed window immediately.
        if (elapsedHns > Volatile.Read(ref current.ArmedDeadlineOffsetHns) &&
            Interlocked.CompareExchange(ref current.State, StateClosed, StateArmed) == StateArmed)
        {
            Interlocked.CompareExchange(ref _activeWindow, null, current);
        }
    }

    /// <summary>
    /// Immediately cancels the fallback window for the specified generation (e.g., when SendInput
    /// delivered 0 events or threw). Guarded by generation so it never clobbers a newer synthesis.
    /// </summary>
    public void CancelRestoreSynthesis(long generation)
    {
        SynthesisWindow? current = Volatile.Read(ref _activeWindow);
        if (current is null || current.Generation != generation)
        {
            return;
        }

        current.Close();
        Interlocked.CompareExchange(ref _activeWindow, null, current);
    }

    public RestoreSuppressionResult TrySuppressEvent(bool isKeyDown, uint flags, nuint extraInfo)
    {
        return TrySuppressEvent(isKeyDown, flags, extraInfo, _getTimestampHns());
    }

    /// <summary>
    /// Wait-free, zero-allocation hook-thread check for whether a VK_CAPITAL event is self-synthesized.
    /// Must run before audio arming and channel enqueue.
    /// </summary>
    public RestoreSuppressionResult TrySuppressEvent(bool isKeyDown, uint flags, nuint extraInfo, long nowHns)
    {
        // Primary check: our own dwExtraInfo tag is always suppressed.
        // Do NOT disarm the fallback window here so both LIFO hook orders work seamlessly:
        // - mstsc ahead of VoiceInput: selfTag never arrives; rewritten LLKHF_INJECTED pair is suppressed by fallback.
        // - VoiceInput ahead of mstsc: selfTag pair arrives first, and any subsequent rewritten LLKHF_INJECTED pair
        //   within the brief post-return grace is also suppressed by fallback.
        if (extraInfo == _selfRestoreTag)
        {
            return RestoreSuppressionResult.SuppressedBySelfTag;
        }

        // Physical non-injected events are never suppressed by fallback.
        // A physical KeyDown stamped on or after StartHns immediately disarms any stale fallback window.
        if ((flags & Win32.LLKHF_INJECTED) == 0)
        {
            if (isKeyDown)
            {
                SynthesisWindow? stale = Volatile.Read(ref _activeWindow);
                if (stale is not null && nowHns >= stale.StartHns)
                {
                    stale.Close();
                    Interlocked.CompareExchange(ref _activeWindow, null, stale);
                }
            }

            return RestoreSuppressionResult.NotSuppressed;
        }

        SynthesisWindow? current = Volatile.Read(ref _activeWindow);
        if (current is null)
        {
            return RestoreSuppressionResult.NotSuppressed;
        }

        // An event timestamped before BeginRestoreSynthesis could not have been caused by this synthesis;
        // pass it through without consuming or mutating the window.
        if (nowHns < current.StartHns)
        {
            return RestoreSuppressionResult.NotSuppressed;
        }

        long elapsedHns = SaturatingDeltaNonNegative(nowHns, current.StartHns);

        while (true)
        {
            long state = Volatile.Read(ref current.State);

            if (state == StateClosed)
            {
                Interlocked.CompareExchange(ref _activeWindow, null, current);
                return RestoreSuppressionResult.NotSuppressed;
            }

            if (state == StateArmed)
            {
                long armedDeadlineOffsetHns = Volatile.Read(ref current.ArmedDeadlineOffsetHns);
                if (elapsedHns > armedDeadlineOffsetHns)
                {
                    if (Interlocked.CompareExchange(ref current.State, StateClosed, StateArmed) == StateArmed)
                    {
                        Interlocked.CompareExchange(ref _activeWindow, null, current);
                        return RestoreSuppressionResult.NotSuppressed;
                    }

                    continue;
                }

                if (!isKeyDown)
                {
                    // Stray KeyUp while Armed must not blindly consume the pending Down->Up pair.
                    return RestoreSuppressionResult.NotSuppressed;
                }

                long upDeadlineOffsetHns = AddSaturating(elapsedHns, _upDeadlineAfterDownHns);
                if (Interlocked.CompareExchange(ref current.State, upDeadlineOffsetHns, StateArmed) == StateArmed)
                {
                    return RestoreSuppressionResult.SuppressedByFallback;
                }

                continue;
            }

            // state >= 0: DownConsumed, holding the Up deadline offset relative to StartHns in 100-ns ticks.
            if (elapsedHns > state)
            {
                if (Interlocked.CompareExchange(ref current.State, StateClosed, state) == state)
                {
                    Interlocked.CompareExchange(ref _activeWindow, null, current);
                    return RestoreSuppressionResult.NotSuppressed;
                }

                continue;
            }

            if (!isKeyDown)
            {
                if (Interlocked.CompareExchange(ref current.State, StateClosed, state) == state)
                {
                    Interlocked.CompareExchange(ref _activeWindow, null, current);
                    return RestoreSuppressionResult.SuppressedByFallback;
                }

                continue;
            }

            // Second KeyDown while waiting for KeyUp (e.g., auto-repeat or genuine injected hold collision):
            // disarm immediately and pass through so an auto-repeating user hold is not swallowed.
            if (Interlocked.CompareExchange(ref current.State, StateClosed, state) == state)
            {
                Interlocked.CompareExchange(ref _activeWindow, null, current);
                return RestoreSuppressionResult.NotSuppressed;
            }
        }
    }

    private static long SaturatingDeltaNonNegative(long nowHns, long startHns)
    {
        ulong diff = unchecked((ulong)nowHns - (ulong)startHns);
        return diff > (ulong)long.MaxValue ? long.MaxValue : (long)diff;
    }

    private static long AddSaturating(long value, long delta)
    {
        if (delta <= 0)
        {
            return value;
        }

        return value > long.MaxValue - delta ? long.MaxValue : value + delta;
    }
}
