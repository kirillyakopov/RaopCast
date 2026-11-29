using NAudio.CoreAudioApi;
using RaopCast.Core.Logging;

namespace RaopCast.Core.Audio;

public sealed record CaptureDeviceInfo(string Id, string Name, bool IsDefault);

/// <summary>Lists Windows playback (render) endpoints that can be captured through WASAPI loopback.</summary>
public static class CaptureDevices
{
    public static IReadOnlyList<CaptureDeviceInfo> List()
    {
        var result = new List<CaptureDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = GetDefaultId(enumerator);
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d)
                    result.Add(new CaptureDeviceInfo(d.ID, d.FriendlyName, d.ID == defaultId));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Capture", $"Cannot enumerate playback devices: {ex.Message}");
        }
        return result;
    }

    /// <summary>True if Windows has at least one active playback device.</summary>
    public static bool AnyOutputDevice() => List().Count > 0;

    internal static string? GetDefaultId(MMDeviceEnumerator enumerator)
    {
        try
        {
            using var d = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return d.ID;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Known virtual cable devices that are good capture sources when the PC has no speakers.</summary>
    public static bool IsVirtualCable(string name) =>
        name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)
        || name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
}
