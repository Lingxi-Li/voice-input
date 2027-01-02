using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VoiceInput;

public sealed class AppConfig
{
    private static readonly object ConfigWriteLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions IndentedWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ConfigPath { get; init; } = string.Empty;
    public string BaseDirectory { get; init; } = string.Empty;
    public RuntimeSection Runtime { get; init; } = new();
    public HotkeySection Hotkey { get; init; } = new();
    public AudioSection Audio { get; init; } = new();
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

    public sealed class AudioSection
    {
        public string InputDeviceId { get; init; } = string.Empty;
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

        [JsonPropertyName("audio")]
        public RawAudio? Audio { get; set; }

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

    private sealed class RawAudio
    {
        [JsonPropertyName("input_device_id")]
        public string? InputDeviceId { get; set; }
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
            Audio = new AudioSection
            {
                InputDeviceId = NormalizeInputDeviceId(raw.Audio?.InputDeviceId),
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

    public static string NormalizeInputDeviceId(string? deviceId)
    {
        return string.IsNullOrWhiteSpace(deviceId) ? string.Empty : deviceId.Trim();
    }

    /// <summary>
    /// Atomically persists <c>audio.input_device_id</c> to <paramref name="configPath"/> while
    /// preserving all other sections and fields verbatim.
    /// </summary>
    public static void SaveInputDeviceId(string configPath, string? inputDeviceId)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            throw new ArgumentException("Configuration path must not be empty.", nameof(configPath));
        }

        string normalizedId = NormalizeInputDeviceId(inputDeviceId);
        if (!string.IsNullOrEmpty(normalizedId) && Path.IsPathRooted(normalizedId))
        {
            throw new ArgumentException("Audio input device ID must not be a rooted filesystem path.", nameof(inputDeviceId));
        }

        string fullPath = Path.GetFullPath(configPath);
        string dir = Path.GetDirectoryName(fullPath)
                     ?? throw new InvalidOperationException("Config path has no parent directory.");

        lock (ConfigWriteLock)
        {
            string existingJson = File.ReadAllText(fullPath, Encoding.UTF8);
            JsonNode? parsed = JsonNode.Parse(existingJson);
            if (parsed is not JsonObject root)
            {
                throw new InvalidDataException($"Configuration file does not contain a root JSON object: {fullPath}");
            }

            if (root["audio"] is JsonObject audioObj)
            {
                audioObj["input_device_id"] = normalizedId;
            }
            else
            {
                root["audio"] = new JsonObject
                {
                    ["input_device_id"] = normalizedId,
                };
            }

            string updatedJson = root.ToJsonString(IndentedWriteOptions) + Environment.NewLine;
            string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.tmp.{Guid.NewGuid():N}");
            try
            {
                File.WriteAllText(tempPath, updatedJson, Utf8NoBom);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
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
