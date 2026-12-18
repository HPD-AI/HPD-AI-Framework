using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HPD.Agent.Voice.Pipeline;
using HPD.Audio.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Agent.Voice.Pipeline.Recording;

/// <summary>
/// Keeps the audio of each spoken reply on a call (<see cref="VoiceRecordingSettings.ReplyAudio"/>): the frames played for
/// a message are copied as they go to the call, cut to what played when the playback ends (so a reply cut by barge-in
/// keeps the part the caller heard, matching its heard text), stored as a WAV file in the session's content store, and
/// announced on the conversation thread with a durable <see cref="SpeechOutputArtifactCapturedEvent"/>.
/// </summary>
/// <remarks>
/// Each message is written when its playback ends, in the background; <see cref="DrainAsync"/> waits for the writes at the
/// end of the call. The audio is the format synthesis or the realtime model produced it in (PCM16, mono or stereo, the
/// first frame's rate); frames in another format are left out. Announcements (approval prompts) are not messages and are
/// not kept. A message that played nothing is not kept.
/// </remarks>
internal sealed class ReplyAudioRecorder
{
    private readonly IContentStore _store;
    private readonly string _sessionId;
    private readonly string _threadId;
    private readonly string _callId;
    private readonly IVoiceEventSink _events;
    private readonly ILogger _logger;
    private readonly List<Task> _writes = [];

    public ReplyAudioRecorder(
        IContentStore store,
        string sessionId,
        string threadId,
        string callId,
        IVoiceEventSink events,
        ILogger? logger = null)
    {
        _store = store;
        _sessionId = sessionId;
        _threadId = threadId;
        _callId = callId;
        _events = events;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Starts keeping the audio of message <paramref name="messageId"/>.</summary>
    public Capture Begin(string messageId) => new(this, messageId);

    /// <summary>Waits for the replies written so far, up to <paramref name="limit"/>.</summary>
    public async Task DrainAsync(TimeSpan limit)
    {
        Task[] writes;
        lock (_writes)
            writes = [.. _writes];
        try
        {
            await Task.WhenAll(writes).WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Call {CallId}: reply audio was not stored within {Limit}.", _callId, limit);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Call {CallId}: storing reply audio failed.", _callId);
        }
    }

    private void Store(string messageId, AudioFormat format, byte[] pcm, int length)
    {
        var task = StoreAsync(messageId, format, pcm, length);
        lock (_writes)
            _writes.Add(task);
    }

    private async Task StoreAsync(string messageId, AudioFormat format, byte[] pcm, int length)
    {
        try
        {
            var wav = Wav(pcm.AsSpan(0, length), format.SampleRate, format.ChannelCount);
            var info = await _store.WriteBytesAsync(
                    ContentScope.Create(_sessionId),
                    wav,
                    new ContentMetadata
                    {
                        ContentType = "audio/wav",
                        Name = $"reply-{messageId}.wav",
                        Origin = ContentSource.Agent,
                        Tags = new Dictionary<string, string>
                        {
                            ["kind"] = "artifact",
                            ["artifact-kind"] = "reply-audio",
                            ["message-id"] = messageId,
                            ["call-id"] = _callId,
                            ["thread-id"] = _threadId
                        }
                    },
                    new ContentWriteOptions { Mode = ContentWriteMode.Create },
                    CancellationToken.None)
                .ConfigureAwait(false);
            var duration = TimeSpan.FromSeconds((double)length / (2 * format.ChannelCount * format.SampleRate));
            await _events.PublishAsync(
                    new SpeechOutputArtifactCapturedEvent(messageId, _callId, info.Address.ContentId, info.ContentType, duration),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Call {CallId}: storing the audio of message {MessageId} failed.", _callId, messageId);
        }
    }

    /// <summary>PCM16 at <paramref name="sampleRate"/> with <paramref name="channels"/> channels as a WAV file.</summary>
    internal static byte[] Wav(ReadOnlySpan<byte> pcm, int sampleRate, int channels)
    {
        const int header = 44;
        var wav = new byte[header + pcm.Length];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + pcm.Length);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], pcm.Length);
        pcm.CopyTo(span[header..]);
        return wav;
    }

    /// <summary>One message's audio as it is played.</summary>
    internal sealed class Capture(ReplyAudioRecorder owner, string messageId)
    {
        private readonly MemoryStream _pcm = new();
        private AudioFormat? _format;
        private int _done;

        /// <summary>The frames, unchanged, each copied as it passes.</summary>
        public async IAsyncEnumerable<AudioFrame> Wrap(
            IAsyncEnumerable<AudioFrame> frames,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var frame in frames.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                Keep(frame);
                yield return frame;
            }
        }

        private void Keep(in AudioFrame frame)
        {
            var format = frame.Format;
            if (format.SampleFormat != AudioSampleFormat.Pcm16 || frame.SamplesPerChannel <= 0)
                return;
            lock (_pcm)
            {
                if (_done != 0)
                    return;
                _format ??= format;
                if (_format.Value.SampleRate != format.SampleRate || _format.Value.ChannelCount != format.ChannelCount)
                    return;
                var length = Math.Min(frame.Data.Length, frame.SamplesPerChannel * format.ChannelCount * 2);
                _pcm.Write(frame.Data.Span[..length]);
            }
        }

        /// <summary>Ends the capture: keeps the first <paramref name="played"/> of the audio, when anything played.</summary>
        public void Finish(TimeSpan played)
        {
            byte[] buffer;
            int length;
            AudioFormat format;
            lock (_pcm)
            {
                if (Interlocked.Exchange(ref _done, 1) != 0 || _format is null)
                    return;
                format = _format.Value;
                var bytesPerSample = format.ChannelCount * 2;
                var heard = (long)(played.TotalSeconds * format.SampleRate) * bytesPerSample;
                length = (int)Math.Min(_pcm.Length, heard);
                length -= length % bytesPerSample;
                buffer = _pcm.GetBuffer();
            }
            if (length <= 0)
                return;
            owner.Store(messageId, format, buffer, length);
        }
    }
}
