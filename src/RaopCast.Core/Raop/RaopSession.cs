using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using RaopCast.Core.Audio;
using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;
using RaopCast.Core.Platform;

namespace RaopCast.Core.Raop;

public sealed class RaopSessionOptions
{
    /// <summary>Playback delay the receiver is asked to use, in milliseconds.</summary>
    public int LatencyMs { get; set; } = 1000;

    public RaopCodec Codec { get; set; } = RaopCodec.Pcm;

    /// <summary>Perform the MFi "auth-setup" handshake before ANNOUNCE.</summary>
    public bool AuthSetup { get; set; }

    /// <summary>Initial volume in percent (0..100), or null to leave the receiver volume unchanged.</summary>
    public double? VolumePercent { get; set; } = 30;

    /// <summary>
    /// RTSP User-Agent. HomePod answers 403 Forbidden to OPTIONS unless the agent looks like an
    /// AirPlay sender ("AirPlay/&lt;version&gt;"), so a compatible token is used by default.
    /// </summary>
    public string UserAgent { get; set; } = "AirPlay/550.10";
}

/// <summary>Counters updated by the session threads (read without locking; values are approximate).</summary>
public sealed class RaopStats
{
    public long PacketsSent;
    public long LatePackets;
    public double MaxLateMs;
    public long SyncPacketsSent;
    public long TimingRequests;
    public long RetransmitRequests;
    public long PacketsRetransmitted;
    public long RetransmitMisses;
}

/// <summary>
/// One AirPlay 1 (RAOP) streaming session: RTSP handshake, UDP audio/control/timing channels,
/// real-time packet pacing, sync packets that define the playback delay, and retransmissions.
/// </summary>
public sealed class RaopSession : IAsyncDisposable
{
    private const string Src = "RAOP";
    private const int FramesPerPacket = RaopAudioEncoder.FramesPerPacket;
    private const int SampleRate = RaopAudioEncoder.SampleRate;
    private const int SyncEveryPackets = 125; // ~1 s
    private const int HistorySize = 1024;     // ~8 s of packets kept for retransmission
    private const int StatsEverySeconds = 10;

    private readonly IPAddress _address;
    private readonly int _port;
    private readonly RaopSessionOptions _options;
    private readonly NtpClock _clock = new();
    private readonly RaopStats _stats = new();
    private readonly byte[]?[] _history = new byte[HistorySize][];
    private readonly object _historyLock = new();

    private RtspClient? _rtsp;
    private Socket? _audioSocket;
    private Socket? _controlSocket;
    private Socket? _timingSocket;
    private IPEndPoint? _serverAudio;
    private IPEndPoint? _serverControl;
    private IPEndPoint? _serverTiming;
    private string _uri = "";
    private string? _sessionHeader;
    private ushort _seqStart;
    private uint _rtpStart;
    private uint _ssrc;
    private volatile bool _running;
    private bool _stopped;
    private volatile int _latencyFrames;
    private Thread? _senderThread;
    private Thread? _timingThread;
    private Thread? _controlThread;
    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAliveTask;

    public RaopSession(IPAddress address, int port, RaopSessionOptions options)
    {
        _address = address;
        _port = port;
        _options = options;
        _latencyFrames = MsToFrames(options.LatencyMs);
    }

    public RaopStats Stats => _stats;

    /// <summary>Latency (ms) reported by the receiver in the RECORD response ("Audio-Latency"), if any.</summary>
    public int? ReceiverAudioLatencyMs { get; private set; }

    public bool IsStreaming => _running;

    /// <summary>Raised (from a background thread) when the session fails while streaming.</summary>
    public event Action<Exception>? Faulted;

    /// <summary>Performs the RTSP handshake up to RECORD. After this, call <see cref="StartStreaming"/>.</summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        _rtsp = new RtspClient();
        await _rtsp.ConnectAsync(_address, _port, ct).ConfigureAwait(false);
        var local = _rtsp.LocalEndPoint?.Address ?? throw new InvalidOperationException("No local address");
        if (local.IsIPv4MappedToIPv6)
            local = local.MapToIPv4();

        uint sessionId = RandomUInt();
        _uri = $"rtsp://{local}/{sessionId}";
        string dacpId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        _rtsp.DefaultHeaders["User-Agent"] = _options.UserAgent;
        _rtsp.DefaultHeaders["Client-Instance"] = dacpId;
        _rtsp.DefaultHeaders["DACP-ID"] = dacpId;
        _rtsp.DefaultHeaders["Active-Remote"] = RandomUInt().ToString(CultureInfo.InvariantCulture);

        // 1. OPTIONS
        var r = await _rtsp.SendAsync("OPTIONS", "*", ct: ct).ConfigureAwait(false);
        Expect(r, "OPTIONS");
        Log.Info(Src, $"Receiver supports: {r.Header("Public") ?? "(no Public header)"}");

        // 2. Optional auth-setup (MFi devices). The response is not verified, as in other open senders.
        if (_options.AuthSetup)
        {
            var body = new byte[33];
            body[0] = 0x01;
            RandomNumberGenerator.Fill(body.AsSpan(1)); // any 32 bytes form a valid Curve25519 public key
            r = await _rtsp.SendAsync("POST", "/auth-setup", body: body, contentType: "application/octet-stream", ct: ct)
                .ConfigureAwait(false);
            Expect(r, "auth-setup");
        }

        // 3. ANNOUNCE with SDP
        string family = "IP4";
        string sdp =
            "v=0\r\n" +
            $"o=iTunes {sessionId} 0 IN {family} {local}\r\n" +
            "s=iTunes\r\n" +
            $"c=IN {family} {_address}\r\n" +
            "t=0 0\r\n" +
            "m=audio 0 RTP/AVP 96\r\n" +
            RaopAudioEncoder.SdpMedia(_options.Codec);
        r = await _rtsp.SendAsync("ANNOUNCE", _uri, body: Encoding.ASCII.GetBytes(sdp), contentType: "application/sdp", ct: ct)
            .ConfigureAwait(false);
        Expect(r, "ANNOUNCE");

        // 4. UDP sockets, then SETUP
        _controlSocket = CreateUdpSocket(local);
        _timingSocket = CreateUdpSocket(local);
        _audioSocket = CreateUdpSocket(local);
        int controlPort = ((IPEndPoint)_controlSocket.LocalEndPoint!).Port;
        int timingPort = ((IPEndPoint)_timingSocket.LocalEndPoint!).Port;
        Log.Debug(Src, $"Local UDP ports: control={controlPort} timing={timingPort} audio={((IPEndPoint)_audioSocket.LocalEndPoint!).Port}");

        // The receiver synchronises its clock with us (timing port) while it processes SETUP and only
        // answers SETUP afterwards, so the timing and control responders must already be running.
        _running = true;
        _timingThread = StartThread(TimingLoop, "RAOP timing", ThreadPriority.AboveNormal);
        _controlThread = StartThread(ControlLoop, "RAOP control", ThreadPriority.AboveNormal);

        try
        {
            r = await _rtsp.SendAsync("SETUP", _uri, new Dictionary<string, string>
            {
                ["Transport"] = $"RTP/AVP/UDP;unicast;interleaved=0-1;mode=record;control_port={controlPort};timing_port={timingPort}",
            }, ct: ct).ConfigureAwait(false);
        }
        catch (TimeoutException) when (Interlocked.Read(ref _stats.TimingRequests) == 0)
        {
            var ex = new FirewallBlockedException();
            Log.Error(Src, ex.Message);
            throw ex;
        }
        Expect(r, "SETUP");

        var transport = ParseTransport(r.Header("Transport"));
        if (!transport.TryGetValue("server_port", out var sp) || !int.TryParse(sp, out int serverPort))
            throw new IOException($"SETUP response has no server_port: '{r.Header("Transport")}'");
        int serverControl = transport.TryGetValue("control_port", out var cp) && int.TryParse(cp, out int c) ? c : serverPort + 1;
        int serverTiming = transport.TryGetValue("timing_port", out var tp) && int.TryParse(tp, out int t) ? t : serverPort + 2;
        _serverAudio = new IPEndPoint(_address, serverPort);
        _serverControl = new IPEndPoint(_address, serverControl);
        _serverTiming = new IPEndPoint(_address, serverTiming);
        _sessionHeader = r.Header("Session")?.Split(';')[0].Trim();
        Log.Info(Src, $"SETUP ok: session={_sessionHeader}, server ports audio={serverPort} control={serverControl} timing={serverTiming}" +
                      (r.Header("Audio-Jack-Status") is { } jack ? $", jack: {jack}" : ""));

        // Open stateful firewall flows towards the receiver's control/timing ports so that its
        // later requests to our ports are let in even without an inbound firewall rule.
        SendTimingProbe();

        // 5. RECORD
        _seqStart = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
        _rtpStart = RandomUInt();
        _ssrc = RandomUInt();
        r = await _rtsp.SendAsync("RECORD", _uri, SessionHeaders(new()
        {
            ["Range"] = "npt=0-",
            ["RTP-Info"] = $"seq={_seqStart};rtptime={_rtpStart}",
        }), ct: ct).ConfigureAwait(false);
        Expect(r, "RECORD");
        if (r.Header("Audio-Latency") is { } al && int.TryParse(al, out int alFrames))
        {
            ReceiverAudioLatencyMs = (int)(alFrames * 1000L / SampleRate);
            Log.Info(Src, $"Receiver reports Audio-Latency {alFrames} frames ({ReceiverAudioLatencyMs} ms)");
        }

        // 6. Volume
        if (_options.VolumePercent is { } vol)
            await SetVolumeAsync(vol, ct).ConfigureAwait(false);

        Log.Info(Src, $"Session ready: codec={_options.Codec}, requested latency={_options.LatencyMs} ms ({_latencyFrames} frames)");
    }

    /// <summary>Starts the real-time sender thread pulling audio from <paramref name="source"/>.</summary>
    public void StartStreaming(IPcmSource source)
    {
        if (_rtsp == null || _serverAudio == null)
            throw new InvalidOperationException("ConnectAsync must succeed first");
        if (_senderThread != null)
            throw new InvalidOperationException("Already streaming");

        Log.Info(Src, $"Start streaming from {source.Description}");
        _senderThread = StartThread(() => SenderLoop(source), "RAOP sender", ThreadPriority.Highest);

        _keepAliveCts = new CancellationTokenSource();
        _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(_keepAliveCts.Token));
    }

    /// <summary>Sets the receiver volume. 0 % mutes; 1..100 % maps linearly onto AirPlay's -30..0 dB.</summary>
    public async Task SetVolumeAsync(double percent, CancellationToken ct = default)
    {
        if (_rtsp == null)
            return;
        percent = Math.Clamp(percent, 0, 100);
        double db = percent <= 0 ? -144.0 : -30.0 + 30.0 * percent / 100.0;
        string body = $"volume: {db.ToString("F6", CultureInfo.InvariantCulture)}\r\n";
        var r = await _rtsp.SendAsync("SET_PARAMETER", _uri, SessionHeaders(new()), Encoding.ASCII.GetBytes(body), "text/parameters", ct)
            .ConfigureAwait(false);
        if (!r.IsSuccess)
            Log.Warn(Src, $"Volume change rejected: {r.StatusCode} {r.Reason}");
        else
            Log.Info(Src, $"Volume set to {percent:0}% ({db:0.0} dB)");
    }

    /// <summary>Stops streaming and tears the session down. Safe to call more than once.</summary>
    public async Task StopAsync()
    {
        if (_stopped)
            return;
        _stopped = true;
        bool wasRunning = _running;
        _running = false;
        _keepAliveCts?.Cancel();
        if (_keepAliveTask != null)
        {
            try
            {
                await _keepAliveTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        _senderThread?.Join(1000);
        _timingThread?.Join(1000);
        _controlThread?.Join(1000);

        if (_rtsp != null && wasRunning)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _rtsp.SendAsync("TEARDOWN", _uri, SessionHeaders(new()), ct: cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(Src, $"TEARDOWN failed: {ex.Message}");
            }
        }
        LogStats("Final");
        Log.Info(Src, "Session closed");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _audioSocket?.Dispose();
        _controlSocket?.Dispose();
        _timingSocket?.Dispose();
        _rtsp?.Dispose();
        _keepAliveCts?.Dispose();
    }

    // ---------------------------------------------------------------- sender

    private void SenderLoop(IPcmSource source)
    {
        using var timer = new TimerResolution(1);
        var pcm = new short[FramesPerPacket * 2];
        var packet = new byte[12 + RaopAudioEncoder.MaxPayloadBytes];
        double ticksPerPacket = Stopwatch.Frequency * (double)FramesPerPacket / SampleRate;
        long lateThreshold = Stopwatch.Frequency / 50; // 20 ms
        long start = Stopwatch.GetTimestamp();
        long nextStats = start + Stopwatch.Frequency * StatsEverySeconds;
        bool warnedNoTiming = false;
        bool forceSync = false;
        long k = 0;

        try
        {
            while (_running)
            {
                long due = start + (long)(k * ticksPerPacket);
                long now = Stopwatch.GetTimestamp();
                long ahead = due - now;
                if (ahead > 0)
                {
                    if (ahead > Stopwatch.Frequency / 500) // > 2 ms
                        Thread.Sleep(1);
                    else
                        Thread.SpinWait(50);
                    continue;
                }

                long late = -ahead;
                if (late > lateThreshold)
                {
                    _stats.LatePackets++;
                    double lateMs = late * 1000.0 / Stopwatch.Frequency;
                    if (lateMs > _stats.MaxLateMs)
                        _stats.MaxLateMs = lateMs;
                    if (lateMs > 500)
                    {
                        // The process was stalled (e.g. system sleep). Restart the timeline instead of bursting.
                        Log.Warn(Src, $"Sender stalled for {lateMs:0} ms; re-anchoring timeline");
                        start = now - (long)(k * ticksPerPacket);
                        due = now;
                        forceSync = true;
                    }
                }

                ushort seq = (ushort)(_seqStart + k);
                uint rtpTime = (uint)(_rtpStart + k * FramesPerPacket);

                if (k % SyncEveryPackets == 0 || forceSync)
                {
                    SendSync(rtpTime, due, first: k == 0);
                    forceSync = false;
                }

                source.Read(pcm);
                int payload = RaopAudioEncoder.Encode(_options.Codec, pcm, packet.AsSpan(12));
                packet[0] = 0x80;
                packet[1] = (byte)(k == 0 ? 0xE0 : 0x60); // marker bit on the first packet, payload type 96
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), seq);
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), rtpTime);
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), _ssrc);
                int length = 12 + payload;

                try
                {
                    _audioSocket!.SendTo(packet, 0, length, SocketFlags.None, _serverAudio!);
                }
                catch (SocketException ex)
                {
                    Log.Warn(Src, $"Audio send failed (seq {seq}): {ex.SocketErrorCode}");
                }

                StoreHistory(seq, packet.AsSpan(0, length));
                _stats.PacketsSent++;
                if (k == 0)
                    Log.Info(Src, $"First audio packet sent (seq {seq}, rtptime {rtpTime}, {length} bytes)");
                k++;

                if (now >= nextStats)
                {
                    nextStats += Stopwatch.Frequency * StatsEverySeconds;
                    LogStats("Stats");
                }
                if (!warnedNoTiming && now - start > Stopwatch.Frequency * 3 && Interlocked.Read(ref _stats.TimingRequests) == 0)
                {
                    warnedNoTiming = true;
                    Log.Warn(Src, "No timing requests received from the receiver after 3 s. Windows Firewall may be " +
                                  "blocking inbound UDP for this program; allow it on private networks.");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Sender thread failed", ex);
            _running = false;
            Faulted?.Invoke(ex);
        }
    }

    private void SendSync(uint rtpNow, long dueTicks, bool first)
    {
        // Sync packet: "the frame rtpNow - latency is to be played at NTP time 'now'".
        Span<byte> p = stackalloc byte[20];
        p[0] = (byte)(first ? 0x90 : 0x80); // extension bit marks the first sync after RECORD/FLUSH
        p[1] = 0xD4;                         // marker + payload type 84 (sync)
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], 7);
        BinaryPrimitives.WriteUInt32BigEndian(p[4..], (uint)(rtpNow - (uint)_latencyFrames));
        BinaryPrimitives.WriteUInt64BigEndian(p[8..], _clock.ToNtp(dueTicks));
        BinaryPrimitives.WriteUInt32BigEndian(p[16..], rtpNow);
        try
        {
            _controlSocket!.SendTo(p, SocketFlags.None, _serverControl!);
            _stats.SyncPacketsSent++;
            if (first)
                Log.Debug(Src, $"First sync sent: rtp={rtpNow} latency={_latencyFrames} frames");
        }
        catch (SocketException ex)
        {
            Log.Warn(Src, $"Sync send failed: {ex.SocketErrorCode}");
        }
    }

    private void StoreHistory(ushort seq, ReadOnlySpan<byte> packet)
    {
        lock (_historyLock)
        {
            ref var slot = ref _history[seq % HistorySize];
            if (slot == null || slot.Length != packet.Length)
                slot = new byte[packet.Length];
            packet.CopyTo(slot);
        }
    }

    // ---------------------------------------------------------------- timing

    private void SendTimingProbe()
    {
        // A timing request from our timing port to the receiver's timing port. Its main purpose is
        // to create a firewall flow; the receiver may or may not answer it.
        Span<byte> p = stackalloc byte[32];
        p.Clear();
        p[0] = 0x80;
        p[1] = 0xD2;
        BinaryPrimitives.WriteUInt16BigEndian(p[2..], 7);
        BinaryPrimitives.WriteUInt64BigEndian(p[24..], _clock.Now());
        try
        {
            // HomePod reports timing_port=0 and sends its timing requests from another port.
            if (_serverTiming!.Port != 0)
                _timingSocket!.SendTo(p, SocketFlags.None, _serverTiming);
            // A small packet to the control port opens that flow as well; receivers ignore unknown types.
            _controlSocket!.SendTo(p[..8], SocketFlags.None, _serverControl!);
        }
        catch (SocketException ex)
        {
            Log.Debug(Src, $"Timing probe failed: {ex.SocketErrorCode}");
        }
    }

    private void TimingLoop()
    {
        var buf = new byte[256];
        var reply = new byte[32];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        bool loggedFirst = false;
        while (_running)
        {
            int n;
            try
            {
                n = _timingSocket!.ReceiveFrom(buf, ref from);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
            {
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_running)
                    return;
                Log.Warn(Src, $"UDP receive error: {ex.Message}");
                Thread.Sleep(100);
                continue;
            }

            long receivedTicks = Stopwatch.GetTimestamp();
            if (n >= 32 && (buf[1] & 0x7F) == 0x52)
            {
                reply[0] = 0x80;
                reply[1] = 0xD3;
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), 7);
                BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4), 0);
                Buffer.BlockCopy(buf, 24, reply, 8, 8); // origin = their transmit time
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(16), _clock.ToNtp(receivedTicks));
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(24), _clock.Now());
                try
                {
                    _timingSocket.SendTo(reply, from);
                }
                catch (SocketException ex)
                {
                    Log.Warn(Src, $"Timing reply failed: {ex.SocketErrorCode}");
                }
                long count = Interlocked.Increment(ref _stats.TimingRequests);
                if (!loggedFirst)
                {
                    loggedFirst = true;
                    Log.Info(Src, $"Receiver started clock synchronisation (timing requests from {from})");
                }
                else if (count % 50 == 0)
                {
                    Log.Trace(Src, $"{count} timing requests answered");
                }
            }
            else if (n >= 2 && (buf[1] & 0x7F) == 0x53)
            {
                Log.Trace(Src, $"Timing reply from {from} (ignored)");
            }
            else
            {
                Log.Debug(Src, $"Unexpected packet on timing port from {from}: {Convert.ToHexString(buf, 0, Math.Min(n, 32))}");
            }
        }
    }

    // ---------------------------------------------------------------- control

    private void ControlLoop()
    {
        var buf = new byte[2048];
        var resend = new byte[4 + 12 + RaopAudioEncoder.MaxPayloadBytes];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (_running)
        {
            int n;
            try
            {
                n = _controlSocket!.ReceiveFrom(buf, ref from);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
            {
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_running)
                    return;
                Log.Warn(Src, $"UDP receive error: {ex.Message}");
                Thread.Sleep(100);
                continue;
            }

            if (n >= 8 && (buf[1] & 0x7F) == 0x55)
            {
                ushort first = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4));
                ushort count = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6));
                Interlocked.Increment(ref _stats.RetransmitRequests);
                int sent = 0, missed = 0;
                for (int i = 0; i < count && i < HistorySize; i++)
                {
                    ushort seq = (ushort)(first + i);
                    int length = 0;
                    lock (_historyLock)
                    {
                        var stored = _history[seq % HistorySize];
                        if (stored != null && BinaryPrimitives.ReadUInt16BigEndian(stored.AsSpan(2)) == seq)
                        {
                            stored.CopyTo(resend, 4);
                            length = stored.Length;
                        }
                    }
                    if (length == 0)
                    {
                        missed++;
                        continue;
                    }
                    resend[0] = 0x80;
                    resend[1] = 0xD6; // retransmitted audio packet
                    BinaryPrimitives.WriteUInt16BigEndian(resend.AsSpan(2), seq);
                    try
                    {
                        _controlSocket.SendTo(resend, 0, 4 + length, SocketFlags.None, _serverControl!);
                        sent++;
                    }
                    catch (SocketException ex)
                    {
                        Log.Warn(Src, $"Retransmit send failed: {ex.SocketErrorCode}");
                    }
                }
                Interlocked.Add(ref _stats.PacketsRetransmitted, sent);
                Interlocked.Add(ref _stats.RetransmitMisses, missed);
                Log.Warn(Src, $"Receiver lost packets: retransmit request seq {first} count {count} -> resent {sent}, unavailable {missed}");
            }
            else
            {
                Log.Debug(Src, $"Unexpected packet on control port from {from}: {Convert.ToHexString(buf, 0, Math.Min(n, 32))}");
            }
        }
    }

    // ---------------------------------------------------------------- RTSP keep-alive

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            try
            {
                var r = await _rtsp!.SendAsync("OPTIONS", "*", ct: ct).ConfigureAwait(false);
                if (!r.IsSuccess)
                    Log.Warn(Src, $"Keep-alive answered {r.StatusCode} {r.Reason}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "RTSP connection lost", ex);
                _running = false;
                Faulted?.Invoke(ex);
                return;
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private void LogStats(string label)
    {
        Log.Info(Src,
            $"{label}: sent={_stats.PacketsSent} late(>20ms)={_stats.LatePackets} maxLate={_stats.MaxLateMs:0.0}ms " +
            $"sync={_stats.SyncPacketsSent} timingReq={Interlocked.Read(ref _stats.TimingRequests)} " +
            $"retransmitReq={Interlocked.Read(ref _stats.RetransmitRequests)} resent={Interlocked.Read(ref _stats.PacketsRetransmitted)} " +
            $"unavailable={Interlocked.Read(ref _stats.RetransmitMisses)}");
    }

    private Dictionary<string, string> SessionHeaders(Dictionary<string, string> headers)
    {
        if (_sessionHeader != null)
            headers["Session"] = _sessionHeader;
        return headers;
    }

    private static void Expect(RtspResponse r, string step)
    {
        if (!r.IsSuccess)
        {
            var ex = new RaopException(step, r.StatusCode, r.Reason);
            Log.Error(Src, ex.Message);
            throw ex;
        }
    }

    private static Dictionary<string, string> ParseTransport(string? header)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (header == null)
            return dict;
        foreach (var part in header.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
                dict[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }
        return dict;
    }

    private static Socket CreateUdpSocket(IPAddress local)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.IOControl(-1744830452, [0, 0, 0, 0], null); // SIO_UDP_CONNRESET off
        }
        catch (Exception)
        {
        }
        s.Bind(new IPEndPoint(local, 0));
        s.ReceiveTimeout = 500;
        return s;
    }

    private static Thread StartThread(Action body, string name, ThreadPriority priority)
    {
        var t = new Thread(() => body()) { IsBackground = true, Name = name, Priority = priority };
        t.Start();
        return t;
    }

    private static uint RandomUInt() => BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));

    private static int MsToFrames(int ms) => (int)((long)ms * SampleRate / 1000);
}
