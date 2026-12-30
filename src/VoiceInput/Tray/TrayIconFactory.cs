using System.Drawing;
using System.Drawing.Drawing2D;
using VoiceInput.Native;

namespace VoiceInput.Tray;

public enum TrayStatus
{
    Starting,
    Ready,
    Recording,
    Processing,
    Stopped,
    Error,
}

/// <summary>
/// Generates clean programmatic system tray icons for each dictation/worker state.
/// </summary>
public sealed class TrayIconSet : IDisposable
{
    private readonly Dictionary<TrayStatus, Icon> _icons = new();
    private bool _disposed;

    public TrayIconSet()
    {
        _icons[TrayStatus.Starting] = CreateStatusIcon(Color.FromArgb(234, 179, 8));   // Amber
        _icons[TrayStatus.Ready] = CreateStatusIcon(Color.FromArgb(34, 197, 94));      // Green
        _icons[TrayStatus.Recording] = CreateStatusIcon(Color.FromArgb(239, 68, 68));  // Red
        _icons[TrayStatus.Processing] = CreateStatusIcon(Color.FromArgb(59, 130, 246));// Blue
        _icons[TrayStatus.Stopped] = CreateStatusIcon(Color.FromArgb(148, 163, 184));  // Gray
        _icons[TrayStatus.Error] = CreateStatusIcon(Color.FromArgb(185, 28, 28));      // Dark Red
    }

    public Icon GetIcon(TrayStatus status) => _icons[status];

    private static Icon CreateStatusIcon(Color badgeColor)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Filled circular status badge.
        using (var bgBrush = new SolidBrush(badgeColor))
        {
            g.FillEllipse(bgBrush, 2, 2, size - 4, size - 4);
        }

        // Crisp white microphone capsule + stand glyph.
        using var fgBrush = new SolidBrush(Color.White);
        using var fgPen = new Pen(Color.White, 2.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };

        // Microphone capsule
        g.FillRectangle(fgBrush, 13, 7, 6, 10);
        g.FillEllipse(fgBrush, 13, 5, 6, 5);
        g.FillEllipse(fgBrush, 13, 14, 6, 5);

        // U-shaped cradle arc and base stem
        g.DrawArc(fgPen, 10, 10, 12, 11, 15, 150);
        g.DrawLine(fgPen, 16, 21, 16, 25);
        g.DrawLine(fgPen, 12, 25, 20, 25);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            Win32.DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (Icon icon in _icons.Values)
        {
            icon.Dispose();
        }
        _icons.Clear();
    }
}
