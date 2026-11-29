using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace RaopCast.App;

/// <summary>Draws the small speaker-with-waves icon at runtime (no binary assets needed).</summary>
internal static partial class AppIcons
{
    public static readonly Color IdleColor = Color.FromArgb(128, 128, 128);
    public static readonly Color ActiveColor = Color.FromArgb(0, 120, 212);
    public static readonly Color WarningColor = Color.FromArgb(220, 140, 0);

    public static Icon Create(Color color, int size = 32)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float s = size / 32f;
            using var brush = new SolidBrush(color);
            using var pen = new Pen(color, 2.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };

            // Speaker body
            var body = new PointF[]
            {
                new(3 * s, 12 * s), new(9 * s, 12 * s), new(16 * s, 5 * s),
                new(16 * s, 27 * s), new(9 * s, 20 * s), new(3 * s, 20 * s),
            };
            g.FillPolygon(brush, body);

            // Sound waves
            g.DrawArc(pen, 13 * s, 10 * s, 10 * s, 12 * s, -50, 100);
            g.DrawArc(pen, 13 * s, 5 * s, 17 * s, 22 * s, -50, 100);
        }
        IntPtr handle = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
