using RaopCast.Cli;
using RaopCast.Core;
using RaopCast.Core.Logging;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var options = CommandLine.Parse(args);
if (options.Command is null or "help" || options.Flags.ContainsKey("help"))
{
    CommandLine.PrintUsage();
    return 0;
}

Log.ConsoleLevel = options.Flags.ContainsKey("trace") ? LogLevel.Trace
    : options.Flags.ContainsKey("verbose") ? LogLevel.Debug
    : LogLevel.Warn;
Log.FileLevel = options.Flags.ContainsKey("trace") ? LogLevel.Trace : LogLevel.Debug;
Log.Initialize("raopcast-cli", console: true);
Log.Info("CLI", $"{AppInfo.Name} {AppInfo.Version} CLI, command '{options.Command}', OS {Environment.OSVersion}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    int code = options.Command switch
    {
        "discover" => await DiscoverCommand.RunAsync(options, cts.Token),
        "play" => await PlayCommand.RunAsync(options, cts.Token),
        "stream" => await StreamCommand.RunAsync(options, cts.Token),
        "sources" => StreamCommand.ListSources(),
        _ => CommandLine.Unknown(options.Command),
    };
    return code;
}
catch (OperationCanceledException)
{
    Console.WriteLine("Cancelled.");
    return 130;
}
catch (Exception ex)
{
    Log.Error("CLI", "Unhandled error", ex);
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}
finally
{
    if (Log.FilePath != null)
        Console.WriteLine($"Log file: {Log.FilePath}");
    Log.Shutdown();
}
