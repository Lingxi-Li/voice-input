using VoiceInput.Input;
using VoiceInput.Native;
using VoiceInput.Output;
using Xunit;

namespace VoiceInput.Tests;

public sealed class RestoreSelfCaptureFilterTests
{
    private const long Ms = 10_000L; // 1 ms in 100-ns QPC ticks
    private const nuint RdpForeignTag = 0x4321DCBAU;

    private sealed class FakeClock(long initialHns = 1_000 * Ms)
    {
        public long NowHns { get; set; } = initialHns;
        public long GetTimestampHns() => NowHns;
        public void AdvanceMs(long ms) => NowHns += ms * Ms;
    }

    private sealed class FakeKeyStateProbe : IKeyStateProbe
    {
        public bool IsDown { get; set; }
        public bool IsCapsLockDown() => IsDown;
    }

    private sealed class ManualRestoreScheduler : IRestoreScheduler
    {
        private sealed class Handle : IDisposable
        {
            public bool Disposed { get; private set; }
            public void Dispose() => Disposed = true;
        }

        private readonly List<(Action Callback, Handle Handle)> _scheduled = [];

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var handle = new Handle();
            _scheduled.Add((callback, handle));
            return handle;
        }

        public void FireAllPending()
        {
            var active = _scheduled.Where(static x => !x.Handle.Disposed).ToList();
            _scheduled.Clear();
            foreach (var item in active)
            {
                item.Callback();
            }
        }
    }

    private sealed class StaticForegroundProvider(string processName) : IForegroundWindowProvider
    {
        public ForegroundWindowInfo GetForegroundWindowInfo() => new(new IntPtr(0x1234), 4242, processName);
        public IntPtr GetForegroundHwnd() => new(0x1234);
    }

    private static string StripTimestampPrefix(string logLine)
    {
        int bracketIndex = logLine.IndexOf('[');
        Assert.True(bracketIndex > 0, $"Unexpected log line format: {logLine}");
        return logLine[bracketIndex..];
    }

    [Fact]
    public void SelfTag_AlwaysSuppressed_WithoutDisarmingFallbackWindow()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        // Even when Idle, self-tagged events are always suppressed.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, Win32.SelfRestoreExtraInfoTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, Win32.SelfRestoreExtraInfoTag, clock.NowHns + Ms));

        // During an armed synthesis window, self-tagged events must NOT disarm fallback.
        long gen = filter.BeginRestoreSynthesis();
        Assert.True(filter.HasActiveFallbackWindow);

        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, Win32.SelfRestoreExtraInfoTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, Win32.SelfRestoreExtraInfoTag, clock.NowHns + Ms));
        Assert.True(filter.HasActiveFallbackWindow);

        clock.AdvanceMs(2);
        filter.CompleteRestoreSynthesis(gen);
        Assert.True(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void RdpReinjection_MstscAheadOfVoiceInput_SuppressesSingleRewrittenPairThenReturnsToIdle()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long gen = filter.BeginRestoreSynthesis();
        clock.AdvanceMs(1);
        filter.CompleteRestoreSynthesis(gen);

        // mstscax.dll swallows SelfTag and re-injects Down (+1ms) and Up (+3ms) with overwritten dwExtraInfo.
        clock.AdvanceMs(1);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
        Assert.True(filter.HasActiveFallbackWindow);

        clock.AdvanceMs(2);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);

        // Next injected key press (genuine RDP user dictation) passes through immediately.
        clock.AdvanceMs(2);
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + 350 * Ms));

        // Works identically for any arbitrary foreign dwExtraInfo tag (no coupling to any magic value).
        const nuint arbitraryForeignTag = 0x1234ABCDU;
        long gen2 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen2);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, arbitraryForeignTag, clock.NowHns + Ms));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, 0U, clock.NowHns + 3 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void ReverseHookOrder_VoiceInputAheadOfMstsc_SuppressesBothSelfTagAndRewrittenDuplicatePair()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long gen = filter.BeginRestoreSynthesis();

        // VoiceInput sees its own SelfTag Down+Up first while SendInput is running.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, Win32.SelfRestoreExtraInfoTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, Win32.SelfRestoreExtraInfoTag, clock.NowHns));

        clock.AdvanceMs(1);
        filter.CompleteRestoreSynthesis(gen);

        // mstscax.dll next in chain swallows and re-injects rewritten Down+Up within post-return grace.
        clock.AdvanceMs(2);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));

        clock.AdvanceMs(2);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void ReverseHookOrder_InterleavedSelfTagAndRewrittenEvents_SuppressesAllFourEventsCleanly()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long gen = filter.BeginRestoreSynthesis();

        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, Win32.SelfRestoreExtraInfoTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + Ms));
        // SelfTag Up arriving while in DownConsumed must not disturb DownConsumed waiting for rewritten Up.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedBySelfTag,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, Win32.SelfRestoreExtraInfoTag, clock.NowHns + Ms));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + 3 * Ms));

        clock.AdvanceMs(4);
        filter.CompleteRestoreSynthesis(gen);
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void TtlExpiry_PostReturnGraceAndInitialUpperBound_AllowsGenuineInjectedPressesAfterExpiry()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(
            clock.GetTimestampHns,
            initialTtlMs: 80,
            postReturnGraceMs: 30,
            upDeadlineAfterDownMs: 50);

        // 1. Tightened post-return grace expires after 30 ms.
        long gen1 = filter.BeginRestoreSynthesis();
        clock.AdvanceMs(2);
        filter.CompleteRestoreSynthesis(gen1); // Tightened deadline = start + 32 ms.

        clock.AdvanceMs(31); // Now at start + 33 ms (> 32 ms).
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);

        // 2. CompleteRestoreSynthesis never extends past the initial 80 ms TTL.
        long gen2 = filter.BeginRestoreSynthesis();
        clock.AdvanceMs(65); // Only 15 ms remain of the initial 80 ms TTL.
        filter.CompleteRestoreSynthesis(gen2); // min(start + 80, start + 65 + 30) == start + 80.

        clock.AdvanceMs(15); // Exactly at start + 80 ms: still within TTL.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));

        // 3. DownConsumed Up deadline (50 ms after Down) allows Up even past the armed deadline,
        //    and expires strictly after 50 ms.
        clock.AdvanceMs(51);
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);

        // 4. Initial TTL expires even if CompleteRestoreSynthesis was never called yet.
        long gen3 = filter.BeginRestoreSynthesis();
        clock.AdvanceMs(81);
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, 0, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);
        filter.CompleteRestoreSynthesis(gen3);
        Assert.False(filter.HasActiveFallbackWindow);

        // 5. Down near the end of the 30 ms armed grace (+29 ms) still suppresses paired Up at +31 ms
        //    and at the exact +50 ms Up deadline boundary, while expiring at +50 ms + 1 tick.
        long gen4 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen4);
        clock.AdvanceMs(29);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
        clock.AdvanceMs(2); // +31 ms after complete (> 30 ms armed grace, <= 50 ms after Down).
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns));
        Assert.False(filter.HasActiveFallbackWindow);

        long gen5 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen5);
        long downAt = clock.NowHns + Ms;
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, downAt));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, downAt + 50 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);

        long gen6 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen6);
        long downAt2 = clock.NowHns + Ms;
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, downAt2));
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, downAt2 + 50 * Ms + 1));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void LowerTimestampBound_PreemptedEventsOlderThanSynthesisStart_DoNotConsumeOrDisarmWindow()
    {
        var clock = new FakeClock(initialHns: 1_000 * Ms);
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long preSynthesisTimestamp = clock.NowHns - 2 * Ms;
        long gen = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen);

        // Preempted injected Down timestamped before BeginRestoreSynthesis must pass through untouched.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, preSynthesisTimestamp));
        Assert.True(filter.HasActiveFallbackWindow);

        // Preempted physical Down timestamped before BeginRestoreSynthesis must pass through without disarming.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, 0x00, 0, preSynthesisTimestamp));
        Assert.True(filter.HasActiveFallbackWindow);

        // Actual restore Down+Up timestamped at/after StartHns is still cleanly suppressed.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + Ms));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + 3 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void RelativeOffsets_NegativeClockTimestamps_EnforceExactUpDeadline()
    {
        var clock = new FakeClock(initialHns: -10_000 * Ms);
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns, upDeadlineAfterDownMs: 50);

        long gen = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen);

        long downAt = clock.NowHns + 2 * Ms;
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, downAt));
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, downAt + 51 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void PhysicalNonInjectedKey_NeverSuppressed_AndPhysicalDownDisarmsStaleFallback()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        // Physical KeyUp while Armed passes through without consuming Armed.
        long gen1 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen1);
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, 0x80, 0, clock.NowHns + Ms));
        Assert.True(filter.HasActiveFallbackWindow);

        // Physical KeyDown while Armed passes through and disarms the stale fallback window.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, 0x00, 0, clock.NowHns + 2 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);

        // Any later injected event is therefore NOT suppressed.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + 3 * Ms));

        // Physical KeyDown while DownConsumed also passes through and disarms.
        long gen2 = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen2);
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + 4 * Ms));
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, 0x00, 0, clock.NowHns + 5 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void CollisionSafeguard_SecondInjectedDownWhileDownConsumed_DisarmsAndPassesThrough()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long gen = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen);

        // Suppose a genuine injected hold collided right inside the 30 ms grace window.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, 0, clock.NowHns + 2 * Ms));
        Assert.True(filter.HasActiveFallbackWindow);

        // Second KeyDown (auto-repeat or new press) MUST disarm and pass through so the hold is never swallowed.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, 0, clock.NowHns + 20 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);

        // Subsequent KeyUp also passes through normally.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, 0, clock.NowHns + 350 * Ms));
    }

    [Fact]
    public void StrayInjectedUpWhileArmed_DoesNotConsumeArmedPair()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns);

        long gen = filter.BeginRestoreSynthesis();
        filter.CompleteRestoreSynthesis(gen);

        // Stray injected Up arrives before the re-injected Down.
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + Ms));
        Assert.True(filter.HasActiveFallbackWindow);

        // The real re-injected Down + Up pair is still suppressed cleanly.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + 2 * Ms));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + 4 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);
    }

    [Fact]
    public void GenerationGuarding_CancelOrCompleteOfStaleGeneration_NeverClobbersNewerGeneration()
    {
        var clock = new FakeClock();
        var filter = new RestoreSelfCaptureFilter(clock.GetTimestampHns, initialTtlMs: 80, postReturnGraceMs: 30);

        long gen1 = filter.BeginRestoreSynthesis();
        clock.AdvanceMs(10);
        long gen2 = filter.BeginRestoreSynthesis(); // Supersedes gen1.

        // Stale Cancel(gen1) and Complete(gen1) must not affect gen2.
        filter.CancelRestoreSynthesis(gen1);
        Assert.True(filter.HasActiveFallbackWindow);

        filter.CompleteRestoreSynthesis(gen1);
        clock.AdvanceMs(50); // Past gen1's tightened deadline (30 ms), still within gen2's 80 ms initial TTL.
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
        Assert.Equal(
            RestoreSuppressionResult.SuppressedByFallback,
            filter.TrySuppressEvent(false, Win32.LLKHF_INJECTED | 0x80, RdpForeignTag, clock.NowHns + 2 * Ms));
        Assert.False(filter.HasActiveFallbackWindow);

        // Cancelling the active generation disarms immediately.
        long gen3 = filter.BeginRestoreSynthesis();
        filter.CancelRestoreSynthesis(gen3);
        Assert.False(filter.HasActiveFallbackWindow);
        Assert.Equal(
            RestoreSuppressionResult.NotSuppressed,
            filter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns + 3 * Ms));
    }

    [Fact]
    public void EndToEnd_MstscAheadOfVoiceInput_ZeroSpuriousRecordingOrAudioArmingAndCleanDebugLog()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_e2e_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            var fgProvider = new StaticForegroundProvider("mstsc.exe");

            int armedCount = 0, starts = 0, cancels = 0, finishes = 0, restoreCalls = 0;
            LowLevelKeyboardHook? hookRef = null;

            using (var logger = new AppLogger(LogLevel.Debug, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: fgProvider,
                synthesizeCapsLockRestore: () =>
                {
                    restoreCalls++;
                    // Simulate SendInput completing in 1 ms; mstscax.dll swallows SelfTag and will re-inject afterwards.
                    clock.AdvanceMs(1);
                    return 2U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                hookRef = hook;
                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;
                sm.RecordingFinished += _ => finishes++;

                var rdpDown = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED,
                    dwExtraInfo = RdpForeignTag,
                };
                var rdpUp = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED | 0x80,
                    dwExtraInfo = RdpForeignTag,
                };

                // 1. User holds CapsLock in fullscreen mstsc.exe for 400 ms.
                probe.IsDown = true;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(400);
                probe.IsDown = false;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);

                Assert.Equal(2, hook.DrainPendingItemsForTests());
                Assert.Equal(1, armedCount);
                Assert.Equal(1, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(1, finishes);

                // 2. 50 ms restore timer fires and synthesizes VK_CAPITAL restore.
                clock.AdvanceMs(50);
                scheduler.FireAllPending();
                Assert.Equal(1, restoreCalls);

                // 3. mstscax.dll re-injects VK_CAPITAL Down (+1 ms) and Up (+3 ms) with 0x4321DCBA.
                clock.AdvanceMs(1);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(2);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);

                // Suppressed BEFORE audio arming and state machine!
                Assert.Equal(1, armedCount);
                Assert.Equal(2, hook.DrainPendingItemsForTests()); // Only diagnostic DEBUG items drained.
                Assert.Equal(1, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(1, finishes);
                Assert.False(sm.IsRecording);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);

                // 4. Subsequent genuine user dictation in mstsc.exe works normally.
                clock.AdvanceMs(200);
                probe.IsDown = true;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                probe.IsDown = false;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                Assert.Equal(2, hook.DrainPendingItemsForTests());
                Assert.Equal(2, armedCount);
                Assert.Equal(2, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(2, finishes);
            }

            _ = hookRef;
            string foreignTagHex = $"0x{RdpForeignTag:X}";
            string[] lines = File.ReadAllLines(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains(
                lines.Select(StripTimestampPrefix),
                line => line == $"[DEBUG] KeyboardHook: VK_CAPITAL dir=Down scan=0x3A flags=0x10 injected=True extraInfo={foreignTagHex} suppressed=restoreFallback fg=mstsc.exe");
            Assert.Contains(
                lines.Select(StripTimestampPrefix),
                line => line == $"[DEBUG] KeyboardHook: VK_CAPITAL dir=Up scan=0x3A flags=0x90 injected=True extraInfo={foreignTagHex} suppressed=restoreFallback fg=mstsc.exe");
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void EndToEnd_ReverseHookOrder_VoiceInputAheadOfMstsc_ZeroSpuriousRecordingAndSkipsEnqueueAtInfoLevel()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_rev_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            var fgProvider = new StaticForegroundProvider("mstsc.exe");

            int armedCount = 0, starts = 0, cancels = 0, finishes = 0;
            LowLevelKeyboardHook? hookRef = null;

            var selfDown = new Win32.KBDLLHOOKSTRUCT
            {
                vkCode = Win32.VK_CAPITAL,
                scanCode = 0x3A,
                flags = Win32.LLKHF_INJECTED,
                dwExtraInfo = Win32.SelfRestoreExtraInfoTag,
            };
            var selfUp = new Win32.KBDLLHOOKSTRUCT
            {
                vkCode = Win32.VK_CAPITAL,
                scanCode = 0x3A,
                flags = Win32.LLKHF_INJECTED | 0x80,
                dwExtraInfo = Win32.SelfRestoreExtraInfoTag,
            };
            var rdpDown = new Win32.KBDLLHOOKSTRUCT
            {
                vkCode = Win32.VK_CAPITAL,
                scanCode = 0x3A,
                flags = Win32.LLKHF_INJECTED,
                dwExtraInfo = RdpForeignTag,
            };
            var rdpUp = new Win32.KBDLLHOOKSTRUCT
            {
                vkCode = Win32.VK_CAPITAL,
                scanCode = 0x3A,
                flags = Win32.LLKHF_INJECTED | 0x80,
                dwExtraInfo = RdpForeignTag,
            };

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: fgProvider,
                synthesizeCapsLockRestore: () =>
                {
                    // VoiceInput is ahead of mstsc in the hook chain: sees SelfTag Down+Up during SendInput.
                    hookRef!.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in selfDown, clock.NowHns);
                    hookRef!.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in selfUp, clock.NowHns);
                    clock.AdvanceMs(1);
                    return 2U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                hookRef = hook;
                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;
                sm.RecordingFinished += _ => finishes++;

                // Long press dictation.
                probe.IsDown = true;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                probe.IsDown = false;
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                Assert.Equal(2, hook.DrainPendingItemsForTests());

                // Restore timer fires -> SelfTag Down+Up arrive synchronously during SendInput.
                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                // mstscax.dll then swallows and re-injects rewritten Down+Up +1ms/+3ms later.
                clock.AdvanceMs(1);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(2);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);

                // At default INFO level, zero suppressed items are enqueued, zero extra arming or state transitions.
                Assert.Equal(0, hook.DrainPendingItemsForTests());
                Assert.Equal(1, armedCount);
                Assert.Equal(1, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(1, finishes);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);
            }
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_SendInputZeroOrException_CancelsFallbackImmediately()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_fail_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            int mode = 0; // 0 => return 0, 1 => throw

            int armedCount = 0, starts = 0, finishes = 0, restoreCalls = 0, compensatingUpCalls = 0;

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: new StaticForegroundProvider("mstsc.exe"),
                synthesizeCapsLockRestore: () =>
                {
                    restoreCalls++;
                    return mode == 0 ? 0U : throw new InvalidOperationException("Simulated SendInput error");
                },
                synthesizeCapsLockRestoreKeyUp: () =>
                {
                    compensatingUpCalls++;
                    return 1U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                sm.RecordingStarted += _ => starts++;
                sm.RecordingFinished += _ => finishes++;

                var rdpDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED, dwExtraInfo = RdpForeignTag };
                var rdpUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED | 0x80, dwExtraInfo = RdpForeignTag };

                // Case 1: sent == 0 cancels fallback immediately without emitting compensating KeyUp.
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                hook.DrainPendingItemsForTests();

                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                Assert.Equal(1, restoreCalls);
                Assert.Equal(0, compensatingUpCalls);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);

                // Immediate injected press passes through because fallback was cancelled.
                clock.AdvanceMs(1);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                hook.DrainPendingItemsForTests();
                Assert.Equal(2, armedCount);
                Assert.Equal(2, starts);
                Assert.Equal(2, finishes);

                // Case 2: SendInput throws -> finally cancels fallback immediately.
                mode = 1;
                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                Assert.Equal(2, restoreCalls);
                Assert.Equal(0, compensatingUpCalls);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);

                clock.AdvanceMs(1);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                Assert.Equal(3, armedCount);
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("CapsLock restore SendInput sent 0/2 events", logText, StringComparison.Ordinal);
            Assert.Contains("CapsLock restore failed: InvalidOperationException", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_PartialSendInput_EmitsCompensatingTaggedUpAndSuppressesReinjectedPair()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_partial_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();

            int armedCount = 0, starts = 0, cancels = 0, finishes = 0, compensatingUpCalls = 0;

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: new StaticForegroundProvider("mstsc.exe"),
                synthesizeCapsLockRestore: () => 1U, // Partial delivery: only Down delivered.
                synthesizeCapsLockRestoreKeyUp: () =>
                {
                    compensatingUpCalls++;
                    return 1U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;
                sm.RecordingFinished += _ => finishes++;

                var rdpDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED, dwExtraInfo = RdpForeignTag };
                var rdpUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED | 0x80, dwExtraInfo = RdpForeignTag };

                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                hook.DrainPendingItemsForTests();

                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                // Compensating tagged Up must have been emitted, and fallback stays armed for post-return grace.
                Assert.Equal(1, compensatingUpCalls);
                Assert.True(hook.RestoreFilter.HasActiveFallbackWindow);

                // Re-injected Down + compensating Up pair is cleanly suppressed with zero spurious recording.
                clock.AdvanceMs(1);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(2);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);

                Assert.Equal(0, hook.DrainPendingItemsForTests());
                Assert.Equal(1, armedCount);
                Assert.Equal(1, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(1, finishes);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("CapsLock restore SendInput sent 1/2 events", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_PartialSendInput_CompensatingKeyUpThrows_StillTightensFallbackAndLogsWarning()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_partial_ex_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: null,
                foregroundWindowProvider: new StaticForegroundProvider("mstsc.exe"),
                synthesizeCapsLockRestore: () => 1U,
                synthesizeCapsLockRestoreKeyUp: () => throw new InvalidOperationException("Simulated KeyUp error"),
                getTimestampHns: clock.GetTimestampHns))
            {
                var rdpDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED, dwExtraInfo = RdpForeignTag };
                var rdpUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED | 0x80, dwExtraInfo = RdpForeignTag };

                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                hook.DrainPendingItemsForTests();

                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                // Window was tightened to 30 ms post-return grace (not stuck at 80 ms initial TTL).
                Assert.True(hook.RestoreFilter.HasActiveFallbackWindow);
                clock.AdvanceMs(31);
                Assert.Equal(
                    RestoreSuppressionResult.NotSuppressed,
                    hook.RestoreFilter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("CapsLock restore SendInput sent 1/2 events", logText, StringComparison.Ordinal);
            Assert.Contains("CapsLock restore compensating KeyUp failed: InvalidOperationException", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_PartialSendInput_CompensatingKeyUpReturnsZero_LogsWarningAndTightensFallback()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_partial_zero_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            int compensatingUpCalls = 0;

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: null,
                foregroundWindowProvider: new StaticForegroundProvider("mstsc.exe"),
                synthesizeCapsLockRestore: () => 1U,
                synthesizeCapsLockRestoreKeyUp: () =>
                {
                    compensatingUpCalls++;
                    return 0U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                var rdpDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED, dwExtraInfo = RdpForeignTag };
                var rdpUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = Win32.LLKHF_INJECTED | 0x80, dwExtraInfo = RdpForeignTag };

                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in rdpDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in rdpUp, clock.NowHns);
                hook.DrainPendingItemsForTests();

                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                Assert.Equal(1, compensatingUpCalls);
                Assert.True(hook.RestoreFilter.HasActiveFallbackWindow);
                clock.AdvanceMs(31);
                Assert.Equal(
                    RestoreSuppressionResult.NotSuppressed,
                    hook.RestoreFilter.TrySuppressEvent(true, Win32.LLKHF_INJECTED, RdpForeignTag, clock.NowHns));
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("CapsLock restore SendInput sent 1/2 events", logText, StringComparison.Ordinal);
            Assert.Contains("CapsLock restore compensating KeyUp SendInput sent 0/1 events", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_PartialSendInput_ReentrantPhysicalDown_SkipsCompensatingKeyUpAndPreservesNewHold()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_rdp_partial_reentrant_{Guid.NewGuid():N}");
        try
        {
            var clock = new FakeClock(initialHns: 100 * Ms);
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            int armedCount = 0, starts = 0, cancels = 0, finishes = 0, compensatingUpCalls = 0;
            LowLevelKeyboardHook? hookRef = null;

            var hwDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = 0x00, dwExtraInfo = 0 };
            var hwUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = 0x80, dwExtraInfo = 0 };

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: new StaticForegroundProvider("mstsc.exe"),
                synthesizeCapsLockRestore: () =>
                {
                    // Simulate a genuine physical KeyDown arriving during partial SendInput.
                    clock.AdvanceMs(1);
                    hookRef!.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in hwDown, clock.NowHns);
                    return 1U;
                },
                synthesizeCapsLockRestoreKeyUp: () =>
                {
                    compensatingUpCalls++;
                    return 1U;
                },
                getTimestampHns: clock.GetTimestampHns))
            {
                hookRef = hook;
                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;
                sm.RecordingFinished += _ => finishes++;

                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in hwDown, clock.NowHns);
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in hwUp, clock.NowHns);
                hook.DrainPendingItemsForTests();

                clock.AdvanceMs(50);
                scheduler.FireAllPending();

                // Intervening physical Down disarmed gen -> compensating KeyUp must be skipped.
                Assert.Equal(0, compensatingUpCalls);
                Assert.False(hook.RestoreFilter.HasActiveFallbackWindow);

                // The intervening physical Down armed audio and starts the user's new recording cleanly.
                Assert.Equal(2, armedCount);
                Assert.Equal(1, hook.DrainPendingItemsForTests());
                Assert.Equal(2, starts);
                Assert.Equal(0, cancels);
                Assert.True(sm.IsRecording);

                // Completing the new hold finishes normally.
                clock.AdvanceMs(350);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in hwUp, clock.NowHns);
                Assert.Equal(1, hook.DrainPendingItemsForTests());
                Assert.Equal(2, finishes);
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("Skipped CapsLock restore compensating KeyUp", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }
}
