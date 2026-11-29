using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RaopCast.Core.Discovery;

/// <summary>Audio codecs a RAOP receiver can announce in the "cn" TXT key.</summary>
public enum RaopCodec
{
    Pcm = 0,
    Alac = 1,
    Aac = 2,
    AacEld = 3,
}

/// <summary>Encryption / authentication types a RAOP receiver can announce in the "et" TXT key.</summary>
public enum RaopEncryption
{
    None = 0,
    Rsa = 1,
    FairPlay = 3,
    MfiSap = 4,
    FairPlaySapV25 = 5,
}

/// <summary>An AirPlay audio receiver discovered via DNS-SD (merged from _raop._tcp and _airplay._tcp).</summary>
public sealed class AirPlayDevice
{
    /// <summary>Stable identifier: the device MAC/ID in upper-case hex without separators.</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable name (from the _airplay._tcp instance or the part after '@' in the RAOP instance).</summary>
    public required string Name { get; init; }

    public string? RaopInstance { get; init; }
    public string? AirPlayInstance { get; init; }
    public string? HostName { get; init; }
    public IReadOnlyList<IPAddress> Addresses { get; init; } = [];
    public int RaopPort { get; init; }
    public int AirPlayPort { get; init; }
    public IReadOnlyDictionary<string, string> RaopTxt { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> AirPlayTxt { get; init; } = new Dictionary<string, string>();

    /// <summary>Preferred address to connect to (IPv4 first).</summary>
    public IPAddress? PreferredAddress =>
        Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? Addresses.FirstOrDefault();

    public string? ModelId => Get(RaopTxt, "am") ?? Get(AirPlayTxt, "model");

    public string ModelName => ModelId switch
    {
        null => "unknown",
        "AudioAccessory1,1" or "AudioAccessory1,2" => "HomePod",
        "AudioAccessory5,1" => "HomePod mini",
        "AudioAccessory6,1" => "HomePod (2nd generation)",
        var m when m.StartsWith("AirPort", StringComparison.Ordinal) => "AirPort Express",
        var m when m.StartsWith("AppleTV", StringComparison.Ordinal) => "Apple TV",
        var m when m.StartsWith("Mac", StringComparison.Ordinal) || m.StartsWith("iMac", StringComparison.Ordinal) => "Mac",
        var m => m,
    };

    public IReadOnlyList<RaopCodec> Codecs => ParseIntList(Get(RaopTxt, "cn")).Select(i => (RaopCodec)i).ToList();

    public IReadOnlyList<RaopEncryption> EncryptionTypes =>
        ParseIntList(Get(RaopTxt, "et")).Select(i => (RaopEncryption)i).ToList();

    /// <summary>Status flags ("sf" in RAOP TXT, "flags" in AirPlay TXT).</summary>
    public long StatusFlags => ParseHexOrInt(Get(RaopTxt, "sf") ?? Get(AirPlayTxt, "flags"));

    /// <summary>Feature bits ("ft" in RAOP TXT, "features" in AirPlay TXT); may be "low,high" 32-bit halves.</summary>
    public ulong Features => ParseFeatures(Get(RaopTxt, "ft") ?? Get(AirPlayTxt, "features"));

    public bool PasswordRequired =>
        string.Equals(Get(RaopTxt, "pw") ?? Get(AirPlayTxt, "pw"), "true", StringComparison.OrdinalIgnoreCase)
        || (StatusFlags & StatusFlagBits.PasswordRequired) != 0;

    public bool PinRequired => (StatusFlags & StatusFlagBits.PinRequired) != 0;

    public bool SupportsUdpTransport =>
        (Get(RaopTxt, "tp") ?? "UDP").Split(',').Any(t => t.Trim().Equals("UDP", StringComparison.OrdinalIgnoreCase));

    /// <summary>Codec RaopCast will use: uncompressed PCM if offered, otherwise uncompressed ALAC frames.</summary>
    public RaopCodec? PlannedCodec =>
        Codecs.Contains(RaopCodec.Pcm) ? RaopCodec.Pcm
        : Codecs.Contains(RaopCodec.Alac) || Codecs.Count == 0 ? RaopCodec.Alac
        : null;

    /// <summary>
    /// Session security RaopCast will use, mirroring what open-source senders do:
    /// no encryption if allowed, else RSA (AirPort Express), else the MFi "auth-setup" handshake.
    /// </summary>
    public string PlannedSecurity
    {
        get
        {
            var et = EncryptionTypes;
            if (et.Count == 0 || et.Contains(RaopEncryption.None))
                return et.Contains(RaopEncryption.MfiSap) ? "none (+auth-setup)" : "none";
            if (et.Contains(RaopEncryption.Rsa))
                return "RSA";
            if (et.Contains(RaopEncryption.MfiSap))
                return "auth-setup";
            return "unsupported (FairPlay only)";
        }
    }

    public static string CodecName(RaopCodec c) => c switch
    {
        RaopCodec.Pcm => "PCM",
        RaopCodec.Alac => "ALAC",
        RaopCodec.Aac => "AAC",
        RaopCodec.AacEld => "AAC-ELD",
        _ => $"unknown({(int)c})",
    };

    public static string EncryptionName(RaopEncryption e) => e switch
    {
        RaopEncryption.None => "none",
        RaopEncryption.Rsa => "RSA",
        RaopEncryption.FairPlay => "FairPlay",
        RaopEncryption.MfiSap => "MFi-SAP",
        RaopEncryption.FairPlaySapV25 => "FairPlay SAPv2.5",
        _ => $"unknown({(int)e})",
    };

    private static string? Get(IReadOnlyDictionary<string, string> txt, string key) =>
        txt.TryGetValue(key, out var v) ? v : null;

    private static IEnumerable<int> ParseIntList(string? s) =>
        string.IsNullOrWhiteSpace(s)
            ? []
            : s.Split(',').Select(p => int.TryParse(p.Trim(), out int v) ? v : -1).Where(v => v >= 0);

    private static long ParseHexOrInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return 0;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long h) ? h : 0;
        return long.TryParse(s, out long d) ? d : 0;
    }

    private static ulong ParseFeatures(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return 0;
        var parts = s.Split(',');
        ulong low = (ulong)ParseHexOrInt(parts[0]) & 0xFFFFFFFF;
        ulong high = parts.Length > 1 ? (ulong)ParseHexOrInt(parts[1]) & 0xFFFFFFFF : 0;
        return (high << 32) | low;
    }
}

/// <summary>
/// Status flag bits as documented by the community (unofficial; Apple does not publish them).
/// </summary>
public static class StatusFlagBits
{
    public const long ProblemDetected = 1 << 0;
    public const long NotConfigured = 1 << 1;
    public const long AudioCableAttached = 1 << 2;
    public const long PinRequired = 1 << 3;
    public const long SupportsAirPlayFromCloud = 1 << 6;
    public const long PasswordRequired = 1 << 7;
    public const long OneTimePairingRequired = 1 << 9;
    public const long SetupForHomeKitAccessControl = 1 << 10;
    public const long SupportsRelay = 1 << 11;
    public const long SilentPrimary = 1 << 12;
    public const long TightSyncIsGroupLeader = 1 << 13;
    public const long TightSyncBuddyNotReachable = 1 << 14;
    public const long ReceiverSessionIsActive = 1 << 17;

    public static IEnumerable<string> Describe(long flags)
    {
        (long Bit, string Name)[] known =
        [
            (ProblemDetected, "ProblemDetected"),
            (NotConfigured, "NotConfigured"),
            (AudioCableAttached, "AudioCableAttached"),
            (PinRequired, "PinRequired"),
            (SupportsAirPlayFromCloud, "AirPlayFromCloud"),
            (PasswordRequired, "PasswordRequired"),
            (OneTimePairingRequired, "OneTimePairingRequired"),
            (SetupForHomeKitAccessControl, "HomeKitAccessControl"),
            (SupportsRelay, "Relay"),
            (SilentPrimary, "SilentPrimary"),
            (TightSyncIsGroupLeader, "TightSyncGroupLeader"),
            (TightSyncBuddyNotReachable, "TightSyncBuddyNotReachable"),
            (ReceiverSessionIsActive, "SessionActive"),
        ];
        foreach (var (bit, name) in known)
            if ((flags & bit) != 0)
                yield return name;
    }
}

/// <summary>
/// Feature bits as documented by the community (unofficial). Only the bits relevant to RAOP are named.
/// </summary>
public static class FeatureBits
{
    public static IEnumerable<string> Describe(ulong features)
    {
        (int Bit, string Name)[] known =
        [
            (9, "Audio"),
            (11, "AudioRedundant"),
            (14, "Auth-FairPlay"),
            (23, "Auth-RSA"),
            (26, "Auth-MFi"),
            (27, "LegacyPairing"),
            (38, "BufferedAudio"),
            (40, "PTP"),
            (46, "HomeKitPairing"),
            (48, "CoreUtilsPairing"),
        ];
        foreach (var (bit, name) in known)
            if ((features & (1UL << bit)) != 0)
                yield return name;
    }
}
