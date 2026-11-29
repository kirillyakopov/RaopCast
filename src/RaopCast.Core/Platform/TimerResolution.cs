using System.Runtime.InteropServices;

namespace RaopCast.Core.Platform;

/// <summary>
/// Requests 1 ms system timer resolution while alive so Thread.Sleep(1) really sleeps ~1 ms.
/// On Windows 11 the request only affects this process.
/// </summary>
public sealed partial class TimerResolution : IDisposable
{
    private readonly uint _period;
    private bool _active;

    public TimerResolution(uint periodMs = 1)
    {
        _period = periodMs;
        _active = TimeBeginPeriod(periodMs) == 0;
    }

    public void Dispose()
    {
        if (_active)
        {
            TimeEndPeriod(_period);
            _active = false;
        }
    }

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint period);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint period);
}
