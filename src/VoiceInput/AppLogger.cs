using System.Text;

namespace VoiceInput;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

/// <summary>
/// Thread-safe, privacy-preserving rotating file logger for the C# front-end.
/// Dictated text must never be passed to any log call.
/// </summary>
public sealed class AppLogger : IDisposable
{
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int BackupCount = 3;

    private readonly object _lock = new();
    private readonly string? _logFilePath;
    private StreamWriter? _writer;
    private volatile int _minimumLevel;
    private bool _disposed;

    public LogLevel MinimumLevel
    {
        get => (LogLevel)_minimumLevel;
        set => _minimumLevel = (int)value;
    }

    public bool IsEnabled(LogLevel level) => level >= MinimumLevel;

    public AppLogger(LogLevel minimumLevel = LogLevel.Info, string? logDirectory = null, string fileName = "frontend.log")
    {
        MinimumLevel = minimumLevel;
        if (!string.IsNullOrWhiteSpace(logDirectory))
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                _logFilePath = Path.Combine(logDirectory, fileName);
                OpenWriterLocked();
            }
            catch
            {
                _logFilePath = null;
            }
        }
    }

    public void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public void Warning(string category, string message) => Log(LogLevel.Warning, category, message);
    public void Error(string category, string message) => Log(LogLevel.Error, category, message);

    public void Log(LogLevel level, string category, string message)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        string levelText = level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO",
            LogLevel.Warning => "WARNING",
            LogLevel.Error => "ERROR",
            _ => "INFO",
        };

        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{levelText}] {category}: {message}";

        lock (_lock)
        {
            if (_disposed || _writer is null)
            {
                return;
            }

            try
            {
                RotateIfNeededLocked();
                _writer.WriteLine(line);
                _writer.Flush();
            }
            catch
            {
                // Logging must never crash the front-end.
            }
        }
    }

    private void OpenWriterLocked()
    {
        if (_logFilePath is null)
        {
            return;
        }

        var stream = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    private void RotateIfNeededLocked()
    {
        if (_logFilePath is null || _writer is null)
        {
            return;
        }

        if (_writer.BaseStream.Length < MaxFileBytes)
        {
            return;
        }

        _writer.Dispose();
        _writer = null;

        for (int i = BackupCount; i >= 1; i--)
        {
            string src = i == 1 ? _logFilePath : $"{_logFilePath}.{i - 1}";
            string dst = $"{_logFilePath}.{i}";
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }

        OpenWriterLocked();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }
}
