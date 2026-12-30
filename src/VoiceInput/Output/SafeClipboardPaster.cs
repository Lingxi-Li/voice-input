using System.Runtime.InteropServices;
using System.Text;
using VoiceInput.Native;

namespace VoiceInput.Output;

public enum ClipboardPasteStatus
{
    Succeeded,
    RestoreFailed,
    FocusChanged,
    ClipboardChanged,
    BackupFailed,
    WriteFailed,
    PasteSendFailed,
}

public sealed record ClipboardEntry(uint Format, byte[] Data);

public sealed record ClipboardSnapshot(IReadOnlyList<ClipboardEntry> Entries);

public interface IClipboardBackend
{
    IDisposable BeginOwnerScope();
    bool TryOpenWithRetries(int maxAttempts, int retryDelayMs);
    void Close();
    bool TryBackupOpenClipboard(out ClipboardSnapshot? snapshot);
    bool TrySetTemporaryTextOpenClipboard(string text, out bool clipboardMutated);
    bool TryRestoreOpenClipboard(ClipboardSnapshot snapshot);
    uint GetSequenceNumber();
    bool IsOwnerCurrent();
}

/// <summary>
/// Win32 clipboard backend operating on an STA thread with an owned message-only HWND,
/// strict lossless HGLOBAL backup (rejecting non-reconstructible formats),
/// mandatory ExcludeClipboardContentFromMonitorProcessing tagging, and sequence-number validation.
/// </summary>
internal sealed class Win32ClipboardBackend : IClipboardBackend
{
    public const string ExcludeFromMonitorFormatName = "ExcludeClipboardContentFromMonitorProcessing";

    private static readonly HashSet<uint> AllowlistedStandardFormats =
    [
        Win32.CF_UNICODETEXT,
        Win32.CF_TEXT,
        Win32.CF_OEMTEXT,
        Win32.CF_LOCALE,
        Win32.CF_DIB,
        Win32.CF_DIBV5,
        Win32.CF_HDROP,
        Win32.CF_TIFF,
        Win32.CF_RIFF,
        Win32.CF_WAVE,
    ];

    private static readonly HashSet<string> AllowlistedRegisteredFormatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HTML Format",
        "Rich Text Format",
        "CSV",
        "PNG",
        "JFIF",
        "GIF",
        "image/png",
        "FileNameW",
        "FileName",
        "Preferred DropEffect",
        "UniformResourceLocatorW",
        "UniformResourceLocator",
    };

    private static readonly HashSet<string> IgnoredMetadataFormatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ExcludeFromMonitorFormatName,
        "CanIncludeInClipboardHistory",
        "CanUploadClipboardDataToCloud",
        "Clipboard Viewer Ignore",
        "DataObject",
        "Ole Private Data",
        "Chromium internal source RFH token",
    };

    private readonly uint _excludeFromMonitorFormat;
    private IntPtr _ownerHwnd;

    internal IntPtr OwnerHwnd => _ownerHwnd;

    public Win32ClipboardBackend()
    {
        _excludeFromMonitorFormat = Win32.RegisterClipboardFormatW(ExcludeFromMonitorFormatName);
    }

    public IDisposable BeginOwnerScope()
    {
        var window = new NativeWindow();
        window.CreateHandle(new CreateParams
        {
            Caption = string.Empty,
            Parent = Win32.HWND_MESSAGE,
        });

        _ownerHwnd = window.Handle;
        return new OwnerScope(this, window);
    }

    private sealed class OwnerScope(Win32ClipboardBackend owner, NativeWindow window) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._ownerHwnd = IntPtr.Zero;
            if (window.Handle != IntPtr.Zero)
            {
                window.DestroyHandle();
            }
        }
    }

    public bool TryOpenWithRetries(int maxAttempts, int retryDelayMs)
    {
        if (_ownerHwnd == IntPtr.Zero)
        {
            return false;
        }

        for (int i = 0; i < maxAttempts; i++)
        {
            if (Win32.OpenClipboard(_ownerHwnd))
            {
                return true;
            }
            if (i + 1 < maxAttempts)
            {
                Thread.Sleep(retryDelayMs);
            }
        }
        return false;
    }

    public void Close()
    {
        Win32.CloseClipboard();
    }

    public uint GetSequenceNumber() => Win32.GetClipboardSequenceNumber();

    public bool IsOwnerCurrent() => _ownerHwnd != IntPtr.Zero && Win32.GetClipboardOwner() == _ownerHwnd;

    public bool TryBackupOpenClipboard(out ClipboardSnapshot? snapshot)
    {
        snapshot = null;
        var allFormats = new List<uint>();
        uint fmt = 0;
        while (true)
        {
            fmt = Win32.EnumClipboardFormats(fmt);
            if (fmt == 0)
            {
                if (Marshal.GetLastWin32Error() != Win32.ERROR_SUCCESS)
                {
                    return false;
                }
                break;
            }
            allFormats.Add(fmt);
        }

        if (allFormats.Count == 0)
        {
            snapshot = new ClipboardSnapshot([]);
            return true;
        }

        bool hasDib = allFormats.Contains(Win32.CF_DIB) || allFormats.Contains(Win32.CF_DIBV5);
        var entries = new List<ClipboardEntry>();

        foreach (uint format in allFormats)
        {
            if (format is Win32.CF_BITMAP or Win32.CF_PALETTE)
            {
                if (hasDib)
                {
                    // Windows synthesizes CF_BITMAP/CF_PALETTE automatically from CF_DIB/CF_DIBV5.
                    continue;
                }
                return false;
            }

            if (AllowlistedStandardFormats.Contains(format))
            {
                if (!TryCopyHGlobalFormat(format, out byte[]? data))
                {
                    return false;
                }
                entries.Add(new ClipboardEntry(format, data!));
                continue;
            }

            if (format >= 0xC000)
            {
                string? name = TryGetRegisteredFormatName(format);
                if (name is not null && IgnoredMetadataFormatNames.Contains(name))
                {
                    continue;
                }
                if (name is not null && AllowlistedRegisteredFormatNames.Contains(name))
                {
                    if (!TryCopyHGlobalFormat(format, out byte[]? data))
                    {
                        return false;
                    }
                    entries.Add(new ClipboardEntry(format, data!));
                    continue;
                }
            }

            // Refuse to silently drop any unknown or non-HGLOBAL format (e.g. Excel Biff12,
            // CF_ENHMETAFILE, proprietary app objects) so user clipboard data is never lost.
            return false;
        }

        if (entries.Count == 0)
        {
            return false;
        }

        snapshot = new ClipboardSnapshot(entries);
        return true;
    }

    public bool TrySetTemporaryTextOpenClipboard(string text, out bool clipboardMutated)
    {
        clipboardMutated = false;

        // Require the clipboard history/cloud-sync exclusion format before publishing dictated text.
        if (_excludeFromMonitorFormat == 0)
        {
            return false;
        }

        if (!Win32.EmptyClipboard())
        {
            return false;
        }

        clipboardMutated = true;

        if (!TrySetHGlobalFormat(_excludeFromMonitorFormat, [0, 0, 0, 0]))
        {
            return false;
        }

        byte[] utf16 = Encoding.Unicode.GetBytes(text + "\0");
        return TrySetHGlobalFormat(Win32.CF_UNICODETEXT, utf16);
    }

    public bool TryRestoreOpenClipboard(ClipboardSnapshot snapshot)
    {
        if (!Win32.EmptyClipboard())
        {
            return false;
        }

        if (snapshot.Entries.Count > 0 && _excludeFromMonitorFormat != 0)
        {
            // Prevent Windows Clipboard History from logging a duplicate item when restoring backup.
            _ = TrySetHGlobalFormat(_excludeFromMonitorFormat, [0, 0, 0, 0]);
        }

        foreach (ClipboardEntry entry in snapshot.Entries)
        {
            if (!TrySetHGlobalFormat(entry.Format, entry.Data))
            {
                return false;
            }
        }

        return true;
    }

    private static unsafe string? TryGetRegisteredFormatName(uint format)
    {
        char[] buf = new char[256];
        fixed (char* ptr = buf)
        {
            int len = Win32.GetClipboardFormatNameW(format, ptr, buf.Length);
            return len > 0 ? new string(buf, 0, len) : null;
        }
    }

    private static bool TryCopyHGlobalFormat(uint format, out byte[]? data)
    {
        data = null;
        IntPtr hMem = Win32.GetClipboardData(format);
        if (hMem == IntPtr.Zero)
        {
            return false;
        }

        nuint size = Win32.GlobalSize(hMem);
        if (size == 0 || size > 128UL * 1024 * 1024)
        {
            return false;
        }

        IntPtr locked = Win32.GlobalLock(hMem);
        if (locked == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            byte[] copy = new byte[(int)size];
            Marshal.Copy(locked, copy, 0, copy.Length);
            data = copy;
            return true;
        }
        finally
        {
            Win32.GlobalUnlock(hMem);
        }
    }

    private static bool TrySetHGlobalFormat(uint format, byte[] data)
    {
        IntPtr hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (nuint)data.Length);
        if (hMem == IntPtr.Zero)
        {
            return false;
        }

        IntPtr locked = Win32.GlobalLock(hMem);
        if (locked == IntPtr.Zero)
        {
            Win32.GlobalFree(hMem);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, locked, data.Length);
        }
        finally
        {
            Win32.GlobalUnlock(hMem);
        }

        if (Win32.SetClipboardData(format, hMem) == IntPtr.Zero)
        {
            Win32.GlobalFree(hMem);
            return false;
        }

        // Clipboard now owns hMem.
        return true;
    }
}

/// <summary>
/// Safe STA clipboard paste-and-restore injector for paste_apps (e.g. Weixin.exe, Notepad.exe, Telegram.exe).
///
/// Guarantees:
/// - Runs all clipboard operations on an STA thread with open retries.
/// - Never overwrites the clipboard if reliable deep-copy backup fails.
/// - Tags temporary text with ExcludeClipboardContentFromMonitorProcessing.
/// - Restores the backup only when GetClipboardSequenceNumber() is unchanged.
/// </summary>
public sealed class SafeClipboardPaster
{
    private readonly IClipboardBackend _clipboard;
    private readonly IInputSender _inputSender;
    private readonly AppLogger _logger;
    private readonly int _openAttempts;
    private readonly int _openRetryDelayMs;
    private readonly int _restoreDelayMs;

    public SafeClipboardPaster(
        AppLogger logger,
        IClipboardBackend? clipboard = null,
        int openAttempts = 10,
        int openRetryDelayMs = 15,
        int restoreDelayMs = 120)
        : this(logger, clipboard, null, openAttempts, openRetryDelayMs, restoreDelayMs)
    {
    }

    internal SafeClipboardPaster(
        AppLogger logger,
        IClipboardBackend? clipboard,
        IInputSender? inputSender,
        int openAttempts = 10,
        int openRetryDelayMs = 15,
        int restoreDelayMs = 120)
    {
        _logger = logger;
        _clipboard = clipboard ?? new Win32ClipboardBackend();
        _inputSender = inputSender ?? new Win32InputSender();
        _openAttempts = Math.Max(1, openAttempts);
        _openRetryDelayMs = Math.Max(1, openRetryDelayMs);
        _restoreDelayMs = Math.Max(0, restoreDelayMs);
    }

    public ClipboardPasteStatus TryPaste(
        string text,
        IntPtr expectedHwnd,
        IForegroundWindowProvider windowProvider,
        bool restoreClipboard,
        string processName)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ExecutePasteOnSta(text, expectedHwnd, windowProvider, restoreClipboard, processName);
        }

        ClipboardPasteStatus result = ClipboardPasteStatus.BackupFailed;
        Exception? captured = null;

        var staThread = new Thread(() =>
        {
            try
            {
                result = ExecutePasteOnSta(text, expectedHwnd, windowProvider, restoreClipboard, processName);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "voice-input-sta-clipboard",
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (captured is not null)
        {
            _logger.Warning("ClipboardPaster", $"STA clipboard operation failed ({captured.GetType().Name}).");
            return ClipboardPasteStatus.BackupFailed;
        }

        return result;
    }

    private ClipboardPasteStatus ExecutePasteOnSta(
        string text,
        IntPtr expectedHwnd,
        IForegroundWindowProvider windowProvider,
        bool restoreClipboard,
        string processName)
    {
        if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
        {
            _logger.Warning("ClipboardPaster", $"Aborted paste: foreground HWND changed before clipboard access (app={processName}).");
            return ClipboardPasteStatus.FocusChanged;
        }

        using IDisposable ownerScope = _clipboard.BeginOwnerScope();

        ClipboardSnapshot? backup = null;

        if (!_clipboard.TryOpenWithRetries(_openAttempts, _openRetryDelayMs))
        {
            _logger.Warning("ClipboardPaster", $"Could not open clipboard after {_openAttempts} attempts; leaving clipboard untouched.");
            return ClipboardPasteStatus.BackupFailed;
        }

        try
        {
            if (restoreClipboard && !_clipboard.TryBackupOpenClipboard(out backup))
            {
                _logger.Warning("ClipboardPaster", "Clipboard backup failed or encountered a non-reconstructible format; leaving clipboard untouched.");
                return ClipboardPasteStatus.BackupFailed;
            }

            if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
            {
                _logger.Warning("ClipboardPaster", $"Aborted paste: foreground HWND changed before writing clipboard (app={processName}).");
                return ClipboardPasteStatus.FocusChanged;
            }

            if (!_clipboard.TrySetTemporaryTextOpenClipboard(text, out bool clipboardMutated))
            {
                _logger.Warning("ClipboardPaster", "Failed to write temporary dictation text or exclusion format to clipboard.");
                if (clipboardMutated && restoreClipboard && backup is not null)
                {
                    if (!_clipboard.TryRestoreOpenClipboard(backup))
                    {
                        _logger.Warning("ClipboardPaster", "Failed to roll back clipboard backup after temporary write failure.");
                    }
                }
                return ClipboardPasteStatus.WriteFailed;
            }
        }
        finally
        {
            _clipboard.Close();
        }

        // Windows synthesizes companion text formats (CF_LOCALE, CF_TEXT, CF_OEMTEXT) inside
        // CloseClipboard(), incrementing GetClipboardSequenceNumber() after SetClipboardData().
        // Capture the post-close sequence number while confirming our private owner HWND still owns
        // the clipboard so a foreign concurrent copy cannot spoof ownership.
        if (!_clipboard.IsOwnerCurrent())
        {
            _logger.Warning("ClipboardPaster", $"Clipboard changed before Ctrl+V; aborting paste to avoid pasting foreign content (app={processName}).");
            return ClipboardPasteStatus.ClipboardChanged;
        }

        uint sequenceAfterSet = _clipboard.GetSequenceNumber();

        if (!_clipboard.IsOwnerCurrent() || _clipboard.GetSequenceNumber() != sequenceAfterSet)
        {
            _logger.Warning("ClipboardPaster", $"Clipboard changed before Ctrl+V; aborting paste to avoid pasting foreign content (app={processName}).");
            return ClipboardPasteStatus.ClipboardChanged;
        }

        if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
        {
            _logger.Warning("ClipboardPaster", $"Foreground HWND changed before Ctrl+V; restoring clipboard without pasting (app={processName}).");
            TryRestoreIfUnchanged(restoreClipboard, backup, sequenceAfterSet);
            return ClipboardPasteStatus.FocusChanged;
        }

        // Release held modifiers so Ctrl+V does not become Ctrl+Alt+V / Ctrl+Shift+V.
        if (!KeyboardTextInjector.ReleaseHeldModifiers(_inputSender, includeControl: true))
        {
            _logger.Warning("ClipboardPaster", $"Failed to release held modifiers before Ctrl+V (app={processName}).");
            TryRestoreIfUnchanged(restoreClipboard, backup, sequenceAfterSet);
            return ClipboardPasteStatus.PasteSendFailed;
        }

        if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
        {
            _logger.Warning("ClipboardPaster", $"Foreground HWND changed after modifier release; restoring clipboard without pasting (app={processName}).");
            TryRestoreIfUnchanged(restoreClipboard, backup, sequenceAfterSet);
            return ClipboardPasteStatus.FocusChanged;
        }

        if (_clipboard.GetSequenceNumber() != sequenceAfterSet || !_clipboard.IsOwnerCurrent())
        {
            _logger.Warning("ClipboardPaster", $"Clipboard changed right before Ctrl+V; aborting paste to avoid pasting foreign content (app={processName}).");
            return ClipboardPasteStatus.ClipboardChanged;
        }

        Win32.INPUT[] ctrlV = BuildCtrlVInputs(_inputSender.MapVirtualKeyToScanCode);
        uint sent = _inputSender.Send(ctrlV);
        if (sent != ctrlV.Length)
        {
            int err = _inputSender.GetLastError();
            if (sent == 2)
            {
                // Ctrl Down + V Down were delivered; release both V and Ctrl so neither key stays stuck.
                _ = _inputSender.Send([ctrlV[2], ctrlV[3]]);
            }
            else if (sent is 1 or 3)
            {
                // Balance VK_CONTROL Down so Ctrl is never left stuck down after partial SendInput delivery.
                _ = _inputSender.Send([ctrlV[3]]);
            }
            _logger.Warning(
                "ClipboardPaster",
                $"Ctrl+V SendInput sent {sent}/{ctrlV.Length} events (winerror={err}, app={processName}).");
            if (sent >= 2 && restoreClipboard && backup is not null && _restoreDelayMs > 0)
            {
                // Ctrl+V KeyDown was queued to the target; wait before restoring so it can read temporary text.
                Thread.Sleep(_restoreDelayMs);
            }
            TryRestoreIfUnchanged(restoreClipboard, backup, sequenceAfterSet);
            return ClipboardPasteStatus.PasteSendFailed;
        }

        if (restoreClipboard && backup is not null)
        {
            if (_restoreDelayMs > 0)
            {
                Thread.Sleep(_restoreDelayMs);
            }
            if (!TryRestoreIfUnchanged(restoreClipboard, backup, sequenceAfterSet))
            {
                return ClipboardPasteStatus.RestoreFailed;
            }
        }

        return ClipboardPasteStatus.Succeeded;
    }

    private bool TryRestoreIfUnchanged(bool restoreClipboard, ClipboardSnapshot? backup, uint expectedSequence)
    {
        if (!restoreClipboard || backup is null)
        {
            return true;
        }

        for (int attempt = 0; attempt < _openAttempts; attempt++)
        {
            if (_clipboard.GetSequenceNumber() != expectedSequence || !_clipboard.IsOwnerCurrent())
            {
                _logger.Info("ClipboardPaster", "Clipboard sequence changed after paste; skipping restore to preserve newer user content.");
                return true;
            }

            if (!_clipboard.TryOpenWithRetries(1, _openRetryDelayMs))
            {
                if (attempt + 1 < _openAttempts)
                {
                    Thread.Sleep(_openRetryDelayMs);
                }
                continue;
            }

            try
            {
                // Re-verify sequence number and ownership inside the clipboard lock to avoid race conditions.
                if (_clipboard.GetSequenceNumber() != expectedSequence || !_clipboard.IsOwnerCurrent())
                {
                    _logger.Info("ClipboardPaster", "Clipboard sequence changed before restore lock; preserving newer user content.");
                    return true;
                }

                if (_clipboard.TryRestoreOpenClipboard(backup))
                {
                    return true;
                }

                _logger.Warning("ClipboardPaster", "Failed to restore clipboard backup.");
                return false;
            }
            finally
            {
                _clipboard.Close();
            }
        }

        _logger.Warning("ClipboardPaster", $"Could not re-open clipboard for backup restoration after {_openAttempts} attempts.");
        return false;
    }

    internal static Win32.INPUT[] BuildCtrlVInputs(Func<ushort, ushort> mapToScanCode)
    {
        ushort ctrlScan = mapToScanCode(Win32.VK_CONTROL);
        ushort vScan = mapToScanCode(Win32.VK_V);

        return
        [
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = Win32.VK_CONTROL, wScan = ctrlScan, dwFlags = 0 },
                },
            },
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = Win32.VK_V, wScan = vScan, dwFlags = 0 },
                },
            },
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = Win32.VK_V, wScan = vScan, dwFlags = Win32.KEYEVENTF_KEYUP },
                },
            },
            new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = Win32.VK_CONTROL, wScan = ctrlScan, dwFlags = Win32.KEYEVENTF_KEYUP },
                },
            },
        ];
    }
}
