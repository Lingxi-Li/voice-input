using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceInput;

public sealed class AppConfig
{
    public string ConfigPath { get; init; } = string.Empty;
    public string BaseDirectory { get; init; } = string.Empty;
    public RuntimeSection Runtime { get; init; } = new();
    public HotkeySection Hotkey { get; init; } = new();
    public OutputSection Output { get; init; } = new();
    public LoggingSection Logging { get; init; } = new();

    public sealed class RuntimeSection
    {
        public string LlamaBinDir { get; init; } = "llama";
        public string PythonExecutable { get; init; } = string.Empty;
        public string PythonSitePackages { get; init; } = string.Empty;
    }

    public sealed class HotkeySection
    {
        public double HoldThresholdSec { get; init; } = 0.3;
    }

    public sealed class OutputSection
    {
        public bool PasteDefault { get; init; }
        public bool RestoreClipboard { get; init; } = true;
        public IReadOnlyList<string> PasteApps { get; init; } = ["Weixin.exe", "Telegram.exe", "Notepad.exe"];
        public IReadOnlyList<string> TrashPuncApps { get; init; } = ["Weixin.exe"];
    }

    public sealed class LoggingSection
    {
        public LogLevel Level { get; init; } = LogLevel.Info;
        public string Dir { get; init; } = "logs";
    }

    private sealed class RawConfig
    {
        [JsonPropertyName("runtime")]
        public RawRuntime? Runtime { get; set; }

        [JsonPropertyName("hotkey")]
        public RawHotkey? Hotkey { get; set; }

        [JsonPropertyName("output")]
        public RawOutput? Output { get; set; }

        [JsonPropertyName("logging")]
        public RawLogging? Logging { get; set; }
    }

    private sealed class RawRuntime
    {
        [JsonPropertyName("llama_bin_dir")]
        public string? LlamaBinDir { get; set; }

        [JsonPropertyName("python_executable")]
        public string? PythonExecutable { get; set; }

        [JsonPropertyName("python_site_packages")]
        public string? PythonSitePackages { get; set; }
    }

    private sealed class RawHotkey
    {
        [JsonPropertyName("hold_threshold_sec")]
        public double? HoldThresholdSec { get; set; }
    }

    private sealed class RawOutput
    {
        [JsonPropertyName("paste_default")]
        public bool? PasteDefault { get; set; }

        [JsonPropertyName("restore_clipboard")]
        public bool? RestoreClipboard { get; set; }

        [JsonPropertyName("paste_apps")]
        public List<string>? PasteApps { get; set; }

        [JsonPropertyName("trash_punc_apps")]
        public List<string>? TrashPuncApps { get; set; }
    }

    private sealed class RawLogging
    {
        [JsonPropertyName("level")]
        public string? Level { get; set; }

        [JsonPropertyName("dir")]
        public string? Dir { get; set; }
    }

    public static string LocateConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Configuration file not found: {full}", full);
            }
            return full;
        }

        string? found = SearchUpwards(AppContext.BaseDirectory)
                        ?? SearchUpwards(Environment.CurrentDirectory);
        if (found is not null)
        {
            return found;
        }

        throw new FileNotFoundException(
            $"Unable to locate config.json starting from '{AppContext.BaseDirectory}' or '{Environment.CurrentDirectory}'.");
    }

    private static string? SearchUpwards(string startDir)
    {
        DirectoryInfo? dir = new(Path.GetFullPath(startDir));
        for (int depth = 0; dir is not null && depth < 8; depth++)
        {
            string candidate = Path.Combine(dir.FullName, "config.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }

    public static AppConfig Load(string configPath)
    {
        string fullPath = Path.GetFullPath(configPath);
        string baseDir = Path.GetDirectoryName(fullPath)
                         ?? throw new InvalidOperationException("Config path has no parent directory.");

        string json = File.ReadAllText(fullPath);
        RawConfig raw = JsonSerializer.Deserialize<RawConfig>(json) ?? new RawConfig();

        double holdThreshold = raw.Hotkey?.HoldThresholdSec ?? 0.3;
        if (holdThreshold <= 0 || double.IsNaN(holdThreshold) || double.IsInfinity(holdThreshold))
        {
            holdThreshold = 0.3;
        }

        string logDir = ResolvePath(raw.Logging?.Dir ?? "logs", baseDir);

        return new AppConfig
        {
            ConfigPath = fullPath,
            BaseDirectory = baseDir,
            Runtime = new RuntimeSection
            {
                LlamaBinDir = ResolvePath(raw.Runtime?.LlamaBinDir ?? "llama", baseDir),
                PythonExecutable = string.IsNullOrWhiteSpace(raw.Runtime?.PythonExecutable)
                    ? string.Empty
                    : ResolvePath(raw.Runtime!.PythonExecutable!, baseDir),
                PythonSitePackages = string.IsNullOrWhiteSpace(raw.Runtime?.PythonSitePackages)
                    ? string.Empty
                    : ResolvePath(raw.Runtime!.PythonSitePackages!, baseDir),
            },
            Hotkey = new HotkeySection
            {
                HoldThresholdSec = holdThreshold,
            },
            Output = new OutputSection
            {
                PasteDefault = raw.Output?.PasteDefault ?? false,
                RestoreClipboard = raw.Output?.RestoreClipboard ?? true,
                PasteApps = raw.Output?.PasteApps is { } pa
                    ? pa.Where(static s => !string.IsNullOrWhiteSpace(s)).ToArray()
                    : ["Weixin.exe", "Telegram.exe", "Notepad.exe"],
                TrashPuncApps = raw.Output?.TrashPuncApps is { } tp
                    ? tp.Where(static s => !string.IsNullOrWhiteSpace(s)).ToArray()
                    : ["Weixin.exe"],
            },
            Logging = new LoggingSection
            {
                Level = ParseLogLevel(raw.Logging?.Level),
                Dir = logDir,
            },
        };
    }

    public static string ResolvePath(string rawPath, string baseDir)
    {
        return Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(baseDir, rawPath));
    }

    public static LogLevel ParseLogLevel(string? raw)
    {
        return raw?.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => LogLevel.Debug,
            "INFO" => LogLevel.Info,
            "WARN" or "WARNING" => LogLevel.Warning,
            "ERROR" or "CRITICAL" => LogLevel.Error,
            _ => LogLevel.Info,
        };
    }
}
