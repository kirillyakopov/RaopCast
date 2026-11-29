using RaopCast.Core.Audio;
using RaopCast.Core.Discovery;
using RaopCast.Core.Streaming;

namespace RaopCast.Cli;

/// <summary>Streams live system audio (WASAPI loopback) to a receiver.</summary>
public static class StreamCommand
{
    public static int ListSources()
    {
        var devices = CaptureDevices.List();
        if (devices.Count == 0)
        {
            Console.WriteLine("Windows has no active playback device, so there is nothing to capture.");
            Console.WriteLine("Install a virtual audio device (for example VB-Cable), set it as the default output,");
            Console.WriteLine("and RaopCast will capture it.");
            return 3;
        }
        Console.WriteLine("Playback devices that can be captured (use the ID or part of the name with --source):");
        foreach (var d in devices)
            Console.WriteLine($"  {(d.IsDefault ? "*" : " ")} {d.Name}\n      {d.Id}");
        Console.WriteLine("  * = current Windows default output (used when --source is omitted)");
        return 0;
    }

    public static async Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        string? sourceId = null;
        if (options.Get("source") is { } sourceSpec)
        {
            var match = CaptureDevices.List().FirstOrDefault(d => d.Id == sourceSpec)
                        ?? CaptureDevices.List().FirstOrDefault(d => d.Name.Contains(sourceSpec, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                Console.Error.WriteLine($"No playback device matching '{sourceSpec}'. Run 'raopcast-cli sources'.");
                return 2;
            }
            sourceId = match.Id;
            Console.WriteLine($"Capturing \"{match.Name}\"");
        }
        else if (!CaptureDevices.AnyOutputDevice())
        {
            Console.Error.WriteLine("Warning: Windows has no active playback device; nothing can be captured until one appears.");
            Console.Error.WriteLine("Install a virtual audio device such as VB-Cable and select it as the default output.");
        }

        var target = await DeviceResolver.ResolveAsync(options.Get("device"), ct);
        if (target == null)
            return 3;

        var codec = options.Get("codec")?.ToLowerInvariant() switch
        {
            "alac" => RaopCodec.Alac,
            "pcm" => RaopCodec.Pcm,
            _ => target.Device?.PlannedCodec ?? RaopCodec.Pcm,
        };
        int latency = options.GetInt("latency", 500);
        double volume = options.GetDouble("volume", 30);

        await using var engine = new StreamingEngine();
        engine.Changed += () => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {engine.State}: {engine.Status}" +
                                                  (engine.CaptureState is CaptureState.NoOutputDevice ? " (no playback device to capture!)" : ""));
        if (options.GetInt("buffer", 0) is > 0 and var bufferMs)
            Console.WriteLine($"Capture buffer target: {bufferMs} ms");

        bool ok = await engine.StartAsync(new SpeakerTarget(target.Address, target.Port, target.Name, codec), sourceId, latency, volume, ct);
        if (!ok)
            return 4;
        if (options.GetInt("buffer", 0) is > 0 and var b && engine.Source != null)
            engine.Source.TargetBufferMs = b;

        Console.WriteLine($"Streaming system audio, latency {latency} ms. Press Ctrl+C to stop.");
        Console.WriteLine("Keys: +/- volume, [ ] latency -/+ 50 ms");
        double duration = options.GetDouble("duration", 0);
        var started = DateTime.UtcNow;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct);
                if (duration > 0 && (DateTime.UtcNow - started).TotalSeconds >= duration)
                    break;
                while (!Console.IsInputRedirected && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true).KeyChar;
                    switch (key)
                    {
                        case '+' or '=':
                            volume = Math.Min(100, volume + 5);
                            await engine.SetVolumeAsync(volume);
                            Console.WriteLine($"Volume {volume:0}%");
                            break;
                        case '-' or '_':
                            volume = Math.Max(0, volume - 5);
                            await engine.SetVolumeAsync(volume);
                            Console.WriteLine($"Volume {volume:0}%");
                            break;
                        case '[':
                            latency = Math.Max(50, latency - 50);
                            Console.WriteLine($"Latency {latency} ms");
                            await engine.SetLatencyAsync(latency);
                            break;
                        case ']':
                            latency = Math.Min(5000, latency + 50);
                            Console.WriteLine($"Latency {latency} ms");
                            await engine.SetLatencyAsync(latency);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
            // Console input is redirected: just wait for Ctrl+C.
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
        }

        Console.WriteLine("Stopping...");
        await engine.StopAsync();
        return 0;
    }
}
