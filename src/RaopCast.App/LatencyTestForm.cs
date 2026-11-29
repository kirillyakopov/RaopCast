using RaopCast.Core;
using RaopCast.Core.Audio;
using RaopCast.Core.Logging;

namespace RaopCast.App;

/// <summary>
/// Latency test: once a second the window flashes white and, at the same moment, a click is played on the
/// captured Windows playback device. The click reaches the speaker through the whole streaming path, so the
/// gap between flash and click is the real end-to-end delay. The user measures it by ear or by filming the
/// screen and the speaker together in slow motion.
/// </summary>
internal sealed class LatencyTestForm : Form
{
    private readonly string? _deviceId;
    private readonly Func<string> _describeSetup;
    private readonly Panel _flash = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly Label _flashText = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.Gray,
        Font = new Font(FontFamily.GenericSansSerif, 14f), Text = "Press Start",
    };
    private readonly Button _startButton = new() { Text = "Start", Width = 100, Height = 32 };
    private readonly Label _info = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    private readonly Label _setup = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly System.Windows.Forms.Timer _beat = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _flashOff = new() { Interval = 120 };
    private ClickPlayer? _player;
    private int _count;

    public LatencyTestForm(string? deviceId, Func<string> describeSetup)
    {
        _deviceId = deviceId;
        _describeSetup = describeSetup;
        Text = $"{AppInfo.Name} - latency test";
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(420, 380);
        Size = new Size(560, 480);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;

        _info.Text =
            "Every second this area flashes white and a click is played on the captured Windows playback device. " +
            "The click travels the full path to the speaker, so the gap between flash and click is the real delay.\n\n" +
            "To measure: film the screen and the speaker together with a phone in slow motion and count the frames " +
            "between the flash and the click (240 fps: 1 frame = 4.2 ms). By ear: lower the latency in the main window " +
            "until the click feels close to the flash but the sound does not stutter.";

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(10) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_info, 0, 0);
        bottom.SetColumnSpan(_info, 2);
        bottom.Controls.Add(_setup, 0, 1);
        bottom.Controls.Add(_startButton, 1, 1);
        _setup.Anchor = AnchorStyles.Left;

        _flash.Controls.Add(_flashText);
        Controls.Add(_flash);
        Controls.Add(bottom);

        _startButton.Click += (_, _) => Toggle();
        _beat.Tick += (_, _) => Beat();
        _flashOff.Tick += (_, _) =>
        {
            _flashOff.Stop();
            _flash.BackColor = Color.Black;
            _flashText.BackColor = Color.Black;
        };
        Resize += (_, _) => _info.MaximumSize = new Size(Math.Max(200, ClientSize.Width - 30), 0);
        UpdateSetup();
    }

    private void UpdateSetup() => _setup.Text = _describeSetup();

    private void Toggle()
    {
        if (_player != null)
        {
            Stop();
            return;
        }
        try
        {
            _player = new ClickPlayer(_deviceId);
        }
        catch (Exception ex)
        {
            Log.Error("App", "Latency test: cannot open the playback device", ex);
            MessageBox.Show(this, $"Cannot play the click on the playback device:\n{ex.Message}", AppInfo.Name,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Log.Info("App", $"Latency test started ({_describeSetup()})");
        _count = 0;
        _startButton.Text = "Stop";
        _flashText.Text = "";
        _beat.Start();
    }

    private void Beat()
    {
        // Click first: the audio thread picks it up within a few milliseconds, about as long as the
        // flash takes to reach the screen.
        _player?.Click();
        _count++;
        _flash.BackColor = Color.White;
        _flashText.BackColor = Color.White;
        _flashText.ForeColor = Color.Black;
        _flashText.Text = _count.ToString();
        _flash.Refresh();
        _flashOff.Stop();
        _flashOff.Start();
        UpdateSetup();
    }

    private void Stop()
    {
        _beat.Stop();
        _flashOff.Stop();
        _player?.Dispose();
        _player = null;
        _flash.BackColor = Color.Black;
        _flashText.BackColor = Color.Black;
        _flashText.ForeColor = Color.Gray;
        _flashText.Text = "Press Start";
        _startButton.Text = "Start";
        Log.Info("App", "Latency test stopped");
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_player != null)
            Stop();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _beat.Dispose();
            _flashOff.Dispose();
            _player?.Dispose();
        }
        base.Dispose(disposing);
    }
}
