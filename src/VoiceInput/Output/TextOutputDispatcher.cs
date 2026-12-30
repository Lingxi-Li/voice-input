using VoiceInput.Ipc;

namespace VoiceInput.Output;

/// <summary>
/// Routes each ASR RESULT to the active foreground window using case-insensitive per-app rules,
/// re-verifying foreground HWND before injection and falling back cleanly to Unicode typing if
/// clipboard backup cannot be performed safely.
/// </summary>
public sealed class TextOutputDispatcher
{
    private readonly AppConfig.OutputSection _outputConfig;
    private readonly IForegroundWindowProvider _windowProvider;
    private readonly KeyboardTextInjector _keyboardInjector;
    private readonly SafeClipboardPaster _clipboardPaster;
    private readonly AppLogger _logger;

    public TextOutputDispatcher(
        AppConfig.OutputSection outputConfig,
        AppLogger logger,
        IForegroundWindowProvider? windowProvider = null,
        KeyboardTextInjector? keyboardInjector = null,
        SafeClipboardPaster? clipboardPaster = null)
    {
        _outputConfig = outputConfig;
        _logger = logger;
        _windowProvider = windowProvider ?? new Win32ForegroundWindowProvider();
        _keyboardInjector = keyboardInjector ?? new KeyboardTextInjector(logger);
        _clipboardPaster = clipboardPaster ?? new SafeClipboardPaster(logger);
    }

    public ForegroundWindowInfo CaptureForegroundWindow() => _windowProvider.GetForegroundWindowInfo();

    public bool Dispatch(ResultPayload result, ForegroundWindowInfo? capturedWindow = null)
    {
        ForegroundWindowInfo window = capturedWindow ?? _windowProvider.GetForegroundWindowInfo();
        if (window.Hwnd == IntPtr.Zero)
        {
            _logger.Warning("TextOutput", "No active foreground window; skipping text injection.");
            return false;
        }

        string selectedText = OutputRoutingPolicy.SelectText(result, window.ProcessName, _outputConfig);
        if (string.IsNullOrEmpty(selectedText))
        {
            return true;
        }

        bool usePaste = OutputRoutingPolicy.ShouldUsePaste(window.ProcessName, _outputConfig);
        string appLabel = string.IsNullOrEmpty(window.ProcessName) ? "<unknown>" : window.ProcessName;

        if (usePaste)
        {
            ClipboardPasteStatus status = _clipboardPaster.TryPaste(
                selectedText,
                window.Hwnd,
                _windowProvider,
                _outputConfig.RestoreClipboard,
                appLabel);

            if (status == ClipboardPasteStatus.Succeeded)
            {
                _logger.Info("TextOutput", $"Injected {selectedText.Length} chars via paste (app={appLabel}).");
                return true;
            }

            if (status == ClipboardPasteStatus.RestoreFailed)
            {
                _logger.Warning(
                    "TextOutput",
                    $"Injected {selectedText.Length} chars via paste (app={appLabel}), but failed to restore previous clipboard; skipping typing fallback to avoid duplicate input.");
                return false;
            }

            // Only fall back to Unicode typing when paste aborted BEFORE any Ctrl+V input was attempted.
            if (status is not (ClipboardPasteStatus.BackupFailed or ClipboardPasteStatus.WriteFailed))
            {
                return false;
            }

            _logger.Warning("TextOutput", $"Paste status={status} (app={appLabel}); falling back to Unicode typing.");
        }

        bool typed = _keyboardInjector.TryTypeText(selectedText, window.Hwnd, _windowProvider, appLabel);
        if (typed)
        {
            _logger.Info("TextOutput", $"Injected {selectedText.Length} chars via Unicode typing (app={appLabel}).");
        }
        return typed;
    }
}
