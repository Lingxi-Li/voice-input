using VoiceInput.Ipc;
using VoiceInput.Native;
using VoiceInput.Output;
using Xunit;

namespace VoiceInput.Tests;

public sealed class TextOutputAndWindowTests
{
    private sealed class FakeWindowProvider(IntPtr hwnd, string processName) : IForegroundWindowProvider
    {
        public IntPtr CurrentHwnd { get; set; } = hwnd;
        public string ProcessName { get; set; } = processName;

        public ForegroundWindowInfo GetForegroundWindowInfo() => new(CurrentHwnd, 1234, ProcessName);
        public IntPtr GetForegroundHwnd() => CurrentHwnd;
    }

    private sealed class FakeInputSender : IInputSender
    {
        public List<Win32.INPUT[]> SentBatches { get; } = [];
        public HashSet<ushort> HeldKeys { get; } = [];
        public bool FailSend { get; set; }
        public int SimulatedLastError { get; set; }

        public uint Send(Win32.INPUT[] inputs)
        {
            SentBatches.Add(inputs);
            return FailSend ? 0U : (uint)inputs.Length;
        }

        public int GetLastError() => SimulatedLastError;
        public bool IsVirtualKeyDown(ushort vk) => HeldKeys.Contains(vk);
        public ushort MapVirtualKeyToScanCode(ushort vk) => vk == Win32.VK_RETURN ? (ushort)0x1C : (ushort)0x2F;
    }

    [Theory]
    [InlineData("Weixin.exe", true, true)]
    [InlineData("WeiXin.exe", true, true)]
    [InlineData("WEIXIN.EXE", true, true)]
    [InlineData("Notepad.exe", false, true)]
    [InlineData("notepad.exe", false, true)]
    [InlineData("Telegram.exe", false, true)]
    [InlineData("TELEGRAM.EXE", false, true)]
    [InlineData("Code.exe", false, false)]
    [InlineData("mstsc.exe", false, false)]
    public void OutputRoutingPolicy_MatchesProcessNamesCaseInsensitively(
        string processName,
        bool expectedStrip,
        bool expectedPaste)
    {
        var outputCfg = new AppConfig.OutputSection
        {
            PasteDefault = false,
            RestoreClipboard = true,
            PasteApps = ["Weixin.exe", "Telegram.exe", "Notepad.exe"],
            TrashPuncApps = ["Weixin.exe"],
        };

        var result = new ResultPayload
        {
            TextNormal = "这是一句超过八个字的测试句子，末尾带标点。",
            TextStripped = "这是一句超过八个字的测试句子，末尾带标点",
        };

        Assert.Equal(expectedStrip, OutputRoutingPolicy.ShouldStripTrailingPunc(processName, outputCfg));
        Assert.Equal(expectedPaste, OutputRoutingPolicy.ShouldUsePaste(processName, outputCfg));
        Assert.Equal(
            expectedStrip ? result.TextStripped : result.TextNormal,
            OutputRoutingPolicy.SelectText(result, processName, outputCfg));
    }

    [Fact]
    public void BuildBatchedUnicodeInputs_HandlesAsciiCjkNewlinesAndSurrogatePairsAcrossBatchBoundary()
    {
        // 63 BMP chars (126 events) + surrogate pair '🎉' (4 events) straddles the 128-event batch boundary!
        string prefix = new('a', 63);
        string text = prefix + "🎉Hi世界\r\nA\n🎉";
        List<Win32.INPUT[]> batches = KeyboardTextInjector.BuildBatchedUnicodeInputs(
            text,
            static vk => (ushort)(vk == Win32.VK_RETURN ? 0x1C : 0));

        // First batch must stop at 126 events so the 4-event surrogate pair is never split across batches.
        Assert.Equal(2, batches.Count);
        Assert.Equal(126, batches[0].Length);

        Win32.INPUT[] tail = batches[1];
        // Tail: '🎉'(4) + 'H'(2) + 'i'(2) + '世'(2) + '界'(2) + '\r\n'(2) + 'A'(2) + '\n'(2) + '🎉'(4) = 22 events.
        Assert.Equal(22, tail.Length);

        // Leading surrogate pair '🎉' -> High Down, Low Down, High Up, Low Up
        Assert.Equal((ushort)0xD83C, tail[0].U.ki.wScan);
        Assert.Equal(Win32.KEYEVENTF_UNICODE, tail[0].U.ki.dwFlags);
        Assert.Equal((ushort)0xDF89, tail[1].U.ki.wScan);
        Assert.Equal(Win32.KEYEVENTF_UNICODE, tail[1].U.ki.dwFlags);
        Assert.Equal((ushort)0xD83C, tail[2].U.ki.wScan);
        Assert.Equal(Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP, tail[2].U.ki.dwFlags);
        Assert.Equal((ushort)0xDF89, tail[3].U.ki.wScan);
        Assert.Equal(Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP, tail[3].U.ki.dwFlags);

        // 'H' down/up
        Assert.Equal(0, tail[4].U.ki.wVk);
        Assert.Equal((ushort)'H', tail[4].U.ki.wScan);

        // '世' down
        Assert.Equal((ushort)'世', tail[8].U.ki.wScan);

        // '\r\n' -> VK_RETURN down/up
        Assert.Equal(Win32.VK_RETURN, tail[12].U.ki.wVk);
        Assert.Equal(0U, tail[12].U.ki.dwFlags);
        Assert.Equal(Win32.VK_RETURN, tail[13].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, tail[13].U.ki.dwFlags);

        // '\n' -> VK_RETURN down/up
        Assert.Equal(Win32.VK_RETURN, tail[16].U.ki.wVk);
        Assert.Equal(Win32.VK_RETURN, tail[17].U.ki.wVk);
    }

    [Fact]
    public void TryTypeText_ReVerifiesForegroundHwndAndReleasesHeldModifiers()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var sender = new FakeInputSender();
        sender.HeldKeys.Add(Win32.VK_LCONTROL);
        var injector = new KeyboardTextInjector(logger, sender);
        var window = new FakeWindowProvider(new IntPtr(0x1001), "Code.exe");

        // Matching HWND succeeds and releases held LCtrl first.
        Assert.True(injector.TryTypeText("ab", new IntPtr(0x1001), window, "Code.exe"));
        Assert.Equal(2, sender.SentBatches.Count);
        Assert.Single(sender.SentBatches[0]);
        Assert.Equal(Win32.VK_LCONTROL, sender.SentBatches[0][0].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, sender.SentBatches[0][0].U.ki.dwFlags);

        // Changed HWND aborts before sending anything.
        sender.SentBatches.Clear();
        window.CurrentHwnd = new IntPtr(0x2002);
        Assert.False(injector.TryTypeText("ab", new IntPtr(0x1001), window, "Code.exe"));
        Assert.Empty(sender.SentBatches);
    }

    [Fact]
    public void TryTypeText_UipiBlockLogsWarningWithoutLeakingDictatedText()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_log_test_{Guid.NewGuid():N}");
        const string secretDictatedText = "SUPER_SECRET_DICTATION_PHRASE_98765";
        try
        {
            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            {
                var sender = new FakeInputSender { FailSend = true, SimulatedLastError = Win32.ERROR_ACCESS_DENIED };
                var injector = new KeyboardTextInjector(logger, sender);
                var window = new FakeWindowProvider(new IntPtr(0x1001), "ElevatedApp.exe");

                Assert.False(injector.TryTypeText(secretDictatedText, new IntPtr(0x1001), window, "ElevatedApp.exe"));
            }

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("UIPI", logText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretDictatedText, logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    private sealed class FailingRestoreClipboardBackend : IClipboardBackend
    {
        private sealed class DummyScope : IDisposable { public void Dispose() { } }
        private uint _seq = 1;
        public IDisposable BeginOwnerScope() => new DummyScope();
        public bool TryOpenWithRetries(int maxAttempts, int retryDelayMs) => true;
        public void Close() { }
        public uint GetSequenceNumber() => _seq;
        public bool IsOwnerCurrent() => true;
        public bool TryBackupOpenClipboard(out ClipboardSnapshot? snapshot)
        {
            snapshot = new ClipboardSnapshot([new ClipboardEntry(Win32.CF_UNICODETEXT, System.Text.Encoding.Unicode.GetBytes("orig\0"))]);
            return true;
        }
        public bool TrySetTemporaryTextOpenClipboard(string text, out bool clipboardMutated)
        {
            clipboardMutated = true;
            _seq++;
            return true;
        }
        public bool TryRestoreOpenClipboard(ClipboardSnapshot snapshot) => false;
    }

    [Fact]
    public void Dispatch_WhenPasteReturnsRestoreFailed_LogsWarningAndDoesNotFallbackToTyping()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_restore_fail_log_{Guid.NewGuid():N}");
        const string secretText = "DO_NOT_DOUBLE_INJECT_SECRET_123";
        try
        {
            var pasteSender = new FakeInputSender();
            var typeSender = new FakeInputSender();
            var window = new FakeWindowProvider(new IntPtr(0x4242), "Notepad.exe");
            var cfg = new AppConfig.OutputSection
            {
                PasteDefault = false,
                RestoreClipboard = true,
                PasteApps = ["Notepad.exe"],
                TrashPuncApps = ["Weixin.exe"],
            };

            bool ok;
            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            {
                var paster = new SafeClipboardPaster(logger, new FailingRestoreClipboardBackend(), pasteSender, openAttempts: 2, openRetryDelayMs: 1, restoreDelayMs: 0);
                var typer = new KeyboardTextInjector(logger, typeSender);
                var dispatcher = new TextOutputDispatcher(cfg, logger, window, typer, paster);
                ok = dispatcher.Dispatch(new ResultPayload { TextNormal = secretText, TextStripped = secretText });
            }

            Assert.False(ok);
            Assert.Single(pasteSender.SentBatches); // Ctrl+V was sent once
            Assert.Empty(typeSender.SentBatches);   // Never fell back to Unicode typing (no double injection!)

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("failed to restore previous clipboard", logText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretText, logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }
}
