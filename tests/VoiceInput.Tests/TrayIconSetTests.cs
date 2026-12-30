using System.Drawing;
using VoiceInput.Tray;
using Xunit;

namespace VoiceInput.Tests;

public sealed class TrayIconSetTests
{
    [Fact]
    public void StatusPalette_MatchesNarratorColors_AndMergesActiveStatesToGreen()
    {
        Assert.Equal(Color.FromArgb(0, 120, 212), TrayIconSet.ReadyBackgroundColor);
        Assert.Equal(Color.FromArgb(22, 163, 74), TrayIconSet.ActiveBackgroundColor);
        Assert.Equal(Color.FromArgb(217, 119, 6), TrayIconSet.StartingBackgroundColor);
        Assert.Equal(Color.FromArgb(220, 38, 38), TrayIconSet.ErrorBackgroundColor);
        Assert.Equal(Color.FromArgb(100, 116, 139), TrayIconSet.StoppedBackgroundColor);

        Assert.Equal(TrayIconSet.ReadyBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Ready));
        Assert.Equal(TrayIconSet.ActiveBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Recording));
        Assert.Equal(TrayIconSet.ActiveBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Processing));
        Assert.Equal(
            TrayIconSet.GetBackgroundColor(TrayStatus.Recording),
            TrayIconSet.GetBackgroundColor(TrayStatus.Processing));
        Assert.Equal(TrayIconSet.StartingBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Starting));
        Assert.Equal(TrayIconSet.ErrorBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Error));
        Assert.Equal(TrayIconSet.StoppedBackgroundColor, TrayIconSet.GetBackgroundColor(TrayStatus.Stopped));
    }

    [Fact]
    public void GetIcon_ReturnsValid32x32NarratorColoredIconsForAllStatusesAndDisposesCleanly()
    {
        var iconSet = new TrayIconSet();
        try
        {
            foreach (TrayStatus status in Enum.GetValues<TrayStatus>())
            {
                Icon icon = iconSet.GetIcon(status);
                Assert.NotNull(icon);
                Assert.Equal(32, icon.Width);
                Assert.Equal(32, icon.Height);
                Assert.NotEqual(IntPtr.Zero, icon.Handle);

                using Bitmap bitmap = icon.ToBitmap();

                // Corner outside the 1,1,30,30 circular badge remains transparent, while its equator edge is filled.
                Assert.Equal(0, bitmap.GetPixel(0, 0).A);
                Assert.True(bitmap.GetPixel(1, 16).A > 0, $"Expected 1,1,30,30 badge edge pixel (1,16) to be visible for {status}.");

                // Interior badge pixel outside the white microphone glyph matches the status palette.
                Color expectedBg = TrayIconSet.GetBackgroundColor(status);
                Color actualBg = bitmap.GetPixel(6, 16);
                Assert.Equal(expectedBg.R, actualBg.R);
                Assert.Equal(expectedBg.G, actualBg.G);
                Assert.Equal(expectedBg.B, actualBg.B);
                Assert.Equal(255, actualBg.A);

                // Center of the microphone capsule renders crisp white.
                Color glyphPixel = bitmap.GetPixel(16, 12);
                Assert.Equal(255, glyphPixel.R);
                Assert.Equal(255, glyphPixel.G);
                Assert.Equal(255, glyphPixel.B);
                Assert.Equal(255, glyphPixel.A);
            }
        }
        finally
        {
            iconSet.Dispose();
            iconSet.Dispose();
        }
    }
}
