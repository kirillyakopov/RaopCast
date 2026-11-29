using System.Net;
using System.Net.Sockets;
using RaopCast.Core.Audio;
using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;
using RaopCast.Core.Raop;

namespace RaopCast.Core.Streaming;

public enum EngineState
{
    Idle,
    Connecting,
    Streaming,
    Reconnecting,
    Failed,
}

public sealed record SpeakerTarget(IPAddress Address, int Port, string Name, RaopCodec Codec);

/// <summary>
/// Ties together loopback capture, the live audio source and a RAOP session. Handles reconnects
/// after network errors, live volume changes and latency changes (via a quick session restart).
/// All public methods are safe to call from the UI thread.
/// </summary>
public sealed class StreamingEngine : IAsyncDisposable
{
    private const string Src = "Engine";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FrameRing _ring = new(192_000);
    private LoopbackCapture? _capture;
    private LiveSource? _source;
    private RaopSession? _session;
    private SpeakerTarget? _target;
    private CancellationTokenSource? _reconnectCts;
    private int _latencyMs = 500;
    private double _volume = 30;

    public EngineState State { get; private set; } = EngineState.Idle;

    public string Status { get; private set; } = "Disconnected";

    public SpeakerTarget? Target => _target;

    /// <summary>Raised (on any thread) when <see cref="State"/>, <see cref="Status"/> or the capture state changes.</summary>
    public event Action? Changed;

    public float Level => _source?.PeakLevel ?? 0;

    public CaptureState CaptureState => _capture?.State ?? CaptureState.Stopped;

    public string? CaptureDeviceName => _capture?.DeviceName;

    public string? CaptureFormat => _capture?.FormatDescription;

    public LiveSource? Source => _source;

    public RaopStats? SessionStats => _session?.Stats;

    /// <summary>Starts capturing and streaming. Returns false (with <see cref="Status"/> set) on failure.</summary>
    public async Task<bool> StartAsync(SpeakerTarget target, string? captureDeviceId, int latencyMs, double volumePercent,
        CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _target = target;
            _latencyMs = latencyMs;
            _volume = volumePercent;
            Log.Info(Src, $"Start: speaker '{target.Name}' {target.Address}:{target.Port}, codec {target.Codec}, " +
                          $"latency {latencyMs} ms, volume {volumePercent:0}%, source {captureDeviceId ?? "default output"}");

            _source = new LiveSource(_ring);
            _capture = new LoopbackCapture(captureDeviceId, _ring);
            _capture.StateChanged += _ => Changed?.Invoke();
            _capture.Start();

            try
            {
                await ConnectSessionAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                StopCapture();
                SetState(EngineState.Idle, "Disconnected");
                return false;
            }
            catch (Exception ex)
            {
                StopCapture();
                SetState(EngineState.Failed, DescribeError(ex));
                Log.Error(Src, "Connection failed", ex);
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        _reconnectCts?.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseSessionAsync().ConfigureAwait(false);
            StopCapture();
            if (State != EngineState.Idle)
                SetState(EngineState.Idle, "Disconnected");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetVolumeAsync(double percent)
    {
        _volume = percent;
        var session = _session;
        if (session is { IsStreaming: true })
        {
            try
            {
                await session.SetVolumeAsync(percent).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, $"Volume change failed: {ex.Message}");
            }
        }
    }

    /// <summary>Changes the playback delay. While streaming the session is restarted (about a second of silence).</summary>
    public async Task SetLatencyAsync(int latencyMs)
    {
        if (latencyMs == _latencyMs)
            return;
        _latencyMs = latencyMs;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session == null || State != EngineState.Streaming)
                return;
            Log.Info(Src, $"Latency changed to {latencyMs} ms: restarting session");
            await CloseSessionAsync().ConfigureAwait(false);
            try
            {
                await ConnectSessionAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Reconnect after latency change failed", ex);
                StartReconnectLoop(ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    // ------------------------------------------------------------------ internals (call under _gate)

    private async Task ConnectSessionAsync(CancellationToken ct)
    {
        var target = _target ?? throw new InvalidOperationException("No target");
        SetState(State == EngineState.Reconnecting ? EngineState.Reconnecting : EngineState.Connecting, $"Connecting to {target.Name}...");

        var session = new RaopSession(target.Address, target.Port, new RaopSessionOptions
        {
            LatencyMs = _latencyMs,
            VolumePercent = _volume,
            Codec = target.Codec,
        });
        session.Faulted += ex => _ = HandleFaultAsync(session, ex);
        try
        {
            await session.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _source!.Reset();
        session.StartStreaming(_source);
        _session = session;
        SetState(EngineState.Streaming, $"Streaming to {target.Name}");
    }

    private async Task CloseSessionAsync()
    {
        var session = _session;
        _session = null;
        if (session != null)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    private void StopCapture()
    {
        _capture?.Stop();
        _capture = null;
    }

    private async Task HandleFaultAsync(RaopSession session, Exception ex)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(session, _session))
                return; // already replaced or stopped
            await CloseSessionAsync().ConfigureAwait(false);

            if (ex is RtspConnectionClosedException)
            {
                // The speaker ended the session itself, usually because another device started
                // playing to it. Do not fight over the speaker: stay disconnected.
                StopCapture();
                SetState(EngineState.Idle, "Disconnected by the speaker (another source may have taken over)");
                return;
            }
            StartReconnectLoop(ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StartReconnectLoop(Exception cause)
    {
        _reconnectCts?.Cancel();
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        SetState(EngineState.Reconnecting, $"Connection lost ({cause.Message}); reconnecting...");
        _ = Task.Run(() => ReconnectLoopAsync(cts.Token));
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            attempt++;
            int delayMs = Math.Min(30_000, 2000 * attempt);
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (ct.IsCancellationRequested || _target == null)
                    return;
                Log.Info(Src, $"Reconnect attempt {attempt}");
                await ConnectSessionAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, $"Reconnect attempt {attempt} failed: {ex.Message}");
                SetState(EngineState.Reconnecting, $"{DescribeError(ex)} Retrying...");
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private void SetState(EngineState state, string status)
    {
        State = state;
        Status = status;
        Log.Info(Src, $"State {state}: {status}");
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Changed handler failed: {ex.Message}");
        }
    }

    public static string DescribeError(Exception ex) => ex switch
    {
        RaopException { StatusCode: 453 } => "The speaker is busy (another device is playing to it).",
        RaopException { StatusCode: 403 } => "The speaker refused the connection (403). Check 'Allow Speaker & TV Access' in the Home app.",
        RaopException { StatusCode: 470 or 401 } r => $"The speaker requires pairing or a password ({r.StatusCode}).",
        RaopException r => $"The speaker rejected {r.Step} ({r.StatusCode}).",
        FirewallBlockedException => "Blocked by Windows Firewall: allow RaopCast in the Windows Security prompt " +
                                    "(incoming UDP is needed for clock sync with the speaker).",
        TimeoutException => "The speaker did not respond (timeout).",
        SocketException s => $"Network error: {s.SocketErrorCode}.",
        RtspConnectionClosedException => "The speaker closed the connection.",
        _ => ex.Message,
    };
}
