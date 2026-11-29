using System.Buffers.Binary;
using System.Text;

namespace RaopCast.Core.Audio;

/// <summary>
/// Plays a WAV file (PCM 8/16/24/32-bit or IEEE float, mono or stereo, any sample rate).
/// The file is decoded into memory and, if needed, converted to 44.1 kHz with simple linear
/// interpolation (adequate for testing; live capture uses a proper resampler).
/// </summary>
public sealed class WavFileSource : IPcmSource
{
    private const int TargetRate = 44100;

    private readonly short[] _samples; // interleaved stereo at 44.1 kHz
    private readonly bool _loop;
    private long _position;

    public WavFileSource(string path, bool loop)
    {
        _loop = loop;
        var info = Decode(File.ReadAllBytes(path), out var left, out var right);
        if (info.SampleRate != TargetRate)
            (left, right) = (Resample(left, info.SampleRate), Resample(right, info.SampleRate));

        _samples = new short[left.Length * 2];
        for (int i = 0; i < left.Length; i++)
        {
            _samples[2 * i] = ToShort(left[i]);
            _samples[2 * i + 1] = ToShort(right[i]);
        }
        Description = $"WAV '{Path.GetFileName(path)}' ({info.SampleRate} Hz, {info.Bits}-bit {(info.IsFloat ? "float" : "PCM")}, " +
                      $"{info.Channels} ch, {left.Length / (double)TargetRate:0.0} s{(loop ? ", looped" : "")})";
    }

    public string Description { get; }

    /// <summary>True once a non-looping file has been played completely.</summary>
    public bool Finished { get; private set; }

    public void Read(Span<short> interleaved)
    {
        int written = 0;
        while (written < interleaved.Length)
        {
            if (_position >= _samples.Length)
            {
                if (!_loop || _samples.Length == 0)
                {
                    Finished = true;
                    interleaved[written..].Clear();
                    return;
                }
                _position = 0;
            }
            int n = (int)Math.Min(interleaved.Length - written, _samples.Length - _position);
            _samples.AsSpan((int)_position, n).CopyTo(interleaved[written..]);
            _position += n;
            written += n;
        }
    }

    private readonly record struct WavInfo(int SampleRate, int Channels, int Bits, bool IsFloat);

    private static WavInfo Decode(byte[] data, out float[] left, out float[] right)
    {
        if (data.Length < 12 || Encoding.ASCII.GetString(data, 0, 4) != "RIFF" || Encoding.ASCII.GetString(data, 8, 4) != "WAVE")
            throw new InvalidDataException("Not a RIFF/WAVE file");

        WavInfo? info = null;
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string id = Encoding.ASCII.GetString(data, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            int body = pos + 8;
            if (size < 0 || body + size > data.Length)
                size = data.Length - body; // tolerate truncated files

            if (id == "fmt ")
            {
                var f = data.AsSpan(body);
                int format = BinaryPrimitives.ReadUInt16LittleEndian(f);
                int channels = BinaryPrimitives.ReadUInt16LittleEndian(f[2..]);
                int rate = BinaryPrimitives.ReadInt32LittleEndian(f[4..]);
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(f[14..]);
                if (format == 0xFFFE && size >= 26)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(f[24..]); // WAVE_FORMAT_EXTENSIBLE sub-format
                if (format is not (1 or 3))
                    throw new NotSupportedException($"Unsupported WAV format tag {format} (only PCM and IEEE float)");
                info = new WavInfo(rate, channels, bits, format == 3);
            }
            else if (id == "data")
            {
                if (info is not { } fi)
                    throw new InvalidDataException("WAV 'data' chunk before 'fmt '");
                DecodeSamples(data.AsSpan(body, size), fi, out left, out right);
                return fi;
            }
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException("WAV file has no 'data' chunk");
    }

    private static void DecodeSamples(ReadOnlySpan<byte> d, WavInfo fi, out float[] left, out float[] right)
    {
        int bytesPerSample = fi.Bits / 8;
        if (bytesPerSample is < 1 or > 4 || fi.Channels < 1)
            throw new NotSupportedException($"Unsupported WAV sample size {fi.Bits} bits / {fi.Channels} channels");
        int frameBytes = bytesPerSample * fi.Channels;
        int frames = d.Length / frameBytes;
        left = new float[frames];
        right = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            var frame = d.Slice(i * frameBytes, frameBytes);
            float l = ReadSample(frame, bytesPerSample, fi.IsFloat);
            float r = fi.Channels > 1 ? ReadSample(frame[bytesPerSample..], bytesPerSample, fi.IsFloat) : l;
            left[i] = l;
            right[i] = r;
        }
    }

    private static float ReadSample(ReadOnlySpan<byte> s, int bytes, bool isFloat) => (bytes, isFloat) switch
    {
        (4, true) => BinaryPrimitives.ReadSingleLittleEndian(s),
        (1, false) => (s[0] - 128) / 128f,
        (2, false) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
        (3, false) => ((s[0] << 8 | s[1] << 16 | s[2] << 24) >> 8) / 8388608f,
        (4, false) => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
        _ => throw new NotSupportedException($"Unsupported sample format ({bytes * 8}-bit, float={isFloat})"),
    };

    private static float[] Resample(float[] input, int sourceRate)
    {
        if (input.Length == 0)
            return input;
        double ratio = (double)sourceRate / TargetRate;
        int outLength = (int)(input.Length / ratio);
        var output = new float[outLength];
        for (int i = 0; i < outLength; i++)
        {
            double src = i * ratio;
            int i0 = (int)src;
            int i1 = Math.Min(i0 + 1, input.Length - 1);
            double frac = src - i0;
            output[i] = (float)(input[i0] * (1 - frac) + input[i1] * frac);
        }
        return output;
    }

    private static short ToShort(float v) => (short)Math.Clamp(Math.Round(v * 32767f), short.MinValue, short.MaxValue);
}
