using System.Diagnostics;

namespace RaopCast.Core.Audio;

/// <summary>
/// Thread-safe FIFO of interleaved stereo float frames between the capture thread (writer)
/// and the sender thread (reader). On overflow the oldest frames are discarded.
/// </summary>
public sealed class FrameRing(int capacityFrames)
{
    private readonly object _lock = new();
    private readonly float[] _data = new float[capacityFrames * 2];
    private int _readFrame;
    private int _count;
    private long _lastWriteTicks;
    private int _sampleRate;

    public int CapacityFrames { get; } = capacityFrames;

    /// <summary>Sample rate of the frames currently stored (set by the writer; 0 = unknown).</summary>
    public int SampleRate
    {
        get => Volatile.Read(ref _sampleRate);
        set
        {
            lock (_lock)
            {
                if (_sampleRate != value)
                {
                    _count = 0;
                    _readFrame = 0;
                }
                _sampleRate = value;
            }
        }
    }

    public long OverflowFrames { get; private set; }

    public int Count
    {
        get
        {
            lock (_lock)
                return _count;
        }
    }

    /// <summary>Time since the last write, in milliseconds.</summary>
    public double MsSinceLastWrite =>
        (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastWriteTicks)) * 1000.0 / Stopwatch.Frequency;

    public void Write(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / 2;
        lock (_lock)
        {
            if (frames > CapacityFrames)
            {
                interleaved = interleaved[^(CapacityFrames * 2)..];
                OverflowFrames += frames - CapacityFrames;
                frames = CapacityFrames;
            }
            int overflow = _count + frames - CapacityFrames;
            if (overflow > 0)
            {
                _readFrame = (_readFrame + overflow) % CapacityFrames;
                _count -= overflow;
                OverflowFrames += overflow;
            }
            int writeFrame = (_readFrame + _count) % CapacityFrames;
            int first = Math.Min(frames, CapacityFrames - writeFrame);
            interleaved[..(first * 2)].CopyTo(_data.AsSpan(writeFrame * 2));
            if (first < frames)
                interleaved[(first * 2)..].CopyTo(_data);
            _count += frames;
        }
        Interlocked.Exchange(ref _lastWriteTicks, Stopwatch.GetTimestamp());
    }

    /// <summary>Reads up to destination.Length/2 frames; returns the number of frames read.</summary>
    public int Read(Span<float> destination)
    {
        lock (_lock)
        {
            int frames = Math.Min(destination.Length / 2, _count);
            int first = Math.Min(frames, CapacityFrames - _readFrame);
            _data.AsSpan(_readFrame * 2, first * 2).CopyTo(destination);
            if (first < frames)
                _data.AsSpan(0, (frames - first) * 2).CopyTo(destination[(first * 2)..]);
            _readFrame = (_readFrame + frames) % CapacityFrames;
            _count -= frames;
            return frames;
        }
    }

    /// <summary>Drops frames so that at most <paramref name="keepFrames"/> remain (newest kept).</summary>
    public void Trim(int keepFrames)
    {
        lock (_lock)
        {
            if (_count > keepFrames)
            {
                int drop = _count - keepFrames;
                _readFrame = (_readFrame + drop) % CapacityFrames;
                _count = keepFrames;
            }
        }
    }

    public void Clear() => Trim(0);
}
