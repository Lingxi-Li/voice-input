using VoiceInput.Ipc;
using VoiceInput.Native;

namespace VoiceInput.Output;

public readonly record struct ForegroundWindowInfo(IntPtr Hwnd, uint ProcessId, string ProcessName);

public interface IForegroundWindowProvider
{
    ForegroundWindowInfo GetForegroundWindowInfo();
    IntPtr GetForegroundHwnd();
}

public static class ForegroundWindowProviderExtensions
{
    /// <summary>
    /// Safely queries only the active foreground executable name (never window titles),
    /// returning "&lt;none&gt;" when unavailable or on error.
    /// </summary>
    public static string GetForegroundProcessNameOrNone(this IForegroundWindowProvider? provider)
    {
        if (provider is null)
        {
            return "<none>";
        }

        try
        {
            string? processName = provider.GetForegroundWindowInfo().ProcessName;
            return string.IsNullOrWhiteSpace(processName) ? "<none>" : processName;
        }
        catch
        {
            return "<none>";
        }
    }
}

/// <summary>
/// Queries the active foreground HWND and process executable name using Win32
/// GetForegroundWindow, GetWindowThreadProcessId, and QueryFullProcessImageNameW.
/// </summary>
public sealed class Win32ForegroundWindowProvider : IForegroundWindowProvider
{
    public IntPtr GetForegroundHwnd() => Win32.GetForegroundWindow();

    public unsafe ForegroundWindowInfo GetForegroundWindowInfo()
    {
        IntPtr hwnd = Win32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return new ForegroundWindowInfo(IntPtr.Zero, 0, string.Empty);
        }

        _ = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return new ForegroundWindowInfo(hwnd, 0, string.Empty);
        }

        IntPtr hProcess = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            return new ForegroundWindowInfo(hwnd, pid, string.Empty);
        }

        try
        {
            uint capacity = 1024;
            char[] buffer = new char[capacity];
            fixed (char* ptr = buffer)
            {
                if (!Win32.QueryFullProcessImageNameW(hProcess, 0, ptr, ref capacity) || capacity == 0)
                {
                    return new ForegroundWindowInfo(hwnd, pid, string.Empty);
                }
            }

            string fullPath = new(buffer, 0, (int)capacity);
            string fileName = Path.GetFileName(fullPath);
            return new ForegroundWindowInfo(hwnd, pid, fileName);
        }
        finally
        {
            Win32.CloseHandle(hProcess);
        }
    }
}

/// <summary>
/// Pure case-insensitive per-application output routing rules (text_stripped vs text_normal,
/// paste vs Unicode typing).
/// </summary>
public static class OutputRoutingPolicy
{
    public static bool MatchesAnyApp(string? processName, IReadOnlyList<string> configuredApps)
    {
        if (string.IsNullOrWhiteSpace(processName) || configuredApps.Count == 0)
        {
            return false;
        }

        string candidate = processName.Trim();
        for (int i = 0; i < configuredApps.Count; i++)
        {
            if (string.Equals(candidate, configuredApps[i].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ShouldStripTrailingPunc(string? processName, AppConfig.OutputSection outputConfig)
    {
        return MatchesAnyApp(processName, outputConfig.TrashPuncApps);
    }

    public static bool ShouldUsePaste(string? processName, AppConfig.OutputSection outputConfig)
    {
        return outputConfig.PasteDefault || MatchesAnyApp(processName, outputConfig.PasteApps);
    }

    public static string SelectText(ResultPayload result, string? processName, AppConfig.OutputSection outputConfig)
    {
        return ShouldStripTrailingPunc(processName, outputConfig)
            ? result.TextStripped
            : result.TextNormal;
    }
}
