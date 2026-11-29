using System.Reflection;

namespace RaopCast.Core;

public static class AppInfo
{
    public const string Name = "RaopCast";

    /// <summary>Product version (from Directory.Build.props), without build metadata.</summary>
    public static string Version { get; } = GetVersion();

    private static string GetVersion()
    {
        var info = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(info))
            return typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        int plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }
}
