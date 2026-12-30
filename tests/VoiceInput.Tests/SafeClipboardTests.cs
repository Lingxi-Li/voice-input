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
        public bool IsVirtualKeyDown(ushort vk) => false;
        public ushort MapVirtualKeyToScanCode(ushort vk) => 0x2F;
    }

    private sealed class FakeClipboardBackend : IClipboardBackend
    {
        private sealed class DummyScope : IDisposable { public void Dispose() { } }

        public bool OpenSucceeds { get; set; } = true;
        public bool BackupSucceeds { get; set; } = true;
        public bool OwnerIsCurrent { get; set; } = true;
        public uint SequenceNumber { get; set; } = 10;
        public string CurrentText { get; set; } = "ORIGINAL_CLIPBOARD_CONTENT";
        public bool SetTempTextCalled { get; private set; }
        public bool RestoreCalled { get; private set; }
        public Action? OnClose { get; set; }

        public IDisposable BeginOwnerScope() => new DummyScope();
        public bool TryOpenWithRetries(int maxAttempts, int retryDelayMs) => OpenSucceeds;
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

        public bool TrySetTemporaryTextOpenClipboard(string text)
        {
            SetTempTextCalled = true;
            CurrentText = text;
            SequenceNumber++;
            return true;
        }

        public bool TryRestoreOpenClipboard(ClipboardSnapshot snapshot)
        {
            RestoreCalled = true;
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
        // Must have emitted a balancing VK_CONTROL KeyUp so Ctrl is not left stuck down.
        Assert.Equal(2, pasteSender.SentBatches.Count);
        Assert.Single(pasteSender.SentBatches[1]);
        Assert.Equal(Win32.VK_CONTROL, pasteSender.SentBatches[1][0].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, pasteSender.SentBatches[1][0].U.ki.dwFlags);
        // Must NOT fall back to typing after partial Ctrl+V delivery.
        Assert.Empty(typeSender.SentBatches);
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
                        uint seqAfterSet;
                        try
                        {
                            Assert.True(backend.TryBackupOpenClipboard(out original));
                            Assert.NotNull(original);
                            Assert.True(backend.TrySetTemporaryTextOpenClipboard("voice-input-sta-test"));
                            Assert.NotEqual(IntPtr.Zero, Win32.GetClipboardData(Win32.CF_UNICODETEXT));
                            Assert.NotEqual(IntPtr.Zero, Win32.GetClipboardData(excludeFmt));
                            seqAfterSet = backend.GetSequenceNumber();
                        }
                        finally
                        {
                            backend.Close();
                        }

                        Assert.True(backend.TryOpenWithRetries(10, 15));
                        try
                        {
                            if (backend.GetSequenceNumber() == seqAfterSet)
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
