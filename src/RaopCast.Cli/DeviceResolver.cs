using System.Net;
using RaopCast.Core.Discovery;
using RaopCast.Core.Logging;

namespace RaopCast.Cli;

public sealed record ResolvedDevice(IPAddress Address, int Port, string Name, AirPlayDevice? Device);

/// <summary>Resolves the --device argument: an IP[:port], a device name (or part of it), or a device ID.</summary>
public static class DeviceResolver
{
    public static async Task<ResolvedDevice?> ResolveAsync(string? spec, CancellationToken ct)
    {
        if (spec != null && TryParseEndpoint(spec, out var ip, out int port))
        {
            Log.Info("CLI", $"Using receiver address {ip}:{port} given on the command line");
            return new ResolvedDevice(ip, port, spec, null);
        }

        Console.WriteLine("Searching for AirPlay receivers...");
        using var browser = new MdnsBrowser();
        var devices = (await browser.BrowseAsync(TimeSpan.FromSeconds(3), ct))
            .Where(d => d.PreferredAddress != null && d.RaopPort > 0)
            .ToList();

        AirPlayDevice? match = null;
        if (spec == null)
        {
            if (devices.Count == 1)
                match = devices[0];
        }
        else
        {
            match = devices.FirstOrDefault(d => d.Name.Equals(spec, StringComparison.OrdinalIgnoreCase))
                    ?? devices.FirstOrDefault(d => d.Id.Equals(spec.Replace(":", ""), StringComparison.OrdinalIgnoreCase))
                    ?? devices.FirstOrDefault(d => d.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
        }

        if (match == null)
        {
            Console.Error.WriteLine(spec == null
                ? devices.Count == 0 ? "No AirPlay receivers found." : "Several receivers found; choose one with --device:"
                : $"No receiver matching '{spec}' found. Available:");
            foreach (var d in devices)
                Console.Error.WriteLine($"  \"{d.Name}\"  ({d.ModelName}, {d.PreferredAddress}:{d.RaopPort})");
            return null;
        }

        Console.WriteLine($"Using \"{match.Name}\" ({match.ModelName}) at {match.PreferredAddress}:{match.RaopPort}");
        return new ResolvedDevice(match.PreferredAddress!, match.RaopPort, match.Name, match);
    }

    private static bool TryParseEndpoint(string spec, out IPAddress address, out int port)
    {
        port = 7000;
        if (IPEndPoint.TryParse(spec, out var ep) && spec.Contains('.'))
        {
            address = ep.Address;
            if (ep.Port != 0)
                port = ep.Port;
            return true;
        }
        address = IPAddress.None;
        return false;
    }
}
