namespace RaopCast.Core.Audio;

/// <summary>
/// Stereo band-limited (windowed-sinc, polyphase) resampler with a continuously adjustable ratio.
/// The ratio can be nudged by a few hundred ppm per call to compensate clock drift without clicks.
/// 64 taps, Kaiser window (beta 9, ~90 dB stop band), 512 interpolated phases.
/// </summary>
public sealed class SincResampler
{
    private const int Taps = 64;
    private const int HalfTaps = Taps / 2;
    private const int Phases = 512;
    private const double KaiserBeta = 9.0;

    private readonly float[] _table; // (Phases + 1) rows of Taps coefficients
    private float[] _history;        // interleaved stereo input frames
    private int _historyFrames;
    private double _position;        // fractional input frame index of the next output frame

    public SincResampler(int inputRate, int outputRate)
    {
        InputRate = inputRate;
        OutputRate = outputRate;
        NominalStep = (double)inputRate / outputRate;
        Step = NominalStep;
        _table = BuildTable(inputRate, outputRate);
        _history = new float[8192 * 2];
        Reset();
    }

    public int InputRate { get; }
    public int OutputRate { get; }

    /// <summary>Input frames consumed per output frame at the nominal rates.</summary>
    public double NominalStep { get; }

    /// <summary>Current input frames per output frame (nominal step adjusted for drift).</summary>
    public double Step { get; set; }

    /// <summary>Clears history (the filter starts from silence).</summary>
    public void Reset()
    {
        Array.Clear(_history);
        _historyFrames = HalfTaps; // leading zeros so the first output frame has full context
        _position = HalfTaps - 1;
    }

    /// <summary>
    /// Produces output.Length/2 frames, pulling input from <paramref name="ring"/>.
    /// Missing input is replaced by silence; returns the number of missing input frames (0 = no underrun).
    /// </summary>
    public int Process(Span<float> output, FrameRing ring)
    {
        int outFrames = output.Length / 2;
        // Input frames needed so that the last output frame has its full right-hand context.
        double lastPos = _position + Step * (outFrames - 1);
        int needed = (int)Math.Floor(lastPos) + HalfTaps + 1 - _historyFrames;
        int missing = 0;
        if (needed > 0)
        {
            EnsureCapacity(_historyFrames + needed);
            var dst = _history.AsSpan(_historyFrames * 2, needed * 2);
            int got = ring.Read(dst);
            if (got < needed)
            {
                dst[(got * 2)..].Clear();
                missing = needed - got;
            }
            _historyFrames += needed;
        }

        for (int o = 0; o < outFrames; o++)
        {
            int center = (int)_position;
            double phase = (_position - center) * Phases;
            int p = (int)phase;
            float t = (float)(phase - p);
            int row0 = p * Taps;
            int row1 = row0 + Taps;
            int start = (center - HalfTaps + 1) * 2;
            float l = 0, r = 0;
            for (int j = 0; j < Taps; j++)
            {
                float c = _table[row0 + j] + t * (_table[row1 + j] - _table[row0 + j]);
                l += c * _history[start + 2 * j];
                r += c * _history[start + 2 * j + 1];
            }
            output[2 * o] = l;
            output[2 * o + 1] = r;
            _position += Step;
        }

        // Discard history that is no longer needed.
        int consumed = (int)_position - HalfTaps + 1;
        if (consumed > 0)
        {
            int keep = _historyFrames - consumed;
            Array.Copy(_history, consumed * 2, _history, 0, keep * 2);
            _historyFrames = keep;
            _position -= consumed;
        }
        return missing;
    }

    private void EnsureCapacity(int frames)
    {
        if (_history.Length < frames * 2)
            Array.Resize(ref _history, Math.Max(frames * 2, _history.Length * 2));
    }

    private static float[] BuildTable(int inputRate, int outputRate)
    {
        // Cut-off just below the lower Nyquist frequency, relative to the input rate.
        double cutoff = 0.5 * Math.Min(inputRate, outputRate) * 0.91;
        double w = 2.0 * cutoff / inputRate;
        double i0Beta = BesselI0(KaiserBeta);
        var table = new float[(Phases + 1) * Taps];
        for (int p = 0; p <= Phases; p++)
        {
            double frac = (double)p / Phases;
            double sum = 0;
            var row = new double[Taps];
            for (int j = 0; j < Taps; j++)
            {
                double x = j - (HalfTaps - 1) - frac; // distance of tap j from the output position
                double u = x / HalfTaps;
                double window = Math.Abs(u) >= 1 ? 0 : BesselI0(KaiserBeta * Math.Sqrt(1 - u * u)) / i0Beta;
                double arg = Math.PI * w * x;
                double sinc = Math.Abs(arg) < 1e-12 ? 1 : Math.Sin(arg) / arg;
                row[j] = w * sinc * window;
                sum += row[j];
            }
            for (int j = 0; j < Taps; j++)
                table[p * Taps + j] = (float)(row[j] / sum); // unity DC gain
        }
        return table;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, half = x / 2;
        for (int k = 1; k < 50; k++)
        {
            term *= half / k;
            double t2 = term * term;
            sum += t2;
            if (t2 < sum * 1e-15)
                break;
        }
        return sum;
    }
}
