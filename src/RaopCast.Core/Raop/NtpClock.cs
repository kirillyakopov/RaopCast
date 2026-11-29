using System.Diagnostics;

namespace RaopCast.Core.Raop;

/// <summary>
/// Monotonic clock expressed as 64-bit NTP timestamps (seconds since 1900 in the high 32 bits,
/// fraction in the low 32 bits). It is anchored to wall time once and then advances with the
/// high-resolution Stopwatch, so it never jumps when Windows adjusts the system time.
/// The receiver synchronises to this clock through the timing port.
/// </summary>
public sealed class NtpClock
{
    private static readonly DateTime NtpEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly long _anchorTicks;
    private readonly ulong _anchorNtp;

    public NtpClock()
    {
        _anchorTicks = Stopwatch.GetTimestamp();
        var sinceEpoch = DateTime.UtcNow - NtpEpoch;
        ulong seconds = (ulong)sinceEpoch.Ticks / TimeSpan.TicksPerSecond;
        ulong remainderTicks = (ulong)sinceEpoch.Ticks % TimeSpan.TicksPerSecond;
        _anchorNtp = (seconds << 32) + (ulong)((UInt128)remainderTicks * (1UL << 32) / TimeSpan.TicksPerSecond);
    }

    public static long NowTicks => Stopwatch.GetTimestamp();

    /// <summary>Converts a Stopwatch timestamp into an NTP timestamp.</summary>
    public ulong ToNtp(long stopwatchTicks)
    {
        long delta = stopwatchTicks - _anchorTicks;
        if (delta >= 0)
            return _anchorNtp + (ulong)((UInt128)(ulong)delta * (1UL << 32) / (ulong)Stopwatch.Frequency);
        return _anchorNtp - (ulong)((UInt128)(ulong)(-delta) * (1UL << 32) / (ulong)Stopwatch.Frequency);
    }

    public ulong Now() => ToNtp(Stopwatch.GetTimestamp());
}
