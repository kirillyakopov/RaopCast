using RaopCast.Core.Logging;

namespace RaopCast.Core.Audio;

/// <summary>
/// Bridges the capture ring buffer to the RAOP sender: resamples to 44.1 kHz, keeps the ring
/// at a small target fill level by nudging the resampling ratio (clock drift compensation),
/// and outputs silence while no audio is being captured, so the RTP stream never stops.
/// </summary>
public sealed class LiveSource : IPcmSource
{
    private const string Src = "Source";
    private const int OutputRate = 44100;
    private const double MaxAdjust = 0.001;   // +-1000 ppm (pitch change < 2 cents, inaudible)
    private const double Gain = 0.05;         // ratio adjustment per second of fill error
    private const double FillSmoothing = 0.02;

    private readonly FrameRing _ring;
    private SincResampler? _resampler;
    private float[] _work = new float[352 * 2];
    private bool _playing;
    private double _fillEma;
    private long _lastStatsTicks = Environment.TickCount64;
    private volatile float _peak;
    private long _pendingGapTicks;
    private int _pendingMissing;

    public LiveSource(FrameRing ring, int targetBufferMs = 40)
    {
        _ring = ring;
        TargetBufferMs = targetBufferMs;
    }

    /// <summary>Amount of captured audio kept in reserve against capture jitter, in milliseconds.</summary>
    public int TargetBufferMs { get; set; }

    public string Description => $"system audio (loopback, buffer target {TargetBufferMs} ms)";

    /// <summary>Peak level of recent output, 0..1 (decays smoothly).</summary>
    public float PeakLevel => _peak;

    public long Underruns { get; private set; }

    /// <summary>Current drift correction in parts per million.</summary>
    public double DriftPpm { get; private set; }

    public double FillMs => _ring.SampleRate > 0 ? _ring.Count * 1000.0 / _ring.SampleRate : 0;

    /// <summary>Drops buffered audio and waits for fresh audio (used on (re)connect).</summary>
    public void Reset()
    {
        _ring.Clear();
        _playing = false;
        _pendingGapTicks = 0;
        _resampler?.Reset();
    }

    public void Read(Span<short> interleaved)
    {
        int frames = interleaved.Length / 2;
        int rate = _ring.SampleRate;
        if (rate <= 0)
        {
            OutputSilence(interleaved);
            return;
        }

        if (_resampler == null || _resampler.InputRate != rate)
        {
            _resampler = new SincResampler(rate, OutputRate);
            _playing = false;
            Log.Info(Src, $"Resampling {rate} Hz -> {OutputRate} Hz");
        }

        int targetFrames = Math.Max(1, TargetBufferMs * rate / 1000);
        int fill = _ring.Count;

        if (!_playing)
        {
            if (fill < targetFrames)
            {
                OutputSilence(interleaved);
                return;
            }
            // Nothing is trimmed here so the very beginning of a sound is never lost.
            _fillEma = fill;
            _playing = true;
            if (_pendingGapTicks != 0 && Environment.TickCount64 - _pendingGapTicks < 250)
            {
                Underruns++;
                Log.Warn(Src, $"Capture buffer underrun ({_pendingMissing} frames missing, audible gap); " +
                              "increase the capture buffer if this repeats");
            }
            else
            {
                Log.Debug(Src, "Audio present: playback started");
            }
            _pendingGapTicks = 0;
        }

        // Drift control: keep the ring around the target fill level.
        _fillEma += FillSmoothing * (fill - _fillEma);
        double errorSeconds = (_fillEma - targetFrames) / rate;
        double adjust = Math.Clamp(errorSeconds * Gain, -MaxAdjust, MaxAdjust);
        _resampler.Step = _resampler.NominalStep * (1 + adjust);
        DriftPpm = adjust * 1e6;

        if (_work.Length < frames * 2)
            _work = new float[frames * 2];
        var work = _work.AsSpan(0, frames * 2);
        int missing = _resampler.Process(work, _ring);

        float peak = 0;
        for (int i = 0; i < work.Length; i++)
        {
            float v = work[i];
            float a = Math.Abs(v);
            if (a > peak)
                peak = a;
            interleaved[i] = (short)Math.Clamp((int)MathF.Round(v * 32767f), short.MinValue, short.MaxValue);
        }
        _peak = Math.Max(peak, _peak * 0.85f);

        if (missing > 0)
        {
            // Either the sound stopped (Windows delivers nothing while silent) or capture was late.
            // Decide later: if audio resumes almost immediately, it was a real underrun.
            _playing = false;
            _pendingGapTicks = Environment.TickCount64;
            _pendingMissing = missing;
        }

        if (Environment.TickCount64 - _lastStatsTicks > 10_000)
        {
            _lastStatsTicks = Environment.TickCount64;
            Log.Debug(Src, $"Fill {FillMs:0.0} ms (target {TargetBufferMs}), drift correction {DriftPpm:+0;-0} ppm, " +
                           $"underruns {Underruns}, ring overflow frames {_ring.OverflowFrames}");
        }
    }

    private void OutputSilence(Span<short> interleaved)
    {
        interleaved.Clear();
        _peak *= 0.85f;
    }
}
