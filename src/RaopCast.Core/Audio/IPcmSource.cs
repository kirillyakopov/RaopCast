namespace RaopCast.Core.Audio;

/// <summary>
/// Pull-based audio source producing 44.1 kHz, 16-bit, stereo interleaved samples.
/// Read is called from the real-time sender thread and must not block for long:
/// if no audio is available it must fill the buffer with silence.
/// </summary>
public interface IPcmSource
{
    /// <summary>Fills the whole buffer (frames * 2 interleaved samples).</summary>
    void Read(Span<short> interleaved);

    /// <summary>Short description for logs.</summary>
    string Description { get; }
}
