using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RaopCast.Core.Logging;
using RaopCast.Core.Platform;

namespace RaopCast.Core.Audio;

public enum CaptureState
{
    Stopped,
    Starting,
    Capturing,
    NoOutputDevice,
    Error,
}

/// <summary>
/// Captures everything Windows plays on a render endpoint (WASAPI loopback, shared mode) and
/// writes it as stereo float frames into a <see cref="FrameRing"/>. Runs its own thread, reopens
/// the device on errors, and follows the Windows default device if no explicit device is selected.
/// When nothing is playing, Windows delivers no data; the consumer then generates silence.
/// </summary>
public sealed class LoopbackCapture : IDisposable
{
    private const string Src = "Capture";
    private const long BufferDuration100ns = 100 * 10_000; // 100 ms WASAPI buffer
    private const int PollMs = 3;

    private readonly string? _deviceId;
    private readonly FrameRing _ring;
    private Thread? _thread;
    private volatile bool _running;
    private volatile CaptureState _state = CaptureState.Stopped;

    /// <param name="deviceId">Endpoint ID, or null to follow the Windows default playback device.</param>
    public LoopbackCapture(string? deviceId, FrameRing ring)
    {
        _deviceId = deviceId;
        _ring = ring;
    }

    public CaptureState State => _state;

    public string? DeviceName { get; private set; }

    public string? FormatDescription { get; private set; }

    public event Action<CaptureState>? StateChanged;

    public void Start()
    {
        if (_thread != null)
            return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "WASAPI loopback", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(2000);
        _thread = null;
        SetState(CaptureState.Stopped);
    }

    public void Dispose() => Stop();

    private void SetState(CaptureState s)
    {
        if (_state == s)
            return;
        _state = s;
        try
        {
            StateChanged?.Invoke(s);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"StateChanged handler failed: {ex.Message}");
        }
    }

    private void Run()
    {
        using var timer = new TimerResolution(1);
        int failures = 0;
        while (_running)
        {
            SetState(CaptureState.Starting);
            try
            {
                CaptureOnce();
                failures = 0;
            }
            catch (COMException ex) when ((uint)ex.HResult == 0x80070490) // ERROR_NOT_FOUND
            {
                Log.Warn(Src, "No playback device found. Windows has no active audio output to capture " +
                              "(install a virtual device such as VB-Cable or enable an output).");
                SetState(CaptureState.NoOutputDevice);
                SleepWhileRunning(3000);
            }
            catch (Exception ex)
            {
                failures++;
                Log.Error(Src, $"Capture failed (attempt {failures})", ex);
                SetState(CaptureState.Error);
                SleepWhileRunning(Math.Min(5000, 500 * failures));
            }
        }
    }

    private void CaptureOnce()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = _deviceId == null
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : enumerator.GetDevice(_deviceId);
        if (device.State != DeviceState.Active)
            throw new COMException("Selected playback device is not active", unchecked((int)0x80070490));

        string deviceId = device.ID;
        DeviceName = device.FriendlyName;
        using var client = device.AudioClient;
        var format = client.MixFormat;
        var sample = SampleKind.From(format);
        FormatDescription = $"{format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample}-bit {(sample.IsFloat ? "float" : "PCM")}";

        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, BufferDuration100ns, 0, format, Guid.Empty);
        var capture = client.AudioCaptureClient;
        _ring.SampleRate = format.SampleRate;
        client.Start();
        Log.Info(Src, $"Loopback capture started on '{DeviceName}' ({FormatDescription}), WASAPI buffer {client.BufferSize} frames");
        SetState(CaptureState.Capturing);

        int channels = format.Channels;
        int bytesPerFrame = format.BlockAlign;
        var stereo = new float[4096 * 2];
        long lastDefaultCheck = Environment.TickCount64;
        long silentPackets = 0;
        try
        {
            while (_running)
            {
                int packet = capture.GetNextPacketSize();
                while (packet > 0)
                {
                    IntPtr buffer = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags);
                    if (stereo.Length < frames * 2)
                        stereo = new float[frames * 2];
                    var dst = stereo.AsSpan(0, frames * 2);
                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        dst.Clear();
                        silentPackets++;
                    }
                    else
                    {
                        Convert(buffer, frames, channels, bytesPerFrame, sample, dst);
                    }
                    capture.ReleaseBuffer(frames);
                    if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                        Log.Debug(Src, "WASAPI reported a data discontinuity (capture glitch)");
                    _ring.Write(dst);
                    packet = capture.GetNextPacketSize();
                }

                Thread.Sleep(PollMs);

                if (_deviceId == null && Environment.TickCount64 - lastDefaultCheck > 1000)
                {
                    lastDefaultCheck = Environment.TickCount64;
                    if (CaptureDevices.GetDefaultId(enumerator) is { } current && current != deviceId)
                    {
                        Log.Info(Src, "Windows default playback device changed; switching capture");
                        break;
                    }
                }
            }
        }
        finally
        {
            try
            {
                client.Stop();
            }
            catch (Exception)
            {
            }
            Log.Debug(Src, $"Loopback capture on '{DeviceName}' stopped ({silentPackets} silent packets)");
        }
    }

    private void SleepWhileRunning(int ms)
    {
        for (int t = 0; t < ms && _running; t += 100)
            Thread.Sleep(100);
    }

    private readonly record struct SampleKind(bool IsFloat, int Bits)
    {
        public static SampleKind From(WaveFormat f)
        {
            bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
            if (f is WaveFormatExtensible ext)
                isFloat = ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;
            if (isFloat && f.BitsPerSample != 32)
                throw new NotSupportedException($"Unsupported float format: {f.BitsPerSample}-bit");
            if (!isFloat && f.BitsPerSample is not (16 or 24 or 32))
                throw new NotSupportedException($"Unsupported PCM format: {f.BitsPerSample}-bit");
            return new SampleKind(isFloat, f.BitsPerSample);
        }
    }

    /// <summary>Converts native frames to stereo float (first two channels; mono is duplicated).</summary>
    private static unsafe void Convert(IntPtr buffer, int frames, int channels, int bytesPerFrame, SampleKind kind, Span<float> dst)
    {
        byte* p = (byte*)buffer;
        int bytesPerSample = kind.Bits / 8;
        for (int i = 0; i < frames; i++)
        {
            byte* frame = p + (long)i * bytesPerFrame;
            float l = ReadSample(frame, kind);
            float r = channels > 1 ? ReadSample(frame + bytesPerSample, kind) : l;
            dst[2 * i] = l;
            dst[2 * i + 1] = r;
        }
    }

    private static unsafe float ReadSample(byte* s, SampleKind kind)
    {
        if (kind.IsFloat)
            return *(float*)s;
        return kind.Bits switch
        {
            16 => *(short*)s / 32768f,
            24 => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
            _ => *(int*)s / 2147483648f,
        };
    }
}
