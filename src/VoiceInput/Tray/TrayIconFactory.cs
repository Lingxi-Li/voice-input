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
    internal static readonly Color ReadyBackgroundColor = Color.FromArgb(0, 120, 212);
    internal static readonly Color RecordingBackgroundColor = Color.FromArgb(22, 163, 74);
    internal static readonly Color StartingBackgroundColor = Color.FromArgb(217, 119, 6);
    internal static readonly Color ProcessingBackgroundColor = Color.FromArgb(217, 119, 6);
    internal static readonly Color ErrorBackgroundColor = Color.FromArgb(220, 38, 38);
    internal static readonly Color StoppedBackgroundColor = Color.FromArgb(100, 116, 139);

    private readonly Dictionary<TrayStatus, Icon> _icons = new();
    private bool _disposed;

    public TrayIconSet()
    {
        foreach (TrayStatus status in Enum.GetValues<TrayStatus>())
        {
            _icons[status] = CreateStatusIcon(GetBackgroundColor(status));
        }
    }

    internal static Color GetBackgroundColor(TrayStatus status) => status switch
    {
        TrayStatus.Starting => StartingBackgroundColor,
        TrayStatus.Ready => ReadyBackgroundColor,
        TrayStatus.Recording => RecordingBackgroundColor,
        TrayStatus.Processing => ProcessingBackgroundColor,
        TrayStatus.Stopped => StoppedBackgroundColor,
        TrayStatus.Error => ErrorBackgroundColor,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported tray status."),
    };

    public Icon GetIcon(TrayStatus status) => _icons[status];

    private static Icon CreateStatusIcon(Color badgeColor)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Filled circular status badge matching Narrator's 32x32 badge proportions.
            using (var bgBrush = new SolidBrush(badgeColor))
            {
                g.FillEllipse(bgBrush, 1, 1, 30, 30);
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
        }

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
