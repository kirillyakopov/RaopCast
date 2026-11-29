using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;

namespace RaopCast.Cli;

public static class DiscoverCommand
{
    public static async Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        double seconds = options.GetDouble("timeout", 4);
        bool raw = options.Flags.ContainsKey("raw");

        Console.WriteLine($"Browsing for AirPlay audio receivers for {seconds:0.#} s...");
        using var browser = new MdnsBrowser();
        var devices = await browser.BrowseAsync(TimeSpan.FromSeconds(seconds), ct);

        if (devices.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("No AirPlay audio receivers found.");
            Console.WriteLine("Check that the PC and the speaker are on the same network/subnet, that Windows");
            Console.WriteLine("Firewall allows this program on private networks, and that the network profile");
            Console.WriteLine("is set to 'Private'. Run with --trace and inspect the log for details.");
            return 3;
        }

        Console.WriteLine();
        Console.WriteLine($"Found {devices.Count} device(s):");
        int index = 1;
        foreach (var d in devices)
        {
            Console.WriteLine();
            Print(index++, d, raw);
            LogDevice(d);
        }
        return 0;
    }

    private static void Print(int index, AirPlayDevice d, bool raw)
    {
        Console.WriteLine($"[{index}] {d.Name}");
        Console.WriteLine($"    Model        : {d.ModelName}{(d.ModelId != null && d.ModelId != d.ModelName ? $" ({d.ModelId})" : "")}");
        Console.WriteLine($"    Device ID    : {d.Id}");
        Console.WriteLine($"    Host         : {d.HostName ?? "(unresolved)"}");
        Console.WriteLine($"    Addresses    : {(d.Addresses.Count > 0 ? string.Join(", ", d.Addresses) : "(unresolved)")}");
        Console.WriteLine($"    RAOP port    : {(d.RaopPort > 0 ? d.RaopPort : "(unresolved)")}");
        if (d.AirPlayPort > 0)
            Console.WriteLine($"    AirPlay port : {d.AirPlayPort}");
        Console.WriteLine($"    Codecs (cn)  : {Join(d.Codecs.Select(AirPlayDevice.CodecName))}");
        Console.WriteLine($"    Encrypt (et) : {Join(d.EncryptionTypes.Select(AirPlayDevice.EncryptionName))}");
        Console.WriteLine($"    Transport    : {Value(d.RaopTxt, "tp") ?? "UDP (default)"}");
        Console.WriteLine($"    Format       : {Value(d.RaopTxt, "sr") ?? "?"} Hz, {Value(d.RaopTxt, "ss") ?? "?"} bit, {Value(d.RaopTxt, "ch") ?? "?"} ch");
        Console.WriteLine($"    Status (sf)  : 0x{d.StatusFlags:X} {Join(StatusFlagBits.Describe(d.StatusFlags))}");
        Console.WriteLine($"    Features     : 0x{d.Features:X} {Join(FeatureBits.Describe(d.Features))}");
        Console.WriteLine($"    Password     : {(d.PasswordRequired ? "required" : "not required")}{(d.PinRequired ? ", PIN required" : "")}");
        Console.WriteLine($"    Firmware     : {Value(d.RaopTxt, "vs") ?? Value(d.AirPlayTxt, "srcvers") ?? "?"}");
        Console.WriteLine($"    RaopCast plan: codec {(d.PlannedCodec is { } c ? AirPlayDevice.CodecName(c) : "none usable")}, security {d.PlannedSecurity}");

        if (raw)
        {
            Console.WriteLine("    TXT _raop._tcp:");
            foreach (var kv in d.RaopTxt.OrderBy(k => k.Key))
                Console.WriteLine($"      {kv.Key}={kv.Value}");
            if (d.AirPlayTxt.Count > 0)
            {
                Console.WriteLine("    TXT _airplay._tcp:");
                foreach (var kv in d.AirPlayTxt.OrderBy(k => k.Key))
                    Console.WriteLine($"      {kv.Key}={kv.Value}");
            }
        }
    }

    private static void LogDevice(AirPlayDevice d)
    {
        Log.Info("Discover",
            $"Device '{d.Name}' model={d.ModelId} id={d.Id} host={d.HostName} addr=[{string.Join(", ", d.Addresses)}] " +
            $"raop={d.RaopPort} airplay={d.AirPlayPort} plan={d.PlannedCodec}/{d.PlannedSecurity}");
        Log.Debug("Discover", $"  raop TXT: {string.Join(" ", d.RaopTxt.Select(kv => $"{kv.Key}={kv.Value}"))}");
        Log.Debug("Discover", $"  airplay TXT: {string.Join(" ", d.AirPlayTxt.Select(kv => $"{kv.Key}={kv.Value}"))}");
    }

    private static string Join(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count == 0 ? "(none)" : string.Join(", ", list);
    }

    private static string? Value(IReadOnlyDictionary<string, string> txt, string key) =>
        txt.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
}
