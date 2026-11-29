namespace RaopCast.App;

/// <summary>Horizontal peak meter on a logarithmic (-60..0 dB) scale.</summary>
internal sealed class LevelMeter : Control
{
    private float _level;

    public LevelMeter()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Height = 8;
    }

    /// <summary>Linear peak level 0..1.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float Level
    {
        get => _level;
        set
        {
            if (Math.Abs(value - _level) < 0.001f)
                return;
            _level = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        bool dark = Application.IsDarkModeEnabled;
        using var back = new SolidBrush(dark ? Color.FromArgb(50, 50, 50) : Color.FromArgb(225, 225, 225));
        g.FillRectangle(back, ClientRectangle);

        double db = _level <= 0.000_001f ? -120 : 20 * Math.Log10(_level);
        float fraction = (float)Math.Clamp((db + 60) / 60, 0, 1);
        int width = (int)(ClientSize.Width * fraction);
        if (width <= 0)
            return;
        var color = db > -1 ? Color.FromArgb(232, 72, 85) : db > -9 ? Color.FromArgb(240, 180, 0) : Color.FromArgb(16, 160, 80);
        using var fill = new SolidBrush(color);
        g.FillRectangle(fill, 0, 0, width, ClientSize.Height);
    }
}
