using System.Net;
using System.Net.Sockets;
using System.Text;
using RaopCast.Core.Logging;

namespace RaopCast.Core.Raop;

public sealed class RtspResponse
{
    public required int StatusCode { get; init; }
    public required string Reason { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public byte[] Body { get; init; } = [];

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>The receiver closed the RTSP connection (typically because another sender took over).</summary>
public sealed class RtspConnectionClosedException() : IOException("RTSP connection closed by the receiver");

/// <summary>Minimal RTSP/1.0 client over TCP with request/response logging.</summary>
public sealed class RtspClient : IDisposable
{
    private const string Src = "RTSP";

    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly byte[] _buffer = new byte[16384];
    private NetworkStream? _stream;
    private int _bufStart;
    private int _bufEnd;
    private int _cseq;

    /// <summary>Headers sent with every request (User-Agent, DACP-ID, ...).</summary>
    public Dictionary<string, string> DefaultHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public IPEndPoint? LocalEndPoint => _tcp.Client.LocalEndPoint as IPEndPoint;
    public IPEndPoint? RemoteEndPoint => _tcp.Client.RemoteEndPoint as IPEndPoint;

    public async Task ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        Log.Info(Src, $"Connecting to {address}:{port}...");
        try
        {
            await _tcp.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"TCP connection to {address}:{port} timed out");
        }
        _stream = _tcp.GetStream();
        Log.Info(Src, $"Connected {LocalEndPoint} -> {RemoteEndPoint}");
    }

    public async Task<RtspResponse> SendAsync(string method, string uri,
        IReadOnlyDictionary<string, string>? headers = null, byte[]? body = null, string? contentType = null,
        CancellationToken ct = default)
    {
        if (_stream == null)
            throw new InvalidOperationException("Not connected");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int cseq = ++_cseq;
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(uri).Append(" RTSP/1.0\r\n");
            sb.Append("CSeq: ").Append(cseq).Append("\r\n");
            foreach (var kv in DefaultHeaders)
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            if (headers != null)
                foreach (var kv in headers)
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            if (body != null)
            {
                if (contentType != null)
                    sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
                sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            }
            sb.Append("\r\n");
            string head = sb.ToString();

            if (Log.IsEnabled(LogLevel.Debug))
                Log.Debug(Src, $"> request\n{Indent(head)}{DescribeBody(body, contentType)}");

            await _stream.WriteAsync(Encoding.UTF8.GetBytes(head), ct).ConfigureAwait(false);
            if (body is { Length: > 0 })
                await _stream.WriteAsync(body, ct).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ResponseTimeout);
            RtspResponse response;
            try
            {
                response = await ReadResponseAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"No RTSP response to {method} within {ResponseTimeout.TotalSeconds:0} s");
            }

            if (response.Header("CSeq") is { } rc && rc.Trim() != cseq.ToString())
                Log.Warn(Src, $"CSeq mismatch: sent {cseq}, got {rc}");

            var level = response.IsSuccess ? LogLevel.Debug : LogLevel.Warn;
            if (Log.IsEnabled(level))
            {
                var rh = new StringBuilder();
                rh.Append($"RTSP/1.0 {response.StatusCode} {response.Reason}\n");
                foreach (var kv in response.Headers)
                    rh.Append($"{kv.Key}: {kv.Value}\n");
                Log.Write(level, Src, $"< response to {method} (CSeq {cseq})\n{Indent(rh.ToString())}" +
                                      DescribeBody(response.Body, response.Header("Content-Type")));
            }
            return response;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<RtspResponse> ReadResponseAsync(CancellationToken ct)
    {
        string statusLine = await ReadLineAsync(ct).ConfigureAwait(false);
        // Skip stray empty lines between messages.
        while (statusLine.Length == 0)
            statusLine = await ReadLineAsync(ct).ConfigureAwait(false);

        var parts = statusLine.Split(' ', 3);
        if (parts.Length < 2 || !parts[0].StartsWith("RTSP/", StringComparison.Ordinal) || !int.TryParse(parts[1], out int code))
            throw new IOException($"Malformed RTSP status line: '{statusLine}'");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            string line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line.Length == 0)
                break;
            int colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        byte[] body = [];
        if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out int length) && length > 0)
            body = await ReadBytesAsync(length, ct).ConfigureAwait(false);

        return new RtspResponse
        {
            StatusCode = code,
            Reason = parts.Length > 2 ? parts[2] : "",
            Headers = headers,
            Body = body,
        };
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (_bufStart == _bufEnd)
                await FillAsync(ct).ConfigureAwait(false);
            byte b = _buffer[_bufStart++];
            if (b == (byte)'\n')
                break;
            line.Add(b);
            if (line.Count > 8192)
                throw new IOException("RTSP header line too long");
        }
        if (line.Count > 0 && line[^1] == (byte)'\r')
            line.RemoveAt(line.Count - 1);
        return Encoding.UTF8.GetString(line.ToArray());
    }

    private async Task<byte[]> ReadBytesAsync(int count, CancellationToken ct)
    {
        var result = new byte[count];
        int filled = 0;
        while (filled < count)
        {
            if (_bufStart == _bufEnd)
                await FillAsync(ct).ConfigureAwait(false);
            int n = Math.Min(count - filled, _bufEnd - _bufStart);
            Buffer.BlockCopy(_buffer, _bufStart, result, filled, n);
            _bufStart += n;
            filled += n;
        }
        return result;
    }

    private async Task FillAsync(CancellationToken ct)
    {
        int n = await _stream!.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
        if (n == 0)
            throw new RtspConnectionClosedException();
        _bufStart = 0;
        _bufEnd = n;
    }

    private static string Indent(string text) =>
        string.Join("\n", text.TrimEnd('\r', '\n').Split('\n').Select(l => "    " + l.TrimEnd('\r')));

    private static string DescribeBody(byte[]? body, string? contentType)
    {
        if (body is not { Length: > 0 })
            return "";
        bool text = contentType != null &&
                    (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                     || contentType.Contains("sdp", StringComparison.OrdinalIgnoreCase));
        if (text && body.Length <= 4096)
            return "\n    [body]\n" + Indent(Encoding.UTF8.GetString(body));
        string hex = Convert.ToHexString(body.AsSpan(0, Math.Min(body.Length, 64)));
        return $"\n    [body: {body.Length} bytes, {contentType ?? "no content type"}] {hex}{(body.Length > 64 ? "..." : "")}";
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _tcp.Dispose();
        _lock.Dispose();
    }
}
