#nullable enable

namespace HPD.Audio.Primitives;

/// <summary>What an audio holds, which an encoder that has modes is set up for.</summary>
public enum AudioContent
{
    /// <summary>Somebody speaking.</summary>
    Speech,

    /// <summary>Music, or any sound that is not one voice, such as the sound of a shared screen. It is never sent with discontinuous transmission.</summary>
    Music
}

/// <summary>
/// How one audio is encoded. It is said for each audio of a call, and reaches the encoder through
/// <c>IAudioCodecFactory.TryCreateEncoder</c>. A codec with a fixed rate, such as G.711, ignores it.
/// </summary>
public sealed record AudioEncodingOptions
{
    /// <summary>Gets what the audio holds. <see cref="AudioContent.Speech"/> by default.</summary>
    public AudioContent Content { get; init; }

    /// <summary>
    /// Gets the encoder's bit rate in bits per second, from 6000 to 510000, or null for the codec's own for the
    /// <see cref="Content"/>: Opus uses 32000 for speech and 96000 for music.
    /// </summary>
    public int? Bitrate { get; init; }

    /// <summary>Checks the values.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        if (!Enum.IsDefined(Content))
        {
            throw new ArgumentOutOfRangeException(nameof(Content), Content, "The audio content is not defined.");
        }

        if (Bitrate is < 6000 or > 510_000)
        {
            throw new ArgumentOutOfRangeException(nameof(Bitrate), Bitrate, "The bit rate must be from 6000 to 510000 bits per second.");
        }
    }
}
