namespace RaopCast.Core.Audio;

/// <summary>Continuous sine test tone. Dropouts and clicks are easy to hear on a steady tone.</summary>
public sealed class ToneSource(double frequencyHz = 440, double levelDbfs = -14) : IPcmSource
{
    private const int SampleRate = 44100;
    private const int FadeInFrames = SampleRate / 50; // 20 ms

    private readonly double _amplitude = 32767 * Math.Pow(10, levelDbfs / 20);
    private readonly double _step = 2 * Math.PI * frequencyHz / SampleRate;
    private double _phase;
    private long _frames;

    public string Description => $"sine tone {frequencyHz:0.#} Hz at {levelDbfs:0} dBFS";

    public void Read(Span<short> interleaved)
    {
        for (int i = 0; i < interleaved.Length; i += 2)
        {
            double gain = _frames < FadeInFrames ? (double)_frames / FadeInFrames : 1.0;
            short s = (short)Math.Round(Math.Sin(_phase) * _amplitude * gain);
            interleaved[i] = s;
            interleaved[i + 1] = s;
            _phase += _step;
            if (_phase > 2 * Math.PI)
                _phase -= 2 * Math.PI;
            _frames++;
        }
    }
}
