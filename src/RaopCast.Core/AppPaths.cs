namespace RaopCast.Core;

/// <summary>
/// Well-known locations for user data. Everything lives under %APPDATA%\RaopCast,
/// never next to the executable or inside the source tree.
/// </summary>
public static class AppPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RaopCast");

    public static string LogDirectory { get; } = Path.Combine(DataDirectory, "logs");

    public static string SettingsFile { get; } = Path.Combine(DataDirectory, "settings.json");
}
