using VoiceInput.Input;
using VoiceInput.Native;
using VoiceInput.Output;
using Xunit;

namespace VoiceInput.Tests;

public sealed class KeyboardStateMachineTests
{
    private const long Ms = 10_000L; // 1 ms in 100-ns QPC ticks

    private sealed class FakeKeyStateProbe : IKeyStateProbe
    {
        public bool IsDown { get; set; }
        public bool IsCapsLockDown() => IsDown;
    }

    private sealed class ManualRestoreScheduler : IRestoreScheduler
    {
        private sealed class Handle(Action onDispose) : IDisposable
        {
            public bool Disposed { get; private set; }
            public void Dispose()
            {
                if (!Disposed)
                {
                    Disposed = true;
                    onDispose();
                }
            }
        }

        private readonly List<(Action Callback, Handle Handle)> _scheduled = [];

        public int PendingCount => _scheduled.Count(static x => !x.Handle.Disposed);

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var handle = new Handle(() => { });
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

    [Theory]
    [InlineData(false)] // Initial CapsLock OFF
    [InlineData(true)]  // Initial CapsLock ON
    public void ShortPress_CancelsSilentlyAndPreservesOsToggle(bool initialCapsLockOn)
    {
        bool capsLockState = initialCapsLockOn;
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, restoreScheduler: scheduler);

        int starts = 0, cancels = 0, finishes = 0, restores = 0;
        sm.RecordingStarted += _ => starts++;
        sm.RecordingCancelled += _ => cancels++;
        sm.RecordingFinished += _ => finishes++;
        sm.RestoreCapsLockRequested += () =>
        {
            restores++;
            capsLockState = !capsLockState;
            // Self-synthesized Down+Up tagged with SelfRestoreExtraInfoTag must be ignored.
            Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, Win32.SelfRestoreExtraInfoTag, 500 * Ms));
            Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, Win32.SelfRestoreExtraInfoTag, 501 * Ms));
        };

        // User short press (< 300ms): OS toggles CapsLock on KeyDown.
        capsLockState = !capsLockState;
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 100 * Ms));
        Assert.True(sm.IsRecording);

        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 250 * Ms)); // 150ms
        Assert.False(sm.IsRecording);

        scheduler.FireAllPending();

        Assert.Equal(1, starts);
        Assert.Equal(1, cancels);
        Assert.Equal(0, finishes);
        Assert.Equal(0, restores);
        Assert.Equal(!initialCapsLockOn, capsLockState);
    }

    [Theory]
    [InlineData(false)] // Initial CapsLock OFF
    [InlineData(true)]  // Initial CapsLock ON
    public void LongPress_IgnoresAutoRepeat_FinishesAndRestoresOriginalCapsLockState(bool initialCapsLockOn)
    {
        bool capsLockState = initialCapsLockOn;
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, restoreScheduler: scheduler);

        int starts = 0, cancels = 0, finishes = 0, restores = 0;
        sm.RecordingStarted += _ => starts++;
        sm.RecordingCancelled += _ => cancels++;
        sm.RecordingFinished += _ => finishes++;
        sm.RestoreCapsLockRequested += () =>
        {
            restores++;
            capsLockState = !capsLockState;
            Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, Win32.SelfRestoreExtraInfoTag, 900 * Ms));
            Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, Win32.SelfRestoreExtraInfoTag, 901 * Ms));
        };

        capsLockState = !capsLockState;
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 100 * Ms));
        // Auto-repeat KeyDowns must not reset start time or fire another start.
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 250 * Ms));
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 380 * Ms));

        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 450 * Ms)); // 350ms >= 300ms
        Assert.False(sm.IsRecording);
        Assert.Equal(1, scheduler.PendingCount);

        scheduler.FireAllPending();

        Assert.Equal(1, starts);
        Assert.Equal(0, cancels);
        Assert.Equal(1, finishes);
        Assert.Equal(1, restores);
        Assert.Equal(initialCapsLockOn, capsLockState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RapidRepressWithin50msWindow_LongThenLong_CancelsParityWithZeroSpuriousRestore(bool initialCapsLockOn)
    {
        bool capsLockState = initialCapsLockOn;
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, restoreScheduler: scheduler);

        int finishes = 0, restores = 0;
        sm.RecordingFinished += _ => finishes++;
        sm.RestoreCapsLockRequested += () =>
        {
            restores++;
            capsLockState = !capsLockState;
        };

        // Long press #1: OS toggles once; restore timer scheduled (not fired yet).
        capsLockState = !capsLockState;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 100 * Ms);
        sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 500 * Ms);
        Assert.Equal(1, scheduler.PendingCount);

        // Rapid re-press at +20ms (inside 50ms restore window): OS toggles back to initialCapsLockOn!
        capsLockState = !capsLockState;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 520 * Ms);
        Assert.Equal(0, scheduler.PendingCount); // Pending restore timer was cancelled cleanly.

        // Release #2 after >= 300ms: parity cancels (2 physical toggles = net 0), so no restore needed.
        sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 900 * Ms);
        Assert.Equal(0, scheduler.PendingCount);

        scheduler.FireAllPending();

        Assert.Equal(2, finishes);
        Assert.Equal(0, restores);
        Assert.Equal(initialCapsLockOn, capsLockState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RapidRepressWithin50msWindow_LongThenShort_DeferredRestorePreservesIntentionalToggle(bool initialCapsLockOn)
    {
        bool capsLockState = initialCapsLockOn;
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, restoreScheduler: scheduler);

        int finishes = 0, cancels = 0, restores = 0;
        sm.RecordingFinished += _ => finishes++;
        sm.RecordingCancelled += _ => cancels++;
        sm.RestoreCapsLockRequested += () =>
        {
            restores++;
            capsLockState = !capsLockState;
        };

        // Long press #1 (wants net 0 toggle)
        capsLockState = !capsLockState;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 100 * Ms);
        sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 500 * Ms);

        // Rapid short press #2 inside 50ms window (wants net 1 toggle!)
        capsLockState = !capsLockState;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 520 * Ms);
        sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 600 * Ms); // 80ms short press

        // Deferred restore must now fire once so final state equals !initialCapsLockOn.
        Assert.Equal(1, scheduler.PendingCount);
        scheduler.FireAllPending();

        Assert.Equal(1, finishes);
        Assert.Equal(1, cancels);
        Assert.Equal(1, restores);
        Assert.Equal(!initialCapsLockOn, capsLockState);
    }

    [Fact]
    public void MissedKeyUpRecovery_ResetsStuckStateWithoutBreakingLongDictations()
    {
        var probe = new FakeKeyStateProbe { IsDown = true };
        using var sm = new KeyboardHookStateMachine(
            holdThresholdSec: 0.3,
            keyStateProbe: probe,
            missedKeyUpGraceMs: 250);

        int cancels = 0, starts = 0;
        sm.RecordingStarted += _ => starts++;
        sm.RecordingCancelled += _ => cancels++;

        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 1000 * Ms);

        // Long dictation (> 70s) while key remains physically down must NEVER be cancelled.
        Assert.False(sm.PollMissedKeyUp(72_000 * Ms));
        Assert.True(sm.IsRecording);

        // KeyUp missed (e.g. UAC/RDP); key is now up.
        probe.IsDown = false;
        // First up poll requires confirmation on a second poll.
        Assert.False(sm.PollMissedKeyUp(72_250 * Ms));
        Assert.True(sm.IsRecording);

        // Second consecutive up poll triggers recovery.
        Assert.True(sm.PollMissedKeyUp(72_500 * Ms));
        Assert.False(sm.IsRecording);
        Assert.Equal(1, cancels);

        // Next KeyDown works normally after recovery.
        probe.IsDown = true;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 73_000 * Ms);
        Assert.True(sm.IsRecording);
        Assert.Equal(2, starts);
    }

    [Fact]
    public void SelfCaptureFilter_BlocksOnlyOwnExtraInfo_AllowsThirdPartyInjectedEvents()
    {
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreScheduler: scheduler);

        int starts = 0, finishes = 0;
        sm.RecordingStarted += _ => starts++;
        sm.RecordingFinished += _ => finishes++;

        // Non-VK_CAPITAL keys are ignored.
        Assert.False(sm.HandleKeyEvent(0x41, true, 0, 10 * Ms));

        // Own synthesized restore tag is ignored.
        Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, Win32.SelfRestoreExtraInfoTag, 20 * Ms));
        Assert.False(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, Win32.SelfRestoreExtraInfoTag, 30 * Ms));
        Assert.Equal(0, starts);

        // Third-party injected event (e.g. PowerToys/Kanata/RDP with custom or zero dwExtraInfo) passes through!
        nuint thirdPartyTag = 0x12345678U;
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, true, thirdPartyTag, 100 * Ms));
        Assert.True(sm.HandleKeyEvent(Win32.VK_CAPITAL, false, thirdPartyTag, 500 * Ms));

        Assert.Equal(1, starts);
        Assert.Equal(1, finishes);
    }

    [Fact]
    public void RestoreTimer_DefersWhenCapsLockAlreadyPhysicallyDownAgain()
    {
        var probe = new FakeKeyStateProbe { IsDown = false };
        var scheduler = new ManualRestoreScheduler();
        using var sm = new KeyboardHookStateMachine(
            holdThresholdSec: 0.3,
            restoreDelayMs: 50,
            keyStateProbe: probe,
            restoreScheduler: scheduler);

        int restores = 0;
        sm.RestoreCapsLockRequested += () => restores++;

        // Complete a long press so restore is scheduled.
        probe.IsDown = true;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, true, 0, 100 * Ms);
        probe.IsDown = false;
        sm.HandleKeyEvent(Win32.VK_CAPITAL, false, 0, 500 * Ms);
        Assert.True(sm.HasPendingRestore);

        // User physically presses CapsLock again just before timer fires (KeyDown not yet dispatched).
        probe.IsDown = true;
        scheduler.FireAllPending();

        // Restore must NOT have synthesized while held, and parity remains preserved for the incoming KeyDown!
        Assert.Equal(0, restores);
        Assert.True(sm.HasPendingRestore);
    }

    [Fact]
    public void BuildCapsLockRestoreInputs_MatchesPynputSemanticsWithoutScancodeFlag()
    {
        const uint KEYEVENTF_SCANCODE = 0x0008;
        Win32.INPUT[] inputs = LowLevelKeyboardHook.BuildCapsLockRestoreInputs(Win32.SelfRestoreExtraInfoTag);

        Assert.Equal(2, inputs.Length);

        Assert.Equal(Win32.INPUT_KEYBOARD, inputs[0].type);
        Assert.Equal(Win32.VK_CAPITAL, inputs[0].U.ki.wVk);
        Assert.Equal(0U, inputs[0].U.ki.dwFlags & KEYEVENTF_SCANCODE);
        Assert.Equal(0U, inputs[0].U.ki.dwFlags);
        Assert.Equal(Win32.SelfRestoreExtraInfoTag, inputs[0].U.ki.dwExtraInfo);

        Assert.Equal(Win32.INPUT_KEYBOARD, inputs[1].type);
        Assert.Equal(Win32.VK_CAPITAL, inputs[1].U.ki.wVk);
        Assert.Equal(0U, inputs[1].U.ki.dwFlags & KEYEVENTF_SCANCODE);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, inputs[1].U.ki.dwFlags);
        Assert.Equal(Win32.SelfRestoreExtraInfoTag, inputs[1].U.ki.dwExtraInfo);
    }

    [Fact]
    public void BuildCapsLockRestoreKeyUpInputs_MatchesPynputSemanticsWithoutScancodeFlag()
    {
        const uint KEYEVENTF_SCANCODE = 0x0008;
        Win32.INPUT[] inputs = LowLevelKeyboardHook.BuildCapsLockRestoreKeyUpInputs(Win32.SelfRestoreExtraInfoTag);

        Assert.Single(inputs);
        Assert.Equal(Win32.INPUT_KEYBOARD, inputs[0].type);
        Assert.Equal(Win32.VK_CAPITAL, inputs[0].U.ki.wVk);
        Assert.Equal(0U, inputs[0].U.ki.dwFlags & KEYEVENTF_SCANCODE);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, inputs[0].U.ki.dwFlags);
        Assert.Equal(Win32.SelfRestoreExtraInfoTag, inputs[0].U.ki.dwExtraInfo);
    }

    private sealed class CountingForegroundProvider(string processName, bool throwOnQuery = false) : IForegroundWindowProvider
    {
        public int CallCount { get; private set; }
        public string ProcessName { get; set; } = processName;
        public bool ThrowOnQuery { get; set; } = throwOnQuery;

        public ForegroundWindowInfo GetForegroundWindowInfo()
        {
            CallCount++;
            if (ThrowOnQuery)
            {
                throw new InvalidOperationException("Simulated foreground query failure.");
            }
            return new ForegroundWindowInfo(new IntPtr(0x1234), 4242, ProcessName);
        }

        public IntPtr GetForegroundHwnd() => new(0x1234);
    }

    private static string StripTimestampPrefix(string logLine)
    {
        int bracketIndex = logLine.IndexOf('[');
        Assert.True(bracketIndex > 0, $"Unexpected log line format: {logLine}");
        return logLine[bracketIndex..];
    }

    [Fact]
    public void LowLevelKeyboardHook_DebugLogging_EmitsSelfAndForeignTaggedDiagnosticsWithoutStateOrPrivacyLeak()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_hook_dbg_{Guid.NewGuid():N}");
        try
        {
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            var fgProvider = new CountingForegroundProvider("mstsc.exe");
            int armedCount = 0, starts = 0, cancels = 0, finishes = 0, restoreCalls = 0;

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
                    return 2U;
                }))
            {
                Assert.True(logger.IsEnabled(LogLevel.Debug));
                Assert.True(logger.IsEnabled(LogLevel.Info));

                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;
                sm.RecordingFinished += _ => finishes++;

                // Non-VK_CAPITAL keys must never be enqueued, armed, or logged.
                var nonCapitalDown = new Win32.KBDLLHOOKSTRUCT { vkCode = 0x41, scanCode = 0x1E, flags = 0, dwExtraInfo = 0 };
                var nonCapitalUp = new Win32.KBDLLHOOKSTRUCT { vkCode = 0x41, scanCode = 0x1E, flags = 0x80, dwExtraInfo = 0 };
                var enterDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_RETURN, scanCode = 0x1C, flags = 0, dwExtraInfo = 0 };
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in nonCapitalDown, 10 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in nonCapitalUp, 20 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in enterDown, 30 * Ms);
                Assert.Equal(0, hook.DrainPendingItemsForTests());
                Assert.Equal(0, armedCount);
                Assert.Equal(0, fgProvider.CallCount);

                // Self-tagged VK_CAPITAL events must NEVER arm audio or trigger state-machine transitions,
                // and must NOT query foreground on the hook thread (only off-thread during drain).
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
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in selfDown, 40 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in selfUp, 50 * Ms);
                Assert.Equal(0, fgProvider.CallCount);
                Assert.Equal(0, armedCount);

                Assert.Equal(2, hook.DrainPendingItemsForTests());
                Assert.Equal(2, fgProvider.CallCount);
                Assert.Equal(0, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(0, finishes);
                Assert.Equal(0, armedCount);

                // Foreign-tagged injected VK_CAPITAL long press must arm audio, transition state machine,
                // schedule restore, and emit full diagnostic fields off-thread.
                nuint foreignTag = 0x4321DCBAU;
                var foreignDown = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED,
                    dwExtraInfo = foreignTag,
                };
                var foreignUp = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED | Win32.LLKHF_LOWER_IL_INJECTED | 0x80,
                    dwExtraInfo = foreignTag,
                };
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in foreignDown, 100 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in foreignUp, 500 * Ms);
                Assert.Equal(1, armedCount);
                Assert.Equal(2, fgProvider.CallCount); // Still no hook-thread foreground query.

                Assert.Equal(2, hook.DrainPendingItemsForTests());
                Assert.Equal(1, starts);
                Assert.Equal(0, cancels);
                Assert.Equal(1, finishes);
                Assert.Equal(1, scheduler.PendingCount);

                scheduler.FireAllPending();
                Assert.Equal(1, restoreCalls);
            }

            string[] lines = File.ReadAllLines(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Equal(5, lines.Length);

            string selfTagHex = $"0x{Win32.SelfRestoreExtraInfoTag:X}";
            Assert.Equal(
                $"[DEBUG] KeyboardHook: VK_CAPITAL dir=Down scan=0x3A flags=0x10 injected=True extraInfo={selfTagHex} suppressed=selfTag fg=mstsc.exe",
                StripTimestampPrefix(lines[0]));
            Assert.Equal(
                $"[DEBUG] KeyboardHook: VK_CAPITAL dir=Up scan=0x3A flags=0x90 injected=True extraInfo={selfTagHex} suppressed=selfTag fg=mstsc.exe",
                StripTimestampPrefix(lines[1]));
            Assert.Equal(
                "[DEBUG] KeyboardHook: VK_CAPITAL dir=Down scan=0x3A flags=0x10 injected=True extraInfo=0x4321DCBA suppressed=none fg=mstsc.exe",
                StripTimestampPrefix(lines[2]));
            Assert.Equal(
                "[DEBUG] KeyboardHook: VK_CAPITAL dir=Up scan=0x3A flags=0x92 injected=True extraInfo=0x4321DCBA suppressed=none fg=mstsc.exe",
                StripTimestampPrefix(lines[3]));
            Assert.Equal(
                $"[DEBUG] KeyboardHook: Synthesizing VK_CAPITAL restore (tag={selfTagHex}, fg=mstsc.exe, sent=2/2)",
                StripTimestampPrefix(lines[4]));
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_DebugLogging_DefaultsForegroundToNoneOnErrorAndPreservesStateMachine()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_hook_fg_err_{Guid.NewGuid():N}");
        try
        {
            var fgProvider = new CountingForegroundProvider(string.Empty, throwOnQuery: true);
            int starts = 0, cancels = 0;

            using (var logger = new AppLogger(LogLevel.Debug, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, keyStateProbe: new FakeKeyStateProbe { IsDown = false }))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: null,
                foregroundWindowProvider: fgProvider,
                synthesizeCapsLockRestore: () => 2U))
            {
                sm.RecordingStarted += _ => starts++;
                sm.RecordingCancelled += _ => cancels++;

                var hwDown = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = 0x00, dwExtraInfo = 0 };
                var hwUp = new Win32.KBDLLHOOKSTRUCT { vkCode = Win32.VK_CAPITAL, scanCode = 0x3A, flags = 0x80, dwExtraInfo = 0 };
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in hwDown, 100 * Ms);
                Assert.Equal(1, hook.DrainPendingItemsForTests()); // Exercises ThrowOnQuery == true off-thread.

                fgProvider.ThrowOnQuery = false; // Next call returns empty ProcessName.
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in hwUp, 200 * Ms);
                Assert.Equal(1, hook.DrainPendingItemsForTests());
                Assert.Equal(2, fgProvider.CallCount);
                Assert.Equal(1, starts);
                Assert.Equal(1, cancels);
            }

            string[] lines = File.ReadAllLines(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Equal(2, lines.Length);
            Assert.Equal(
                "[DEBUG] KeyboardHook: VK_CAPITAL dir=Down scan=0x3A flags=0x00 injected=False extraInfo=0x0 suppressed=none fg=<none>",
                StripTimestampPrefix(lines[0]));
            Assert.Equal(
                "[DEBUG] KeyboardHook: VK_CAPITAL dir=Up scan=0x3A flags=0x80 injected=False extraInfo=0x0 suppressed=none fg=<none>",
                StripTimestampPrefix(lines[1]));
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void LowLevelKeyboardHook_InfoLevelDefault_EmitsZeroDebugLinesAndSkipsSelfTagEnqueue()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_hook_info_{Guid.NewGuid():N}");
        try
        {
            var probe = new FakeKeyStateProbe { IsDown = false };
            var scheduler = new ManualRestoreScheduler();
            var fgProvider = new CountingForegroundProvider("github.exe");
            int armedCount = 0, starts = 0, finishes = 0, restoreCalls = 0;

            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var sm = new KeyboardHookStateMachine(holdThresholdSec: 0.3, restoreDelayMs: 50, keyStateProbe: probe, restoreScheduler: scheduler))
            using (var hook = new LowLevelKeyboardHook(
                sm,
                logger,
                onRawKeyDownArmed: _ => armedCount++,
                foregroundWindowProvider: fgProvider,
                synthesizeCapsLockRestore: () =>
                {
                    restoreCalls++;
                    return 2U;
                }))
            {
                Assert.False(logger.IsEnabled(LogLevel.Debug));
                Assert.True(logger.IsEnabled(LogLevel.Info));

                sm.RecordingStarted += _ => starts++;
                sm.RecordingFinished += _ => finishes++;

                // Self-tagged events must not even enqueue onto _eventChannel at default INFO level.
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
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in selfDown, 10 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in selfUp, 20 * Ms);
                Assert.Equal(0, hook.DrainPendingItemsForTests());
                Assert.Equal(0, armedCount);

                // Foreign-tagged long press still works normally with zero DEBUG logging or foreground queries.
                var foreignDown = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED,
                    dwExtraInfo = 0x4321DCBAU,
                };
                var foreignUp = new Win32.KBDLLHOOKSTRUCT
                {
                    vkCode = Win32.VK_CAPITAL,
                    scanCode = 0x3A,
                    flags = Win32.LLKHF_INJECTED | 0x80,
                    dwExtraInfo = 0x4321DCBAU,
                };
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYDOWN, in foreignDown, 100 * Ms);
                hook.HandleHookNotification(Win32.HC_ACTION, Win32.WM_KEYUP, in foreignUp, 500 * Ms);
                Assert.Equal(2, hook.DrainPendingItemsForTests());

                scheduler.FireAllPending();

                Assert.Equal(1, armedCount);
                Assert.Equal(1, starts);
                Assert.Equal(1, finishes);
                Assert.Equal(1, restoreCalls);
                Assert.Equal(0, fgProvider.CallCount);
            }

            string logPath = Path.Combine(tempLogDir, "frontend.log");
            string logText = File.Exists(logPath) ? File.ReadAllText(logPath) : string.Empty;
            Assert.DoesNotContain("[DEBUG]", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("KeyboardHook", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }
}
