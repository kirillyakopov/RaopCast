using RaopCast.Core;
using RaopCast.Core.Logging;

namespace RaopCast.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Single instance: a second launch just brings the running window to the front.
        using var mutex = new Mutex(true, @"Local\RaopCast.SingleInstance", out bool isFirst);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\RaopCast.Show");
        if (!isFirst)
        {
            showSignal.Set();
            return;
        }

        // English UI and logs: format numbers the same way regardless of the Windows region settings.
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

        Log.Initialize("raopcast", console: false);
        Log.Info("App", $"{AppInfo.Name} {AppInfo.Version} starting, OS {Environment.OSVersion}");

        Application.ThreadException += (_, e) => Log.Error("App", "Unhandled UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                Log.Error("App", "Unhandled exception", ex);
            Log.Shutdown();
        };

        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);

        bool startHidden = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        using var form = new MainForm(startHidden, showSignal);
        Application.Run(form);

        Log.Info("App", "Exiting");
        Log.Shutdown();
    }
}
