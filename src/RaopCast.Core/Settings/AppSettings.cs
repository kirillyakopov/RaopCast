using System.Text.Json;
using RaopCast.Core.Logging;

namespace RaopCast.Core.Settings;

/// <summary>User settings persisted as JSON in %APPDATA%\RaopCast\settings.json.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Device ID (MAC) of the last selected speaker.</summary>
    public string? SpeakerId { get; set; }

    public string? SpeakerName { get; set; }

    /// <summary>Last known address, used when discovery does not find the speaker in time.</summary>
    public string? SpeakerAddress { get; set; }

    public int SpeakerPort { get; set; } = 7000;

    public int LatencyMs { get; set; } = 500;

    public double VolumePercent { get; set; } = 30;

    /// <summary>Playback endpoint to capture; null follows the Windows default output.</summary>
    public string? CaptureDeviceId { get; set; }

    public bool AutoConnect { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Warn("Settings", $"Cannot read settings, using defaults: {ex.Message}");
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            string tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn("Settings", $"Cannot save settings: {ex.Message}");
        }
    }
}
