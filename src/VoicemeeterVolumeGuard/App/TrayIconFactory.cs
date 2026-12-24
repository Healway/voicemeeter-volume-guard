using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace VoicemeeterVolumeGuard.App;

internal enum TrayIconState
{
    Active,
    UnlockedOrWaiting,
    Paused
}

internal static class TrayIconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateIcon(TrayIconState state)
    {
        var fill = state switch
        {
            TrayIconState.Active => Color.FromArgb(34, 197, 94),
            TrayIconState.UnlockedOrWaiting => Color.FromArgb(245, 158, 11),
            _ => Color.FromArgb(148, 163, 184)
        };

        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(24, 28, 36));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Pen(fill, 2.5f);
            g.DrawEllipse(ringPen, 2.5f, 2.5f, 27, 27);

            // Minimal speaker + shield glyph.
            using var glyphBrush = new SolidBrush(Color.White);
            Point[] speaker =
            [
                new(9, 13), new(13, 13), new(18, 9),
                new(18, 23), new(13, 19), new(9, 19)
            ];
            g.FillPolygon(glyphBrush, speaker);

            using var wavePen = new Pen(fill, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(wavePen, 16, 11, 7, 10, -55, 110);
        }

        var hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }
}
