using Microsoft.Win32;
using RaopCast.Core.Logging;

namespace RaopCast.App;

/// <summary>"Start with Windows" through the per-user Run key (no administrator rights needed).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RaopCast";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --minimized");
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info("App", $"Start with Windows {(enabled ? "enabled" : "disabled")}");
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"Cannot change autostart: {ex.Message}");
        }
    }
}
