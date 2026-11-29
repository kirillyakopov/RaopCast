using NAudio.CoreAudioApi;
using NAudio.Wave;
using RaopCast.Core.Logging;

namespace RaopCast.Core.Audio;

/// <summary>
/// Plays short clicks on a Windows playback device (the one RaopCast captures), so the click travels the
/// same path as any other system sound: render, loopback capture, resampling, network and the speaker's
/// playback delay. Used by the latency test.
/// </summary>
public sealed class ClickPlayer : IDisposable
{
    private const string Src = "Click";

    private readonly WasapiOut _output;
    private readonly ClickProvider _provider;
    private readonly MMDevice _device;

    /// <param name="deviceId">Playback device ID, or null for the Windows default output.</param>
    public ClickPlayer(string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        _device = deviceId != null
            ? enumerator.GetDevice(deviceId)
            : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        var mix = _device.AudioClient.MixFormat;
        _provider = new ClickProvider(mix.SampleRate, mix.Channels);
        _output = new WasapiOut(_device, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
        _output.Init(_provider);
        _output.Play();
        DeviceName = _device.FriendlyName;
        Log.Info(Src, $"Click output on '{DeviceName}' ({mix.SampleRate} Hz, {mix.Channels} ch)");
    }

    public string DeviceName { get; }

    /// <summary>Starts a click with the next audio buffer (a few milliseconds from now).</summary>
    public void Click() => _provider.Trigger();

    public void Dispose()
    {
        try
        {
            _output.Stop();
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Stop failed: {ex.Message}");
        }
        _output.Dispose();
        _device.Dispose();
    }

    /// <summary>Silence, plus a short tone burst with a sharp attack whenever triggered.</summary>
    private sealed class ClickProvider : IWaveProvider
    {
        private readonly float[] _click;
        private readonly int _channels;
        private int _position = -1;
        private volatile bool _pending;

        public ClickProvider(int sampleRate, int channels)
        {
            _channels = channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

            // 25 ms burst at 2 kHz: 0.5 ms attack (a clear onset), exponential decay.
            int length = sampleRate * 25 / 1000;
            int attack = Math.Max(1, sampleRate / 2000);
            _click = new float[length];
            for (int i = 0; i < length; i++)
            {
                double envelope = i < attack ? (double)i / attack : Math.Exp(-(i - attack) / (sampleRate * 0.006));
                _click[i] = (float)(0.7 * envelope * Math.Sin(2 * Math.PI * 2000 * i / sampleRate));
            }
        }

        public WaveFormat WaveFormat { get; }

        public void Trigger() => _pending = true;

        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
            samples.Clear();
            if (_pending)
            {
                _pending = false;
                _position = 0;
            }
            if (_position >= 0)
            {
                int frames = samples.Length / _channels;
                for (int f = 0; f < frames && _position < _click.Length; f++, _position++)
                {
                    for (int c = 0; c < _channels; c++)
                        samples[f * _channels + c] = _click[_position];
                }
                if (_position >= _click.Length)
                    _position = -1;
            }
            return count;
        }
    }
}
