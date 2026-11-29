using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RaopCast.Core.Logging;

namespace RaopCast.Core.Discovery;

/// <summary>
/// Small self-contained mDNS / DNS-SD browser for AirPlay audio receivers.
/// It sends queries from an ephemeral port on every IPv4 interface (responders answer such
/// "legacy unicast" queries directly) and, when possible, also listens on UDP 5353 for
/// multicast answers. No Bonjour service or third-party library is required.
/// </summary>
public sealed class MdnsBrowser : IDisposable
{
    public const string RaopService = "_raop._tcp.local";
    public const string AirPlayService = "_airplay._tcp.local";

    private const string Src = "mDNS";
    private const int MdnsPort = 5353;
    private const int SioUdpConnReset = -1744830452; // SIO_UDP_CONNRESET
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");
    private static readonly IPEndPoint MulticastEndPoint = new(MulticastGroup, MdnsPort);

    private readonly object _lock = new();
    private readonly Dictionary<string, DnsRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Socket> _querySockets = [];
    private Socket? _listenSocket;

    /// <summary>Discovers RAOP receivers for the given duration and returns them sorted by name.</summary>
    public async Task<IReadOnlyList<AirPlayDevice>> BrowseAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        OpenSockets();
        if (_querySockets.Count == 0)
        {
            Log.Error(Src, "No usable IPv4 network interface with multicast support was found");
            return [];
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receivers = _querySockets.Select(s => ReceiveLoopAsync(s, cts.Token)).ToList();
        if (_listenSocket != null)
            receivers.Add(ReceiveLoopAsync(_listenSocket, cts.Token));

        var deadline = DateTime.UtcNow + duration;
        var interval = TimeSpan.FromMilliseconds(700);
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                SendQueries(BuildQuestions());
                var wait = deadline - DateTime.UtcNow;
                await Task.Delay(wait < interval ? wait : interval, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            cts.Cancel();
            try
            {
                await Task.WhenAll(receivers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var devices = BuildDevices();
        Log.Info(Src, $"Browse finished: {devices.Count} RAOP device(s), {_records.Count} cached record(s)");
        return devices;
    }

    private void OpenSockets()
    {
        if (_querySockets.Count > 0)
            return;

        foreach (var (nic, address) in GetInterfaceAddresses())
        {
            try
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                DisableConnReset(s);
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                s.Bind(new IPEndPoint(address, 0));
                _querySockets.Add(s);
                Log.Debug(Src, $"Query socket on interface '{nic.Name}' ({address}) -> {s.LocalEndPoint}");
            }
            catch (SocketException ex)
            {
                Log.Warn(Src, $"Cannot open query socket on {address}: {ex.SocketErrorCode}");
            }
        }

        // Optional shared listener on 5353 to also catch multicast replies and announcements.
        try
        {
            var l = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            DisableConnReset(l);
            l.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            l.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            foreach (var (_, address) in GetInterfaceAddresses())
            {
                try
                {
                    l.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(MulticastGroup, address));
                }
                catch (SocketException ex)
                {
                    Log.Debug(Src, $"Join multicast group on {address} failed: {ex.SocketErrorCode}");
                }
            }
            _listenSocket = l;
            Log.Debug(Src, "Listening on UDP 5353 (shared)");
        }
        catch (SocketException ex)
        {
            Log.Debug(Src, $"UDP 5353 not available ({ex.SocketErrorCode}); relying on unicast replies only");
        }
    }

    private static IEnumerable<(NetworkInterface Nic, IPAddress Address)> GetInterfaceAddresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || !nic.SupportsMulticast)
                continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    yield return (nic, ua.Address);
            }
        }
    }

    private static void DisableConnReset(Socket s)
    {
        try
        {
            s.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch (Exception)
        {
            // Not critical.
        }
    }

    private List<(string, DnsType)> BuildQuestions()
    {
        var questions = new List<(string, DnsType)>
        {
            (RaopService, DnsType.PTR),
            (AirPlayService, DnsType.PTR),
        };

        lock (_lock)
        {
            foreach (var instance in InstancesOf(RaopService).Concat(InstancesOf(AirPlayService)))
            {
                var srv = Find(instance, DnsType.SRV).FirstOrDefault();
                if (srv == null)
                    questions.Add((instance, DnsType.SRV));
                if (!Find(instance, DnsType.TXT).Any())
                    questions.Add((instance, DnsType.TXT));
                if (srv?.Target != null && !Find(srv.Target, DnsType.A).Any())
                    questions.Add((srv.Target, DnsType.A));
            }
        }
        return questions;
    }

    private void SendQueries(List<(string, DnsType)> questions)
    {
        // Keep packets comfortably below the typical MTU.
        foreach (var chunk in questions.Chunk(12))
        {
            byte[] packet;
            try
            {
                packet = DnsMessage.BuildQuery(chunk);
            }
            catch (ArgumentException ex)
            {
                Log.Warn(Src, $"Skipping malformed query: {ex.Message}");
                continue;
            }

            foreach (var s in _querySockets)
            {
                try
                {
                    s.SendTo(packet, MulticastEndPoint);
                }
                catch (SocketException ex)
                {
                    Log.Debug(Src, $"Send on {s.LocalEndPoint} failed: {ex.SocketErrorCode}");
                }
            }
        }
        Log.Trace(Src, $"Sent {questions.Count} question(s): {string.Join(", ", questions.Select(q => $"{q.Item2} {q.Item1}"))}");
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[9000];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Log.Debug(Src, $"Receive error on {socket.LocalEndPoint}: {ex.SocketErrorCode}");
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var records = DnsMessage.ParseRecords(buffer.AsSpan(0, result.ReceivedBytes));
            if (records.Count == 0)
                continue;
            lock (_lock)
            {
                foreach (var r in records)
                {
                    string key = $"{r.Type}|{r.Name}|{r.Target}|{r.Port}|{r.Address}|{(r.TxtStrings == null ? "" : string.Join("\u0001", r.TxtStrings))}";
                    if (r.Type == DnsType.TXT)
                        key = $"TXT|{r.Name}"; // keep only the latest TXT per instance
                    if (_records.TryAdd(key, r) || r.Type == DnsType.TXT)
                    {
                        _records[key] = r;
                        Log.Trace(Src, $"From {result.RemoteEndPoint}: {r}");
                    }
                }
            }
        }
    }

    private IEnumerable<string> InstancesOf(string service) =>
        _records.Values
            .Where(r => r.Type == DnsType.PTR && r.Target != null && r.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Target!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private IEnumerable<DnsRecord> Find(string name, DnsType type) =>
        _records.Values.Where(r => r.Type == type && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string> ToTxtDictionary(DnsRecord? txt)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in txt?.TxtStrings ?? [])
        {
            int eq = s.IndexOf('=');
            if (eq < 0)
                dict[s] = "";
            else
                dict[s[..eq]] = s[(eq + 1)..];
        }
        return dict;
    }

    private static string InstanceLabel(string instance, string service) =>
        instance.EndsWith("." + service, StringComparison.OrdinalIgnoreCase)
            ? instance[..^(service.Length + 1)]
            : instance;

    private static string NormalizeId(string id) => id.Replace(":", "").Replace("-", "").ToUpperInvariant();

    private List<AirPlayDevice> BuildDevices()
    {
        lock (_lock)
        {
            // Index _airplay._tcp instances by device id and by host name.
            var airplay = new List<(string Instance, DnsRecord? Srv, Dictionary<string, string> Txt)>();
            foreach (var instance in InstancesOf(AirPlayService))
            {
                airplay.Add((instance, Find(instance, DnsType.SRV).FirstOrDefault(),
                    ToTxtDictionary(Find(instance, DnsType.TXT).FirstOrDefault())));
            }

            var devices = new List<AirPlayDevice>();
            foreach (var instance in InstancesOf(RaopService))
            {
                var srv = Find(instance, DnsType.SRV).FirstOrDefault();
                var txt = ToTxtDictionary(Find(instance, DnsType.TXT).FirstOrDefault());
                string label = InstanceLabel(instance, RaopService);
                int at = label.IndexOf('@');
                string id = at > 0 ? NormalizeId(label[..at]) : NormalizeId(label);
                string raopName = at > 0 ? label[(at + 1)..] : label;

                var match = airplay.FirstOrDefault(a =>
                    (a.Txt.TryGetValue("deviceid", out var did) && NormalizeId(did) == id)
                    || (srv?.Target != null && a.Srv?.Target != null
                        && a.Srv.Target.Equals(srv.Target, StringComparison.OrdinalIgnoreCase)));

                var addresses = srv?.Target == null
                    ? []
                    : Find(srv.Target, DnsType.A).Concat(Find(srv.Target, DnsType.AAAA))
                        .Select(r => r.Address!).Distinct().ToList();

                if (srv == null || addresses.Count == 0)
                    Log.Debug(Src, $"RAOP instance '{label}' is not fully resolved (SRV={(srv != null)}, addresses={addresses.Count})");

                devices.Add(new AirPlayDevice
                {
                    Id = id,
                    Name = match.Instance != null ? InstanceLabel(match.Instance, AirPlayService) : raopName,
                    RaopInstance = instance,
                    AirPlayInstance = match.Instance,
                    HostName = srv?.Target,
                    Addresses = addresses,
                    RaopPort = srv?.Port ?? 0,
                    AirPlayPort = match.Srv?.Port ?? 0,
                    RaopTxt = txt,
                    AirPlayTxt = match.Txt ?? new Dictionary<string, string>(),
                });
            }

            foreach (var a in airplay.Where(a => devices.All(d => d.AirPlayInstance != a.Instance)))
                Log.Debug(Src, $"AirPlay-only device without RAOP service ignored: '{InstanceLabel(a.Instance, AirPlayService)}'");

            return devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    public void Dispose()
    {
        foreach (var s in _querySockets)
            s.Dispose();
        _querySockets.Clear();
        _listenSocket?.Dispose();
        _listenSocket = null;
    }
}
