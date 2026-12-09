#pragma warning disable MEAI001 // Microsoft.Extensions.AI text-to-speech contracts are experimental.
using System.Buffers.Binary;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>A reply's whole audio for read-aloud: its bytes, their media type, and how long they play when known.</summary>
internal sealed record ReadAloudAudio(byte[] Data, string MediaType, TimeSpan? Duration);

/// <summary>
/// Synthesizes a whole reply for read-aloud outside calls with the call's synthesis code: the reply is cut by the
/// <see cref="SpeechChunker"/> (markdown stripped as on a call) and spoken by the <see cref="TextToSpeechSynthesizer"/>,
/// whose PCM is written as one WAV file. A configured output format a call cannot play (MP3, Opus, AAC, FLAC) is asked of
/// the provider whole instead, and its bytes are kept as they come.
/// </summary>
internal static class ReadAloudSynthesis
{
    public static async Task<ReadAloudAudio?> SynthesizeAsync(
        ITextToSpeechClient client,
        TextToSpeechClientConfig? config,
        VoiceOutputConfig output,
        string messageId,
        string text,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var chunker = new SpeechChunker(output);
        IReadOnlyList<SpeechChunk> chunks = [.. chunker.Append(text), .. chunker.Complete()];
        if (chunks.Count == 0)
            return null;

        TextToSpeechSynthesizer synthesizer;
        try
        {
            synthesizer = TextToSpeechSynthesizer.Create(client, config, output, "read-aloud:" + messageId, logger);
        }
        catch (SpeechAudioFormatException)
        {
            return await WholeAsync(client, config, string.Join(' ', chunks.Select(static chunk => chunk.Text)), cancellationToken)
                .ConfigureAwait(false);
        }

        await using (synthesizer.ConfigureAwait(false))
        {
            using var pcm = new MemoryStream();
            var samples = 0L;
            await foreach (var audio in synthesizer.SynthesizeAsync(messageId, chunks.ToAsyncEnumerable(), cancellationToken)
                               .ConfigureAwait(false))
            {
                if (audio.Frame.SamplesPerChannel == 0)
                    continue;
                pcm.Write(audio.Frame.Data.Span);
                samples += audio.Frame.SamplesPerChannel;
            }
            if (samples == 0)
                return null;
            var rate = synthesizer.SampleRate;
            return new ReadAloudAudio(Wav(pcm.GetBuffer().AsSpan(0, (int)pcm.Length), rate), "audio/wav",
                TimeSpan.FromSeconds((double)samples / rate));
        }
    }

    // The provider's own format, whole: what a call cannot play can still be played by a client.
    private static async Task<ReadAloudAudio?> WholeAsync(
        ITextToSpeechClient client,
        TextToSpeechClientConfig? config,
        string text,
        CancellationToken cancellationToken)
    {
        var response = await client.GetAudioAsync(text, new TextToSpeechOptions
        {
            ModelId = config?.ModelName,
            VoiceId = config?.VoiceId,
            Language = config?.Language,
            AudioFormat = config?.AudioFormat,
            Speed = config?.Speed,
            Pitch = config?.Pitch,
            Volume = config?.Volume
        }, cancellationToken).ConfigureAwait(false);
        var parts = response.Contents.OfType<DataContent>().Where(static data => !data.Data.IsEmpty).ToArray();
        if (parts.Length == 0)
            return null;
        var bytes = parts.SelectMany(static data => data.Data.ToArray()).ToArray();
        var mediaType = parts[0].MediaType ?? MediaTypeOf(config?.AudioFormat) ?? "application/octet-stream";
        return new ReadAloudAudio(bytes, mediaType, null);
    }

    private static string? MediaTypeOf(string? format) => format?.ToLowerInvariant() switch
    {
        null => null,
        var value when value.StartsWith("mp3", StringComparison.Ordinal) => "audio/mpeg",
        var value when value.StartsWith("opus", StringComparison.Ordinal) => "audio/opus",
        var value when value.StartsWith("aac", StringComparison.Ordinal) => "audio/aac",
        var value when value.StartsWith("flac", StringComparison.Ordinal) => "audio/flac",
        var value when value.StartsWith("audio/", StringComparison.Ordinal) => value,
        _ => null
    };

    /// <summary>PCM16 mono at <paramref name="sampleRate"/> as a WAV file.</summary>
    internal static byte[] Wav(ReadOnlySpan<byte> pcm, int sampleRate)
    {
        const int header = 44;
        var wav = new byte[header + pcm.Length];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + pcm.Length);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], pcm.Length);
        pcm.CopyTo(span[header..]);
        return wav;
    }
}
