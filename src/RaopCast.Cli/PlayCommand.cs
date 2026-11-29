using RaopCast.Core.Audio;
using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;
using RaopCast.Core.Raop;

namespace RaopCast.Cli;

/// <summary>Plays a test tone or a WAV file on a receiver (stage 2 protocol test).</summary>
public static class PlayCommand
{
    public static async Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        var target = await DeviceResolver.ResolveAsync(options.Get("device"), ct);
        if (target == null)
            return 3;

        IPcmSource source;
        WavFileSource? wav = null;
        if (options.Get("wav") is { } path)
        {
            wav = new WavFileSource(path, options.Flags.ContainsKey("loop"));
            source = wav;
        }
        else
        {
            source = new ToneSource(options.GetDouble("tone", 440));
        }

        var sessionOptions = new RaopSessionOptions
        {
            LatencyMs = options.GetInt("latency", 1000),
            VolumePercent = options.Flags.ContainsKey("volume") ? options.GetDouble("volume", 30) : 30,
            AuthSetup = options.Flags.ContainsKey("auth-setup"),
            Codec = ChooseCodec(options.Get("codec"), target.Device),
        };
        if (options.Get("user-agent") is { } ua)
            sessionOptions.UserAgent = ua;

        double duration = options.GetDouble("duration", wav != null ? 0 : 10);

        Console.WriteLine($"Connecting (codec {AirPlayDevice.CodecName(sessionOptions.Codec)}, latency {sessionOptions.LatencyMs} ms, " +
                          $"volume {sessionOptions.VolumePercent:0}%)...");
        await using var session = new RaopSession(target.Address, target.Port, sessionOptions);
        using var faultCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? fault = null;
        session.Faulted += ex =>
        {
            fault = ex;
            faultCts.Cancel();
        };

        try
        {
            await session.ConnectAsync(ct);
        }
        catch (RaopException ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"The receiver rejected the connection: {ex.Message}");
            return 4;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or System.Net.Sockets.SocketException)
        {
            Log.Error("CLI", "Connection failed", ex);
            Console.Error.WriteLine($"Connection failed: {ex.Message}");
            return 4;
        }

        if (session.ReceiverAudioLatencyMs is { } al)
            Console.WriteLine($"Receiver reports its own output latency: {al} ms");

        session.StartStreaming(source);
        Console.WriteLine($"Streaming {source.Description}.");
        Console.WriteLine(duration > 0 ? $"Playing for {duration:0.#} s (Ctrl+C to stop)..." : "Press Ctrl+C to stop.");

        var started = DateTime.UtcNow;
        try
        {
            while (!faultCts.IsCancellationRequested)
            {
                await Task.Delay(200, faultCts.Token);
                if (duration > 0 && (DateTime.UtcNow - started).TotalSeconds >= duration)
                    break;
                if (wav is { Finished: true })
                {
                    // Let the receiver play out its buffer before tearing down.
                    await Task.Delay(sessionOptions.LatencyMs + 300, faultCts.Token);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        Console.WriteLine("Stopping...");
        await session.StopAsync();
        var s = session.Stats;
        Console.WriteLine($"Packets sent: {s.PacketsSent}, late: {s.LatePackets}, receiver retransmit requests: {s.RetransmitRequests}, " +
                          $"timing requests: {s.TimingRequests}");
        if (fault != null)
        {
            Console.Error.WriteLine($"Session failed: {fault.Message}");
            return 5;
        }
        return 0;
    }

    private static RaopCodec ChooseCodec(string? requested, AirPlayDevice? device)
    {
        switch (requested?.ToLowerInvariant())
        {
            case "pcm":
                return RaopCodec.Pcm;
            case "alac":
                return RaopCodec.Alac;
            case null or "":
                return device?.PlannedCodec ?? RaopCodec.Pcm;
            default:
                throw new ArgumentException($"Unknown codec '{requested}' (use pcm or alac)");
        }
    }
}
