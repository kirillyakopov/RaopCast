using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace RaopCast.Core.Logging;

public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
}

/// <summary>
/// Minimal asynchronous logger. Callers (including real-time audio threads) only enqueue;
/// a background thread does the file and console I/O so logging never blocks the audio path.
/// </summary>
public static class Log
{
    private const int MaxLogFiles = 20;

    private static readonly BlockingCollection<Entry> Queue = new(new ConcurrentQueue<Entry>(), 10_000);
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static Thread? _worker;
    private static StreamWriter? _file;
    private static long _dropped;

    /// <summary>Minimum level written to the log file.</summary>
    public static LogLevel FileLevel { get; set; } = LogLevel.Debug;

    /// <summary>Minimum level echoed to the console (if console output is enabled).</summary>
    public static LogLevel ConsoleLevel { get; set; } = LogLevel.Info;

    public static bool ConsoleEnabled { get; set; }

    /// <summary>Full path of the current log file, or null if file logging is not active.</summary>
    public static string? FilePath { get; private set; }

    /// <summary>Raised on the logger thread for every entry (used by the GUI log view).</summary>
    public static event Action<LogLevel, string>? EntryWritten;

    private readonly record struct Entry(DateTime Time, double Uptime, LogLevel Level, string Source, string Message);

    /// <summary>Opens a new log file in %APPDATA%\RaopCast\logs and starts the writer thread.</summary>
    public static void Initialize(string sessionName, bool console)
    {
        ConsoleEnabled = console;
        if (_worker != null)
            return;

        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            PruneOldLogs();
            FilePath = Path.Combine(AppPaths.LogDirectory,
                $"{sessionName}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _file = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            FilePath = null;
            Console.Error.WriteLine($"Warning: cannot open log file: {ex.Message}");
        }

        _worker = new Thread(WriterLoop) { IsBackground = true, Name = "Log writer" };
        _worker.Start();

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    public static void Trace(string source, string message) => Write(LogLevel.Trace, source, message);
    public static void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public static void Warn(string source, string message) => Write(LogLevel.Warn, source, message);
    public static void Error(string source, string message) => Write(LogLevel.Error, source, message);

    public static void Error(string source, string message, Exception ex) =>
        Write(LogLevel.Error, source, $"{message}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex}");

    public static bool IsEnabled(LogLevel level) =>
        level >= FileLevel || (ConsoleEnabled && level >= ConsoleLevel) || EntryWritten != null;

    public static void Write(LogLevel level, string source, string message)
    {
        if (!IsEnabled(level))
            return;
        var entry = new Entry(DateTime.Now, Clock.Elapsed.TotalSeconds, level, source, message);
        if (!Queue.TryAdd(entry))
            Interlocked.Increment(ref _dropped);
    }

    /// <summary>Flushes pending entries and closes the file.</summary>
    public static void Shutdown()
    {
        if (_worker == null)
            return;
        Queue.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(2));
        _file?.Dispose();
        _file = null;
    }

    private static void WriterLoop()
    {
        foreach (var e in Queue.GetConsumingEnumerable())
        {
            long dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0)
                WriteLine(new Entry(DateTime.Now, Clock.Elapsed.TotalSeconds, LogLevel.Warn, "Log",
                    $"{dropped} log entries dropped (queue full)"));
            WriteLine(e);
        }
    }

    private static void WriteLine(Entry e)
    {
        string level = e.Level switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Info => "INF",
            LogLevel.Warn => "WRN",
            _ => "ERR",
        };
        string line = $"{e.Time:HH:mm:ss.fff} [{e.Uptime,9:F3}] {level} {e.Source}: {e.Message}";

        try
        {
            if (_file != null && e.Level >= FileLevel)
                _file.WriteLine(line);
        }
        catch
        {
            // Never let logging failures crash the app.
        }

        if (ConsoleEnabled && e.Level >= ConsoleLevel)
        {
            var writer = e.Level >= LogLevel.Warn ? Console.Error : Console.Out;
            writer.WriteLine($"{level} {e.Source}: {e.Message}");
        }

        try
        {
            EntryWritten?.Invoke(e.Level, line);
        }
        catch
        {
            // Subscriber errors are ignored.
        }
    }

    private static void PruneOldLogs()
    {
        try
        {
            var files = new DirectoryInfo(AppPaths.LogDirectory).GetFiles("*.log")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(MaxLogFiles - 1);
            foreach (var f in files)
                f.Delete();
        }
        catch
        {
            // Best effort.
        }
    }
}
