using System.Buffers.Binary;
using RaopCast.Core.Discovery;

namespace RaopCast.Core.Raop;

/// <summary>
/// Encodes 16-bit stereo frames into RAOP payloads. Only lossless, uncompressed forms are used:
/// big-endian linear PCM ("L16") or ALAC frames with the "uncompressed" escape flag set,
/// so no external codec library is needed.
/// </summary>
public static class RaopAudioEncoder
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int FramesPerPacket = 352;

    /// <summary>Upper bound of the payload size for one packet.</summary>
    public const int MaxPayloadBytes = FramesPerPacket * Channels * 2 + 16;

    public static string SdpMedia(RaopCodec codec) => codec switch
    {
        RaopCodec.Pcm => $"a=rtpmap:96 L16/{SampleRate}/{Channels}\r\n",
        RaopCodec.Alac => "a=rtpmap:96 AppleLossless\r\n" +
                          $"a=fmtp:96 {FramesPerPacket} 0 {BitsPerSample} 40 10 14 {Channels} 255 0 0 {SampleRate}\r\n",
        _ => throw new NotSupportedException($"Codec {codec} is not supported"),
    };

    public static int Encode(RaopCodec codec, ReadOnlySpan<short> interleaved, Span<byte> destination) => codec switch
    {
        RaopCodec.Pcm => EncodePcm(interleaved, destination),
        RaopCodec.Alac => EncodeAlacUncompressed(interleaved, destination),
        _ => throw new NotSupportedException($"Codec {codec} is not supported"),
    };

    /// <summary>Linear PCM in network byte order.</summary>
    public static int EncodePcm(ReadOnlySpan<short> interleaved, Span<byte> destination)
    {
        for (int i = 0; i < interleaved.Length; i++)
            BinaryPrimitives.WriteInt16BigEndian(destination[(i * 2)..], interleaved[i]);
        return interleaved.Length * 2;
    }

    /// <summary>
    /// One ALAC channel-pair element marked as uncompressed (escape flag), followed by ID_END.
    /// Layout: tag(3)=CPE, instance(4), unused(12), partial(1), shift(2), escape(1),
    /// [sample count(32) if partial], then L/R 16-bit samples, then END tag(3).
    /// </summary>
    public static int EncodeAlacUncompressed(ReadOnlySpan<short> interleaved, Span<byte> destination)
    {
        int frames = interleaved.Length / Channels;
        bool partial = frames != FramesPerPacket;
        int totalBits = 23 + (partial ? 32 : 0) + frames * Channels * 16 + 3;
        int bytes = (totalBits + 7) / 8;
        destination[..bytes].Clear();

        var writer = new BitWriter(destination);
        writer.Write(1, 3);   // ID_CPE: channel pair element
        writer.Write(0, 4);   // element instance tag
        writer.Write(0, 12);  // unused, must be zero
        writer.Write(partial ? 1u : 0u, 1);
        writer.Write(0, 2);   // bytes shifted
        writer.Write(1, 1);   // escape flag: uncompressed samples follow
        if (partial)
            writer.Write((uint)frames, 32);
        foreach (short s in interleaved)
            writer.Write((ushort)s, 16);
        writer.Write(7, 3);   // ID_END
        return bytes;
    }

    private ref struct BitWriter(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;
        private int _bitPos;

        public void Write(uint value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0)
                    _buffer[_bitPos >> 3] |= (byte)(0x80 >> (_bitPos & 7));
                _bitPos++;
            }
        }
    }
}
