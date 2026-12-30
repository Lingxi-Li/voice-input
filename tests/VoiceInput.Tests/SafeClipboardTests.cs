using System.Text;
using VoiceInput.Ipc;
using VoiceInput.Native;
using VoiceInput.Output;
using Xunit;

namespace VoiceInput.Tests;

public sealed class SafeClipboardTests
{
    private sealed class FakeWindowProvider(IntPtr hwnd, string processName) : IForegroundWindowProvider
    {
        public IntPtr CurrentHwnd { get; set; } = hwnd;
        public string ProcessName { get; set; } = processName;

        public ForegroundWindowInfo GetForegroundWindowInfo() => new(CurrentHwnd, 5678, ProcessName);
        public IntPtr GetForegroundHwnd() => CurrentHwnd;
    }

    private sealed class FakeInputSender : IInputSender
    {
        public List<Win32.INPUT[]> SentBatches { get; } = [];
        public Action? OnSend { get; set; }
        public uint? OverrideFirstSendReturn { get; set; }
        public HashSet<ushort> DownModifiers { get; } = [];
        private int _calls;

        public uint Send(Win32.INPUT[] inputs)
        {
            _calls++;
            SentBatches.Add(inputs);
            OnSend?.Invoke();
            if (_calls == 1 && OverrideFirstSendReturn.HasValue)
            {
                return OverrideFirstSendReturn.Value;
            }
            return (uint)inputs.Length;
        }

        public int GetLastError() => 0;
        public bool IsVirtualKeyDown(ushort vk) => DownModifiers.Contains(vk);
        public ushort MapVirtualKeyToScanCode(ushort vk) => 0x2F;
    }

    private sealed class FakeClipboardBackend : IClipboardBackend
    {
        private sealed class DummyScope : IDisposable { public void Dispose() { } }

        public bool OpenSucceeds { get; set; } = true;
        public Func<int, bool>? OpenPredicate { get; set; }
        public bool BackupSucceeds { get; set; } = true;
        public bool RestoreSucceeds { get; set; } = true;
        public bool SetTempFailBeforeMutation { get; set; }
        public bool SetTempFailAfterMutation { get; set; }
        public bool OwnerIsCurrent { get; set; } = true;
        public uint SequenceNumber { get; set; } = 10;
        public string CurrentText { get; set; } = "ORIGINAL_CLIPBOARD_CONTENT";
        public bool SetTempTextCalled { get; private set; }
        public bool RestoreCalled { get; private set; }
        public int OpenAttemptsObserved => _openCount;
        public Action? OnClose { get; set; }
        public Action<int>? OnOpen { get; set; }
        private int _openCount;

        public IDisposable BeginOwnerScope() => new DummyScope();
        public bool TryOpenWithRetries(int maxAttempts, int retryDelayMs)
        {
            _openCount++;
            OnOpen?.Invoke(_openCount);
            return OpenPredicate is not null ? OpenPredicate(_openCount) : OpenSucceeds;
        }
        public void Close() => OnClose?.Invoke();
        public uint GetSequenceNumber() => SequenceNumber;
        public bool IsOwnerCurrent() => OwnerIsCurrent;

        public bool TryBackupOpenClipboard(out ClipboardSnapshot? snapshot)
        {
            if (!BackupSucceeds)
            {
                snapshot = null;
                return false;
            }
            snapshot = new ClipboardSnapshot([new ClipboardEntry(Win32.CF_UNICODETEXT, Encoding.Unicode.GetBytes(CurrentText + "\0"))]);
            return true;
        }

        public bool TrySetTemporaryTextOpenClipboard(string text, out bool clipboardMutated)
        {
            SetTempTextCalled = true;
            if (SetTempFailBeforeMutation)
            {
                clipboardMutated = false;
                return false;
            }
            clipboardMutated = true;
            if (SetTempFailAfterMutation)
            {
                CurrentText = string.Empty;
                SequenceNumber++;
                return false;
            }
            CurrentText = text;
            SequenceNumber++;
            return true;
        }

        public bool TryRestoreOpenClipboard(ClipboardSnapshot snapshot)
        {
            RestoreCalled = true;
            if (!RestoreSucceeds)
            {
                return false;
            }
            byte[] raw = snapshot.Entries[0].Data;
            CurrentText = Encoding.Unicode.GetString(raw).TrimEnd('\0');
            SequenceNumber++;
            return true;
        }
    }

    [Fact]
    public void TryPaste_BacksUpPastesCtrlVAndRestoresWhenSequenceUnchanged()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Weixin.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Weixin.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.True(clip.SetTempTextCalled);
        Assert.True(clip.RestoreCalled);
        Assert.Equal("ORIGINAL_CLIPBOARD_CONTENT", clip.CurrentText);
        Assert.Single(sender.SentBatches);
        Assert.Equal(4, sender.SentBatches[0].Length); // Ctrl Down, V Down, V Up, Ctrl Up
        Assert.Equal(Win32.VK_CONTROL, sender.SentBatches[0][0].U.ki.wVk);
        Assert.Equal(Win32.VK_V, sender.SentBatches[0][1].U.ki.wVk);
    }

    [Fact]
    public void TryPaste_SkipsRestoreWhenClipboardSequenceChangesDuringPaste()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        var sender = new FakeInputSender
        {
            // Simulate user/app copying new data right after Ctrl+V.
            OnSend = () =>
            {
                clip.CurrentText = "USER_NEWLY_COPIED_ITEM";
                clip.SequenceNumber++;
            },
        };
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.False(clip.RestoreCalled);
        Assert.Equal("USER_NEWLY_COPIED_ITEM", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_WhenBackupFails_NeverOverwritesClipboardAndDispatcherFallsBackToTyping()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend { BackupSucceeds = false };
        var pasteSender = new FakeInputSender();
        var typeSender = new FakeInputSender();

        var paster = new SafeClipboardPaster(logger, clip, pasteSender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var typer = new KeyboardTextInjector(logger, typeSender);
        var window = new FakeWindowProvider(new IntPtr(0x7777), "WeiXin.exe");
        var cfg = new AppConfig.OutputSection
        {
            PasteDefault = false,
            RestoreClipboard = true,
            PasteApps = ["Weixin.exe", "Telegram.exe", "Notepad.exe"],
            TrashPuncApps = ["Weixin.exe"],
        };

        var dispatcher = new TextOutputDispatcher(cfg, logger, window, typer, paster);
        var payload = new ResultPayload { TextNormal = "你好。", TextStripped = "你好" };

        bool ok = dispatcher.Dispatch(payload);

        Assert.True(ok);
        Assert.False(clip.SetTempTextCalled);
        Assert.Equal("ORIGINAL_CLIPBOARD_CONTENT", clip.CurrentText); // Untouched!
        Assert.Empty(pasteSender.SentBatches);
        Assert.Single(typeSender.SentBatches);
        // Should have typed TextStripped ("你好", 4 Unicode events) because WeiXin.exe matches Weixin.exe!
        Assert.Equal(4, typeSender.SentBatches[0].Length);
    }

    [Fact]
    public void TryPaste_HandlesCloseClipboardFormatSynthesisSequenceIncrement()
    {
        // Real Win32 CloseClipboard() synthesizes CF_LOCALE/CF_TEXT/CF_OEMTEXT and bumps the
        // clipboard sequence number while keeping our private message-only HWND as owner.
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        clip.OnClose = () =>
        {
            if (clip.SetTempTextCalled && !clip.RestoreCalled)
            {
                clip.SequenceNumber += 3;
            }
        };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.Single(sender.SentBatches);
        Assert.True(clip.RestoreCalled);
        Assert.Equal("ORIGINAL_CLIPBOARD_CONTENT", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_WhenForeignAppChangesClipboardBeforeCtrlV_AbortsWithoutPastingOrClobbering()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        // Simulate another app overwriting clipboard right after CloseClipboard() and before Ctrl+V.
        clip.OnClose = () =>
        {
            if (clip.SetTempTextCalled)
            {
                clip.CurrentText = "FOREIGN_APP_CLIPBOARD";
                clip.SequenceNumber++;
                clip.OwnerIsCurrent = false;
            }
        };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.ClipboardChanged, status);
        Assert.Empty(sender.SentBatches); // Did NOT paste foreign content!
        Assert.False(clip.RestoreCalled); // Did NOT overwrite foreign content!
        Assert.Equal("FOREIGN_APP_CLIPBOARD", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_PartialCtrlV_BalancesControlKeyUpAndDispatcherDoesNotDoubleInject()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        var pasteSender = new FakeInputSender { OverrideFirstSendReturn = 2U }; // Ctrl Down + V Down sent, V Up + Ctrl Up blocked!
        var typeSender = new FakeInputSender();

        var paster = new SafeClipboardPaster(logger, clip, pasteSender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var typer = new KeyboardTextInjector(logger, typeSender);
        var window = new FakeWindowProvider(new IntPtr(0x6666), "Weixin.exe");
        var cfg = new AppConfig.OutputSection
        {
            PasteDefault = false,
            RestoreClipboard = true,
            PasteApps = ["Weixin.exe"],
            TrashPuncApps = ["Weixin.exe"],
        };

        var dispatcher = new TextOutputDispatcher(cfg, logger, window, typer, paster);
        bool ok = dispatcher.Dispatch(new ResultPayload { TextNormal = "你好。", TextStripped = "你好" });

        Assert.False(ok);
        // sent == 2 delivered Ctrl Down + V Down, so both V Up and Ctrl Up must be balanced.
        Assert.Equal(2, pasteSender.SentBatches.Count);
        Assert.Equal(2, pasteSender.SentBatches[1].Length);
        Assert.Equal(Win32.VK_V, pasteSender.SentBatches[1][0].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, pasteSender.SentBatches[1][0].U.ki.dwFlags);
        Assert.Equal(Win32.VK_CONTROL, pasteSender.SentBatches[1][1].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, pasteSender.SentBatches[1][1].U.ki.dwFlags);
        // Must NOT fall back to typing after partial Ctrl+V delivery.
        Assert.Empty(typeSender.SentBatches);
    }

    [Fact]
    public void TryPaste_PreMutationWriteFailure_SkipsRollbackAndLeavesClipboardUntouched()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend { SetTempFailBeforeMutation = true };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.WriteFailed, status);
        Assert.False(clip.RestoreCalled);
        Assert.Equal("ORIGINAL_CLIPBOARD_CONTENT", clip.CurrentText);
        Assert.Equal(10U, clip.SequenceNumber);
        Assert.Empty(sender.SentBatches);
    }

    [Fact]
    public void TryPaste_PostMutationWriteFailure_RollsBackOriginalClipboard()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend { SetTempFailAfterMutation = true };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.WriteFailed, status);
        Assert.True(clip.RestoreCalled);
        Assert.Equal("ORIGINAL_CLIPBOARD_CONTENT", clip.CurrentText);
        Assert.Empty(sender.SentBatches);
    }

    [Fact]
    public void TryPaste_SkipsRestoreWhenOwnershipLostWithUnchangedSequenceAfterPaste()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        var sender = new FakeInputSender
        {
            OnSend = () =>
            {
                clip.CurrentText = "FOREIGN_OWNED_SAME_SEQ";
                clip.OwnerIsCurrent = false;
            },
        };
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.False(clip.RestoreCalled);
        Assert.Equal("FOREIGN_OWNED_SAME_SEQ", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_SkipsRestoreWhenOwnershipLostDuringRestoreLockAcquisition()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        clip.OnOpen = openCount =>
        {
            // Second TryOpenWithRetries is inside TryRestoreIfUnchanged.
            if (openCount == 2)
            {
                clip.CurrentText = "FOREIGN_RACING_RESTORE_LOCK";
                clip.OwnerIsCurrent = false;
            }
        };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.False(clip.RestoreCalled);
        Assert.Equal("FOREIGN_RACING_RESTORE_LOCK", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_WhenClipboardChangesDuringModifierRelease_AbortsBeforeCtrlV()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend();
        var sender = new FakeInputSender();
        sender.DownModifiers.Add(Win32.VK_LMENU);
        sender.OnSend = () =>
        {
            // First Send is releasing held Alt modifier; simulate foreign clipboard takeover during it.
            if (sender.SentBatches.Count == 1)
            {
                clip.CurrentText = "FOREIGN_DURING_MODIFIER_RELEASE";
                clip.OwnerIsCurrent = false;
            }
        };
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.ClipboardChanged, status);
        Assert.Single(sender.SentBatches); // Only modifier release was sent; Ctrl+V was aborted!
        Assert.False(clip.RestoreCalled);
        Assert.Equal("FOREIGN_DURING_MODIFIER_RELEASE", clip.CurrentText);
    }

    [Fact]
    public void TryPaste_WhenRestoreOpenFailsAfterBoundedRetries_ReturnsRestoreFailed()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend
        {
            // Open #1 (initial write) succeeds; all restore retries fail to open.
            OpenPredicate = openCount => openCount == 1,
        };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 3, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.RestoreFailed, status);
        Assert.Single(sender.SentBatches); // Ctrl+V succeeded
        Assert.Equal(4, clip.OpenAttemptsObserved); // 1 write open + 3 bounded restore retries
        Assert.False(clip.RestoreCalled);
    }

    [Fact]
    public void TryPaste_WhenRestoreWriteFails_ReturnsRestoreFailed()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend { RestoreSucceeds = false };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 3, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.RestoreFailed, status);
        Assert.Single(sender.SentBatches);
        Assert.True(clip.RestoreCalled);
    }

    [Fact]
    public void TryPaste_WhenOwnershipLostBetweenRestoreOpenRetries_ReturnsSucceededWithoutClobbering()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var clip = new FakeClipboardBackend
        {
            OpenPredicate = openCount => openCount == 1, // First restore open fails
        };
        clip.OnOpen = openCount =>
        {
            if (openCount == 2)
            {
                // Foreign app takes clipboard before the next restore retry.
                clip.CurrentText = "USER_COPIED_DURING_RETRY";
                clip.OwnerIsCurrent = false;
            }
        };
        var sender = new FakeInputSender();
        var paster = new SafeClipboardPaster(logger, clip, sender, openAttempts: 3, openRetryDelayMs: 1, restoreDelayMs: 0);
        var window = new FakeWindowProvider(new IntPtr(0x5555), "Notepad.exe");

        ClipboardPasteStatus status = paster.TryPaste("dictated", new IntPtr(0x5555), window, restoreClipboard: true, "Notepad.exe");

        Assert.Equal(ClipboardPasteStatus.Succeeded, status);
        Assert.Equal(2, clip.OpenAttemptsObserved); // Stopped retrying immediately once ownership changed!
        Assert.False(clip.RestoreCalled);
        Assert.Equal("USER_COPIED_DURING_RETRY", clip.CurrentText);
    }

    [Fact]
    public void Win32ClipboardBackend_CreatesOwnedMessageWindowAndRegistersExcludeFormatWithoutMutatingClipboard()
    {
        // Always-safe STA check: verifies owned HWND creation and ExcludeClipboardContentFromMonitorProcessing
        // registration without mutating the user's live clipboard.
        Exception? threadEx = null;
        var sta = new Thread(() =>
        {
            try
            {
                uint excludeFmt = Win32.RegisterClipboardFormatW(Win32ClipboardBackend.ExcludeFromMonitorFormatName);
                Assert.NotEqual(0U, excludeFmt);

                var backend = new Win32ClipboardBackend();
                using (IDisposable scope = backend.BeginOwnerScope())
                {
                    Assert.NotEqual(IntPtr.Zero, backend.OwnerHwnd);

                    // OpenClipboard requires an unlocked interactive desktop; verify clean open/close when available.
                    if (backend.TryOpenWithRetries(3, 10))
                    {
                        backend.Close();
                    }

                    // Opt-in live clipboard mutation round-trip for isolated interactive test desktops only.
                    if (string.Equals(Environment.GetEnvironmentVariable("VOICE_INPUT_RUN_LIVE_CLIPBOARD_TEST"), "1", StringComparison.Ordinal))
                    {
                        Assert.True(backend.TryOpenWithRetries(5, 15));
                        ClipboardSnapshot? original;
                        try
                        {
                            Assert.True(backend.TryBackupOpenClipboard(out original));
                            Assert.NotNull(original);
                            Assert.True(backend.TrySetTemporaryTextOpenClipboard("voice-input-sta-test", out bool mutated));
                            Assert.True(mutated);
                            Assert.NotEqual(IntPtr.Zero, Win32.GetClipboardData(Win32.CF_UNICODETEXT));
                            Assert.NotEqual(IntPtr.Zero, Win32.GetClipboardData(excludeFmt));
                        }
                        finally
                        {
                            backend.Close();
                        }

                        Assert.True(backend.IsOwnerCurrent());
                        uint seqAfterClose = backend.GetSequenceNumber();

                        Assert.True(backend.TryOpenWithRetries(10, 15));
                        try
                        {
                            if (backend.GetSequenceNumber() == seqAfterClose && backend.IsOwnerCurrent())
                            {
                                Assert.True(backend.TryRestoreOpenClipboard(original!));
                            }
                        }
                        finally
                        {
                            backend.Close();
                        }
                    }
                }

                Assert.Equal(IntPtr.Zero, backend.OwnerHwnd);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.Null(threadEx);
    }
}
