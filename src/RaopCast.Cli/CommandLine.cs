using RaopCast.Core;

namespace RaopCast.Cli;

/// <summary>Very small "command --flag value" parser; avoids an external dependency.</summary>
public sealed class CommandLine
{
    public string? Command { get; private init; }
    public Dictionary<string, string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Positional { get; } = [];

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine { Command = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant() : null };
        for (int i = result.Command == null ? 0 : 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                string key = a[2..];
                string value = "";
                int eq = key.IndexOf('=');
                if (eq >= 0)
                {
                    value = key[(eq + 1)..];
                    key = key[..eq];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    value = args[++i];
                }
                result.Flags[key] = value;
            }
            else if (a is "-h" or "/?")
            {
                result.Flags["help"] = "";
            }
            else if (a == "-v")
            {
                result.Flags["verbose"] = "";
            }
            else
            {
                result.Positional.Add(a);
            }
        }
        return result;
    }

    public string? Get(string key) => Flags.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

    public double GetDouble(string key, double defaultValue) =>
        Get(key) is { } s && double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : defaultValue;

    public int GetInt(string key, int defaultValue) =>
        Get(key) is { } s && int.TryParse(s, out int v) ? v : defaultValue;

    public static void PrintUsage()
    {
        Console.WriteLine($"""
            {AppInfo.Name} {AppInfo.Version} - stream Windows audio to AirPlay (RAOP) speakers

            Usage: raopcast-cli <command> [options]

            Commands:
              discover            Find AirPlay audio receivers on the local network
                --timeout <sec>   Browse duration in seconds (default 4)
                --raw             Also print all raw TXT records

              play                Play a test tone or a WAV file on a receiver
                --device <x>      Receiver name (or part of it), device ID, or IP[:port].
                                  May be omitted if only one receiver is on the network.
                --tone <hz>       Sine tone frequency (default 440; used when --wav is not given)
                --wav <file>      Play a WAV file instead of the tone
                --loop            Loop the WAV file
                --duration <sec>  Stop after this many seconds (tone default 10, 0 = until Ctrl+C)
                --latency <ms>    Playback delay requested from the receiver (default 1000)
                --volume <0-100>  Receiver volume in percent (default 30)
                --codec pcm|alac  Audio encoding (default: PCM if the receiver supports it)
                --auth-setup      Perform the MFi auth-setup handshake before streaming
                --user-agent <s>  Override the RTSP User-Agent header (debugging)

              stream              Stream live system audio (everything Windows plays)
                --device <x>      Receiver, as for 'play'
                --latency <ms>    Playback delay (default 500); change live with [ and ]
                --volume <0-100>  Receiver volume (default 30); change live with + and -
                --source <x>      Playback device to capture (ID or part of the name; default: Windows default output)
                --buffer <ms>     Capture jitter buffer target (default 40)
                --duration <sec>  Stop after this many seconds (default: until Ctrl+C)
                --codec pcm|alac  Audio encoding

              sources             List playback devices that can be captured

            Global options:
              -v, --verbose       Show debug messages on the console
              --trace             Log everything, including every mDNS record and packet
              -h, --help          Show this help

            Logs are written to %APPDATA%\RaopCast\logs.
            """);
    }

    public static int Unknown(string? command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'. Run 'raopcast-cli help'.");
        return 2;
    }
}
