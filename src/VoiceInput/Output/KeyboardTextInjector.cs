using System.Runtime.InteropServices;
using VoiceInput.Native;

namespace VoiceInput.Output;

internal interface IInputSender
{
    uint Send(Win32.INPUT[] inputs);
    int GetLastError();
    bool IsVirtualKeyDown(ushort vk);
    ushort MapVirtualKeyToScanCode(ushort vk);
}

internal sealed class Win32InputSender : IInputSender
{
    public uint Send(Win32.INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return 0;
        }
        return Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
    }

    public int GetLastError() => Marshal.GetLastWin32Error();

    public bool IsVirtualKeyDown(ushort vk) => (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;

    public ushort MapVirtualKeyToScanCode(ushort vk) =>
        (ushort)Win32.MapVirtualKeyW(vk, Win32.MAPVK_VK_TO_VSC);
}

/// <summary>
/// Injects Unicode text into the active foreground window using Win32 SendInput(KEYEVENTF_UNICODE),
/// mapping newlines to VK_RETURN, preserving UTF-16 surrogate pairs, handling held modifier keys,
/// verifying SendInput return counts, and re-verifying the target HWND before injection.
/// </summary>
public sealed class KeyboardTextInjector
{
    private const int MaxBatchEvents = 128;

    private static readonly ushort[] ModifierKeys =
    [
        Win32.VK_LCONTROL,
        Win32.VK_RCONTROL,
        Win32.VK_LMENU,
        Win32.VK_RMENU,
        Win32.VK_LSHIFT,
        Win32.VK_RSHIFT,
        Win32.VK_LWIN,
        Win32.VK_RWIN,
    ];

    private readonly IInputSender _inputSender;
    private readonly AppLogger _logger;

    public KeyboardTextInjector(AppLogger logger)
        : this(logger, null)
    {
    }

    internal KeyboardTextInjector(AppLogger logger, IInputSender? inputSender)
    {
        _logger = logger;
        _inputSender = inputSender ?? new Win32InputSender();
    }

    public bool TryTypeText(
        string text,
        IntPtr expectedHwnd,
        IForegroundWindowProvider windowProvider,
        string processName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
        {
            _logger.Warning("TextInjector", $"Aborted typing: foreground HWND changed before injection (app={processName}).");
            return false;
        }

        if (!ReleaseHeldModifiers(_inputSender, includeControl: true))
        {
            _logger.Warning("TextInjector", $"Failed to release held modifiers before typing (app={processName}).");
            return false;
        }

        List<Win32.INPUT[]> batches = BuildBatchedUnicodeInputs(text, _inputSender.MapVirtualKeyToScanCode);
        foreach (Win32.INPUT[] batch in batches)
        {
            if (expectedHwnd != IntPtr.Zero && windowProvider.GetForegroundHwnd() != expectedHwnd)
            {
                _logger.Warning("TextInjector", $"Aborted remaining typing batch: foreground HWND changed (app={processName}).");
                return false;
            }

            uint sent = _inputSender.Send(batch);
            if (sent != batch.Length)
            {
                int err = _inputSender.GetLastError();
                string reason = err == Win32.ERROR_ACCESS_DENIED || sent == 0
                    ? "blocked (possible UIPI elevation boundary)"
                    : "partial delivery";
                _logger.Warning(
                    "TextInjector",
                    $"SendInput {reason}: sent {sent}/{batch.Length} events (winerror={err}, app={processName}).");
                return false;
            }
        }

        return true;
    }

    internal static bool ReleaseHeldModifiers(IInputSender inputSender, bool includeControl)
    {
        Win32.INPUT[] releases = BuildModifierReleaseInputs(inputSender.IsVirtualKeyDown, inputSender.MapVirtualKeyToScanCode, includeControl);
        if (releases.Length == 0)
        {
            return true;
        }
        uint sent = inputSender.Send(releases);
        return sent == releases.Length;
    }

    internal static Win32.INPUT[] BuildModifierReleaseInputs(
        Func<ushort, bool> isKeyDown,
        Func<ushort, ushort> mapToScanCode,
        bool includeControl = true)
    {
        var list = new List<Win32.INPUT>();
        foreach (ushort vk in ModifierKeys)
        {
            if (!includeControl && vk is Win32.VK_LCONTROL or Win32.VK_RCONTROL)
            {
                continue;
            }

            if (!isKeyDown(vk))
            {
                continue;
            }

            uint flags = Win32.KEYEVENTF_KEYUP;
            if (vk is Win32.VK_RCONTROL or Win32.VK_RMENU or Win32.VK_LWIN or Win32.VK_RWIN)
            {
                flags |= Win32.KEYEVENTF_EXTENDEDKEY;
            }

            list.Add(new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                U = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = mapToScanCode(vk),
                        dwFlags = flags,
                    },
                },
            });
        }

        return list.ToArray();
    }

    internal static List<Win32.INPUT[]> BuildBatchedUnicodeInputs(string text, Func<ushort, ushort>? mapToScanCode = null)
    {
        Func<ushort, ushort> scanMapper = mapToScanCode ?? (static vk => (ushort)Win32.MapVirtualKeyW(vk, Win32.MAPVK_VK_TO_VSC));
        var batches = new List<Win32.INPUT[]>();
        var current = new List<Win32.INPUT>(Math.Min(MaxBatchEvents, text.Length * 2));
        ushort enterScan = scanMapper(Win32.VK_RETURN);

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int needed = (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) ? 4 : 2;
            if (current.Count > 0 && current.Count + needed > MaxBatchEvents)
            {
                batches.Add(current.ToArray());
                current.Clear();
            }

            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
                AppendReturnKey(current, enterScan);
            }
            else if (c == '\n')
            {
                AppendReturnKey(current, enterScan);
            }
            else if (needed == 4)
            {
                char low = text[++i];
                current.Add(MakeUnicodeInput(c, isKeyUp: false));
                current.Add(MakeUnicodeInput(low, isKeyUp: false));
                current.Add(MakeUnicodeInput(c, isKeyUp: true));
                current.Add(MakeUnicodeInput(low, isKeyUp: true));
            }
            else
            {
                current.Add(MakeUnicodeInput(c, isKeyUp: false));
                current.Add(MakeUnicodeInput(c, isKeyUp: true));
            }
        }

        if (current.Count > 0)
        {
            batches.Add(current.ToArray());
        }

        return batches;
    }

    private static void AppendReturnKey(List<Win32.INPUT> events, ushort enterScan)
    {
        events.Add(new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            U = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = Win32.VK_RETURN,
                    wScan = enterScan,
                    dwFlags = 0,
                },
            },
        });
        events.Add(new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            U = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = Win32.VK_RETURN,
                    wScan = enterScan,
                    dwFlags = Win32.KEYEVENTF_KEYUP,
                },
            },
        });
    }

    private static Win32.INPUT MakeUnicodeInput(char codeUnit, bool isKeyUp)
    {
        return new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            U = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = 0,
                    wScan = codeUnit,
                    dwFlags = isKeyUp
                        ? Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP
                        : Win32.KEYEVENTF_UNICODE,
                },
            },
        };
    }
}
