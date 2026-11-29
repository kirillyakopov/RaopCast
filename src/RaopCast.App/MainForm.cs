using System.Diagnostics;
using System.Net;
using RaopCast.Core;
using RaopCast.Core.Audio;
using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;
using RaopCast.Core.Settings;
using RaopCast.Core.Streaming;

namespace RaopCast.App;

internal sealed class MainForm : Form
{
    private const int MinLatency = 100;
    private const int MaxLatency = 2000;
    private const int LatencyStep = 50;

    private readonly StreamingEngine _engine = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly bool _startHidden;
    private readonly RegisteredWaitHandle _showWait;

    private readonly ComboBox _speakerBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly Button _refreshButton = new() { Text = "↻", Width = 32, AutoSize = false };
    private readonly ComboBox _sourceBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TrackBar _latencyBar = new()
    {
        Minimum = MinLatency / LatencyStep, Maximum = MaxLatency / LatencyStep, TickStyle = TickStyle.None,
        SmallChange = 1, LargeChange = 2, Dock = DockStyle.Fill, AutoSize = false, Height = 28,
    };
    private readonly Label _latencyValue = new() { AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(60, 0) };
    private readonly TrackBar _volumeBar = new()
    {
        Minimum = 0, Maximum = 100, TickStyle = TickStyle.None, SmallChange = 1, LargeChange = 5,
        Dock = DockStyle.Fill, AutoSize = false, Height = 28,
    };
    private readonly Label _volumeValue = new() { AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(60, 0) };
    private readonly LevelMeter _meter = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 6) };
    private readonly Button _connectButton = new() { Text = "Connect", Dock = DockStyle.Fill, Height = 34 };
    private readonly Label _statusLabel = new() { AutoSize = true, Dock = DockStyle.Fill, MaximumSize = new Size(360, 0) };
    private readonly Label _detailLabel = new() { AutoSize = true, Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText };
    private readonly LinkLabel _helpLink = new() { AutoSize = true, Visible = false, Text = "No playback device to capture - how to fix" };
    private readonly CheckBox _autoConnectBox = new() { Text = "Connect automatically at startup", AutoSize = true };
    private readonly CheckBox _autostartBox = new() { Text = "Start with Windows (in tray)", AutoSize = true };
    private readonly LinkLabel _logLink = new() { Text = "Open log folder", AutoSize = true };
    private readonly LinkLabel _testLink = new() { Text = "Latency test", AutoSize = true };
    private LatencyTestForm? _testForm;

    private readonly NotifyIcon _tray = new();
    private readonly ToolStripMenuItem _trayConnect = new("Connect");
    private readonly Icon _idleIcon = AppIcons.Create(AppIcons.IdleColor);
    private readonly Icon _activeIcon = AppIcons.Create(AppIcons.ActiveColor);
    private readonly Icon _warningIcon = AppIcons.Create(AppIcons.WarningColor);

    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 50 };
    private readonly System.Windows.Forms.Timer _latencyDebounce = new() { Interval = 700 };
    private readonly System.Windows.Forms.Timer _volumeDebounce = new() { Interval = 150 };

    private CancellationTokenSource? _connectCts;
    private bool _exiting;
    private bool _discovering;
    private bool _suppressEvents;
    private bool _trayHintShown;

    public MainForm(bool startHidden, EventWaitHandle showSignal)
    {
        _startHidden = startHidden;
        Text = $"{AppInfo.Name} {AppInfo.Version}";
        // Window and taskbar show the application icon; the tray icon shows the connection state.
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? _idleIcon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);

        BuildLayout();
        BuildTray();
        WireEvents();

        _showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
            (_, _) => BeginInvoke(ShowFromTray), null, Timeout.Infinite, executeOnlyOnce: false);

        // Make sure a window handle exists even if the form starts hidden in the tray.
        _ = Handle;
        BeginInvoke(async () => await InitializeAsync());
    }

    // ------------------------------------------------------------------ layout

    private void BuildLayout()
    {
        var grid = new TableLayoutPanel
        {
            ColumnCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Location = new Point(Padding.Left, Padding.Top),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        void Row(string label, Control main, Control? extra = null)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            grid.Controls.Add(main, 1, row);
            if (extra != null)
                grid.Controls.Add(extra, 2, row);
        }

        void Full(Control control)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(control, 0, row);
            grid.SetColumnSpan(control, 3);
        }

        Row("Speaker", _speakerBox, _refreshButton);
        Row("Source", _sourceBox);
        Row("Latency", _latencyBar, _latencyValue);
        Row("Volume", _volumeBar, _volumeValue);
        Row("Level", _meter);
        Full(_connectButton);
        Full(_statusLabel);
        Full(_detailLabel);
        Full(_helpLink);
        Full(_autoConnectBox);
        Full(_autostartBox);
        var links = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false };
        _testLink.Margin = new Padding(3, 3, 16, 3);
        links.Controls.Add(_testLink);
        links.Controls.Add(_logLink);
        Full(links);

        _refreshButton.Height = _speakerBox.Height + 2;
        if (Application.IsDarkModeEnabled)
        {
            foreach (var link in new[] { _logLink, _helpLink, _testLink })
            {
                link.LinkColor = Color.FromArgb(96, 170, 255);
                link.ActiveLinkColor = Color.FromArgb(140, 195, 255);
                link.VisitedLinkColor = link.LinkColor;
            }
        }
        var tips = new ToolTip();
        tips.SetToolTip(_refreshButton, "Search the network for speakers again");
        tips.SetToolTip(_latencyBar, "Playback delay requested from the speaker. Lower = less lag, but more risk of dropouts.");
        tips.SetToolTip(_sourceBox, "Windows playback device whose sound is captured");
        Controls.Add(grid);
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open RaopCast", null, (_, _) => ShowFromTray());
        menu.Items.Add(_trayConnect);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        _trayConnect.Click += async (_, _) => await ToggleConnectionAsync();
        _tray.ContextMenuStrip = menu;
        _tray.Icon = _idleIcon;
        _tray.Text = AppInfo.Name;
        _tray.Visible = true;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowFromTray();
        };
    }

    private void WireEvents()
    {
        _engine.Changed += () =>
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(UpdateState);
        };

        _connectButton.Click += async (_, _) => await ToggleConnectionAsync();
        _refreshButton.Click += async (_, _) => await DiscoverAsync();

        _speakerBox.SelectedIndexChanged += async (_, _) =>
        {
            if (_suppressEvents || _speakerBox.SelectedItem is not SpeakerItem item)
                return;
            RememberSpeaker(item);
            if (_engine.State is EngineState.Streaming or EngineState.Reconnecting)
                await ConnectAsync();
        };

        _sourceBox.SelectedIndexChanged += async (_, _) =>
        {
            if (_suppressEvents || _sourceBox.SelectedItem is not SourceItem item)
                return;
            _settings.CaptureDeviceId = item.Id;
            _settings.Save();
            UpdateState();
            if (_engine.State is EngineState.Streaming or EngineState.Reconnecting)
                await ConnectAsync();
        };

        _latencyBar.ValueChanged += (_, _) =>
        {
            _latencyValue.Text = $"{_latencyBar.Value * LatencyStep} ms";
            if (_suppressEvents)
                return;
            _latencyDebounce.Stop();
            _latencyDebounce.Start();
        };
        _latencyDebounce.Tick += async (_, _) =>
        {
            _latencyDebounce.Stop();
            _settings.LatencyMs = _latencyBar.Value * LatencyStep;
            _settings.Save();
            await _engine.SetLatencyAsync(_settings.LatencyMs);
        };

        _volumeBar.ValueChanged += (_, _) =>
        {
            _volumeValue.Text = $"{_volumeBar.Value} %";
            if (_suppressEvents)
                return;
            _volumeDebounce.Stop();
            _volumeDebounce.Start();
        };
        _volumeDebounce.Tick += async (_, _) =>
        {
            _volumeDebounce.Stop();
            _settings.VolumePercent = _volumeBar.Value;
            _settings.Save();
            await _engine.SetVolumeAsync(_settings.VolumePercent);
        };

        _autoConnectBox.CheckedChanged += (_, _) =>
        {
            if (_suppressEvents)
                return;
            _settings.AutoConnect = _autoConnectBox.Checked;
            _settings.Save();
        };
        _autostartBox.CheckedChanged += (_, _) =>
        {
            if (!_suppressEvents)
                Autostart.Set(_autostartBox.Checked);
        };

        _logLink.LinkClicked += (_, _) => OpenFolder(AppPaths.LogDirectory);
        _testLink.LinkClicked += (_, _) => ShowLatencyTest();
        _helpLink.LinkClicked += (_, _) => MessageBox.Show(this,
            "Windows has no active playback device, so there is no sound to capture.\n\n" +
            "Install a virtual audio device such as VB-Cable (https://vb-audio.com/Cable/), set " +
            "\"CABLE Input\" as the default playback device in Windows Sound settings (or choose it as Source here), " +
            "and RaopCast will capture everything played to it.",
            AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);

        _uiTimer.Tick += (_, _) => UpdateMeter();
        _uiTimer.Start();
    }

    // ------------------------------------------------------------------ startup

    private async Task InitializeAsync()
    {
        _suppressEvents = true;
        _latencyBar.Value = Math.Clamp(_settings.LatencyMs, MinLatency, MaxLatency) / LatencyStep;
        _latencyValue.Text = $"{_latencyBar.Value * LatencyStep} ms";
        _volumeBar.Value = (int)Math.Clamp(_settings.VolumePercent, 0, 100);
        _volumeValue.Text = $"{_volumeBar.Value} %";
        _autoConnectBox.Checked = _settings.AutoConnect;
        _autostartBox.Checked = Autostart.IsEnabled;

        if (_settings.SpeakerId != null)
        {
            var saved = new SpeakerItem(_settings.SpeakerId, _settings.SpeakerName ?? _settings.SpeakerId,
                IPAddress.TryParse(_settings.SpeakerAddress, out var ip) ? ip : null, _settings.SpeakerPort,
                RaopCodec.Pcm, "", Discovered: false);
            _speakerBox.Items.Add(saved);
            _speakerBox.SelectedItem = saved;
        }
        _suppressEvents = false;

        PopulateSources();
        UpdateState();

        await DiscoverAsync();

        if (_settings.AutoConnect && _speakerBox.SelectedItem is SpeakerItem { Address: not null })
        {
            Log.Info("App", "Auto-connect at startup");
            await ConnectAsync();
        }
    }

    private void PopulateSources()
    {
        _suppressEvents = true;
        _sourceBox.Items.Clear();
        var devices = CaptureDevices.List();
        var defaultName = devices.FirstOrDefault(d => d.IsDefault)?.Name;
        _sourceBox.Items.Add(new SourceItem(null, defaultName != null ? $"Windows default ({defaultName})" : "Windows default output"));
        foreach (var d in devices)
            _sourceBox.Items.Add(new SourceItem(d.Id, d.Name));

        var selected = _sourceBox.Items.Cast<SourceItem>().FirstOrDefault(s => s.Id == _settings.CaptureDeviceId);
        if (selected == null && _settings.CaptureDeviceId != null)
        {
            selected = new SourceItem(_settings.CaptureDeviceId, "Saved device (not available)");
            _sourceBox.Items.Add(selected);
        }
        _sourceBox.SelectedItem = selected ?? _sourceBox.Items[0];
        _helpLink.Visible = devices.Count == 0;
        _suppressEvents = false;
    }

    private async Task DiscoverAsync()
    {
        if (_discovering)
            return;
        _discovering = true;
        _refreshButton.Enabled = false;
        string previousStatus = _statusLabel.Text;
        if (_engine.State is EngineState.Idle or EngineState.Failed)
            _statusLabel.Text = "Searching for speakers...";
        try
        {
            using var browser = new MdnsBrowser();
            var devices = await browser.BrowseAsync(TimeSpan.FromSeconds(3));
            MergeSpeakers(devices);
        }
        catch (Exception ex)
        {
            Log.Error("App", "Discovery failed", ex);
        }
        finally
        {
            _discovering = false;
            _refreshButton.Enabled = true;
            PopulateSources();
            if (_statusLabel.Text == "Searching for speakers...")
                _statusLabel.Text = previousStatus;
            UpdateState();
        }
    }

    private void MergeSpeakers(IReadOnlyList<AirPlayDevice> devices)
    {
        _suppressEvents = true;
        string? selectedId = (_speakerBox.SelectedItem as SpeakerItem)?.Id ?? _settings.SpeakerId;
        _speakerBox.Items.Clear();
        foreach (var d in devices.Where(d => d.PreferredAddress != null && d.RaopPort > 0))
        {
            _speakerBox.Items.Add(new SpeakerItem(d.Id, d.Name, d.PreferredAddress, d.RaopPort,
                d.PlannedCodec ?? RaopCodec.Pcm, d.ModelName, Discovered: true));
        }

        var match = _speakerBox.Items.Cast<SpeakerItem>().FirstOrDefault(s => s.Id == selectedId);
        if (match == null && _settings.SpeakerId != null && _settings.SpeakerId == selectedId)
        {
            // Keep the saved speaker selectable even if it did not answer this time.
            match = new SpeakerItem(_settings.SpeakerId, _settings.SpeakerName ?? _settings.SpeakerId,
                IPAddress.TryParse(_settings.SpeakerAddress, out var ip) ? ip : null, _settings.SpeakerPort,
                RaopCodec.Pcm, "", Discovered: false);
            _speakerBox.Items.Add(match);
        }
        if (match == null && _speakerBox.Items.Count > 0)
            match = (SpeakerItem)_speakerBox.Items[0]!;
        _speakerBox.SelectedItem = match;
        if (match is { Discovered: true })
            RememberSpeaker(match);
        _suppressEvents = false;
        Log.Info("App", $"Speakers: {_speakerBox.Items.Count}");
    }

    private void RememberSpeaker(SpeakerItem item)
    {
        _settings.SpeakerId = item.Id;
        _settings.SpeakerName = item.Name;
        if (item.Address != null)
            _settings.SpeakerAddress = item.Address.ToString();
        _settings.SpeakerPort = item.Port;
        _settings.Save();
    }

    // ------------------------------------------------------------------ connect / disconnect

    private async Task ToggleConnectionAsync()
    {
        if (_engine.State is EngineState.Idle or EngineState.Failed)
        {
            await ConnectAsync();
        }
        else
        {
            _connectCts?.Cancel(); // aborts a connection attempt in progress
            await _engine.StopAsync();
        }
    }

    private async Task ConnectAsync()
    {
        if (_speakerBox.SelectedItem is not SpeakerItem { Address: not null } speaker)
        {
            _statusLabel.Text = "Select a speaker first (click ↻ to search).";
            return;
        }
        _connectCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _connectCts = cts;
        try
        {
            var target = new SpeakerTarget(speaker.Address, speaker.Port, speaker.Name, speaker.Codec);
            string? sourceId = (_sourceBox.SelectedItem as SourceItem)?.Id;
            await _engine.StartAsync(target, sourceId, _latencyBar.Value * LatencyStep, _volumeBar.Value, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_connectCts, cts))
                _connectCts = null;
            UpdateState();
        }
    }

    // ------------------------------------------------------------------ UI state

    private void UpdateState()
    {
        var state = _engine.State;
        bool active = state is EngineState.Connecting or EngineState.Streaming or EngineState.Reconnecting;
        _connectButton.Text = active ? "Disconnect" : "Connect";
        _trayConnect.Text = active ? "Disconnect" : "Connect";

        string status = _engine.Status;
        if (_engine.CaptureState == CaptureState.NoOutputDevice)
            status += "\nNo playback device to capture: nothing will be heard.";
        if (!_discovering || active)
            _statusLabel.Text = status;
        _helpLink.Visible = _engine.CaptureState == CaptureState.NoOutputDevice || _sourceBox.Items.Count <= 1;

        var icon = state switch
        {
            EngineState.Streaming when _engine.CaptureState != CaptureState.NoOutputDevice => _activeIcon,
            EngineState.Reconnecting or EngineState.Failed => _warningIcon,
            EngineState.Streaming => _warningIcon,
            _ => _idleIcon,
        };
        _tray.Icon = icon;
        string trayText = $"{AppInfo.Name}: {status.Split('\n')[0]}";
        _tray.Text = trayText.Length > 63 ? trayText[..63] : trayText;
    }

    private void UpdateMeter()
    {
        if (!Visible)
            return;
        bool streaming = _engine.State == EngineState.Streaming;
        _meter.Level = streaming ? _engine.Level : 0;
        if (streaming && _engine.Source is { } src)
        {
            var stats = _engine.SessionStats;
            _detailLabel.Text = $"Buffer {src.FillMs:0} ms · drift {src.DriftPpm:+0;-0;0} ppm · " +
                                $"underruns {src.Underruns} · resent {stats?.PacketsRetransmitted ?? 0}";
        }
        else if (_detailLabel.Text.Length > 0)
        {
            _detailLabel.Text = "";
        }
    }

    private void ShowLatencyTest()
    {
        if (_testForm is { IsDisposed: false })
        {
            _testForm.Activate();
            return;
        }
        string? sourceId = (_sourceBox.SelectedItem as SourceItem)?.Id;
        _testForm = new LatencyTestForm(sourceId, () => _engine.State == EngineState.Streaming
            ? $"Speaker latency setting: {_latencyBar.Value * LatencyStep} ms"
            : "Not streaming: connect to a speaker first.");
        _testForm.Show(this);
    }

    // ------------------------------------------------------------------ tray / window

    protected override void SetVisibleCore(bool value)
    {
        // Start hidden in the tray when launched with --minimized.
        if (_startHidden && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            // Closing the window keeps streaming in the tray.
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(3000, AppInfo.Name, "Still running in the notification area. Right-click the icon to exit.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    private async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        _uiTimer.Stop();
        _tray.Visible = false;
        try
        {
            await _engine.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"Stop on exit failed: {ex.Message}");
        }
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showWait.Unregister(null);
            _tray.Dispose();
            _uiTimer.Dispose();
            _latencyDebounce.Dispose();
            _volumeDebounce.Dispose();
            _idleIcon.Dispose();
            _activeIcon.Dispose();
            _warningIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"Cannot open folder: {ex.Message}");
        }
    }

    private sealed record SpeakerItem(string Id, string Name, IPAddress? Address, int Port, RaopCodec Codec, string Model, bool Discovered)
    {
        public override string ToString() => Discovered ? $"{Name} ({Model})" : $"{Name} (not found on network)";
    }

    private sealed record SourceItem(string? Id, string Name)
    {
        public override string ToString() => Name;
    }
}
