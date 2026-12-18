using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Recording;

/// <summary>
/// Records a call's audio (<see cref="VoiceRecordingSettings.CallAudio"/>) as two tracks on one timeline: the caller (from
/// the inbound pump) and the agent (each frame as the call reads it to play). Each track streams to a temporary file as
/// the call goes, so a long call holds no audio in memory; <see cref="FinishAsync"/> interleaves them into one stereo WAV
/// (left: caller, right: agent), 16 kHz PCM16, for the content store.
/// </summary>
/// <remarks>
/// <para>
/// Both tracks are placed by the recorder's clock: a frame goes after the track's last one, and when the track has
/// fallen more than <see cref="Slack"/> behind the clock (the caller was not sending, nothing was playing) silence fills
/// the gap first. The caller's frames are placed where they end when they arrive; the agent's where they start when the
/// call reads them, which is about 100 ms before the caller hears them, and audio a barge-in clears from the call's
/// queue (at most that lead) may be in the recording without having been heard.
/// </para>
/// <para>
/// While the call is bridged (<see cref="ICallControl.BridgeAsync"/>) nothing is recorded: the bridge takes the caller's
/// audio, and the other party did not agree to a recording. The gap is silence.
/// </para>
/// </remarks>
internal sealed class CallRecorder : IAsyncDisposable
{
    /// <summary>The recording's rate.</summary>
    public const int SampleRate = 16_000;

    /// <summary>How far a track may fall behind the clock before silence is put in: absorbs network and pacing jitter.</summary>
    internal static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(60);

    private static readonly long SlackSamples = (long)(Slack.TotalSeconds * SampleRate);

    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly long _start;
    private readonly Track _caller;
    private readonly Track _agent;
    private readonly object _agentGate = new();
    private AudioResampler? _agentResampler;
    private byte[] _agentMix = [];
    private int _finished;

    /// <param name="callId">The call, for the temporary files' names and logs.</param>
    /// <param name="time">The recording's clock.</param>
    /// <param name="logger">Logs a failure to write.</param>
    /// <param name="directory">Where the temporary files go; the system's temporary folder by default.</param>
    public CallRecorder(string callId, TimeProvider? time = null, ILogger? logger = null, string? directory = null)
    {
        CallId = callId;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _start = _time.GetTimestamp();
        directory ??= Path.GetTempPath();
        var stem = Path.Combine(directory, $"hpd-call-{Sanitize(callId)}-{Guid.NewGuid():N}");
        _caller = new Track(stem + "-caller.pcm");
        _agent = new Track(stem + "-agent.pcm");
    }

    /// <summary>The call recorded.</summary>
    public string CallId { get; }

    /// <summary>Records the caller's audio from <paramref name="frames"/> (the pump's 16 kHz mono frames) until they end.</summary>
    public async Task RecordCallerAsync(Pipe.ChannelReader<InboundAudioFrame> frames, CancellationToken cancellationToken)
    {
        try
        {
            while (await frames.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (frames.TryRead(out var frame))
                {
                    if (frame.Format.SampleRate != SampleRate || frame.Format.ChannelCount != 1)
                        continue;
                    // The frame ends now: it goes where it started.
                    var at = Now() - frame.SamplesPerChannel;
                    _caller.Write(at, frame.Pcm.Span);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _logger.LogWarning(exception, "Call {CallId}: recording the caller's audio failed.", CallId);
        }
    }

    /// <summary>Records one frame of the agent's audio as the call reads it to play: PCM16, mono or stereo, 8 to 48 kHz.</summary>
    public void RecordAgent(AudioFrame frame)
    {
        var format = frame.Format;
        if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.ChannelCount is not (1 or 2) ||
            !AudioResampler.IsSupported(format.SampleRate, SampleRate, 1) || frame.SamplesPerChannel <= 0)
            return;
        var samples = frame.SamplesPerChannel;
        var length = samples * format.ChannelCount * 2;
        if (frame.Data.Length < length)
            return;
        lock (_agentGate)
        {
            if (Volatile.Read(ref _finished) != 0)
                return;
            ReadOnlySpan<byte> mono = frame.Data.Span[..length];
            if (format.ChannelCount == 2)
            {
                if (_agentMix.Length < samples * 2)
                    _agentMix = new byte[samples * 2];
                AudioChannelMixer.Mix(mono, 2, _agentMix, 1, samples);
                mono = _agentMix.AsSpan(0, samples * 2);
            }
            if (_agentResampler is null || _agentResampler.InputSampleRate != format.SampleRate)
                _agentResampler = new AudioResampler(format.SampleRate, SampleRate, 1);
            var buffer = new byte[_agentResampler.GetMaxOutputLength(samples) * 2];
            var written = _agentResampler.Process(mono, buffer);
            if (written == 0)
                return;
            try
            {
                _agent.Write(Now(), buffer.AsSpan(0, written));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                _logger.LogWarning(exception, "Call {CallId}: recording the agent's audio failed.", CallId);
            }
        }
    }

    /// <summary>
    /// Ends the recording and returns it as a stereo WAV stream (caller left, agent right) with its length, or null when
    /// nothing was recorded. The stream deletes its file when disposed.
    /// </summary>
    public async Task<(Stream Wav, TimeSpan Duration)?> FinishAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
            return null;
        lock (_agentGate)
        {
            _caller.Flush();
            _agent.Flush();
        }
        var samples = Math.Max(_caller.Samples, _agent.Samples);
        if (samples == 0)
            return null;

        var path = _caller.Path[..^"-caller.pcm".Length] + ".wav";
        var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        try
        {
            var header = new byte[44];
            WriteHeader(header, samples);
            await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await using var caller = _caller.OpenRead();
            await using var agent = _agent.OpenRead();
            const int Block = 4096;
            var left = new byte[Block * 2];
            var right = new byte[Block * 2];
            var frames = new byte[Block * 4];
            for (long done = 0; done < samples; done += Block)
            {
                var count = (int)Math.Min(Block, samples - done);
                await ReadOrSilenceAsync(caller, left.AsMemory(0, count * 2), cancellationToken).ConfigureAwait(false);
                await ReadOrSilenceAsync(agent, right.AsMemory(0, count * 2), cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < count; i++)
                {
                    frames[i * 4] = left[i * 2];
                    frames[i * 4 + 1] = left[i * 2 + 1];
                    frames[i * 4 + 2] = right[i * 2];
                    frames[i * 4 + 3] = right[i * 2 + 1];
                }
                await output.WriteAsync(frames.AsMemory(0, count * 4), cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Position = 0;
            return (output, TimeSpan.FromSeconds((double)samples / SampleRate));
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _finished, 1);
        await _caller.DisposeAsync().ConfigureAwait(false);
        await _agent.DisposeAsync().ConfigureAwait(false);
    }

    // The clock, in samples since the recording started.
    private long Now() => (long)(_time.GetElapsedTime(_start).TotalSeconds * SampleRate);

    private static async Task ReadOrSilenceAsync(Stream source, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await source.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
                break;
            read += count;
        }
        buffer.Span[read..].Clear();
    }

    private static void WriteHeader(Span<byte> span, long samples)
    {
        const int Channels = 2;
        var dataBytes = checked((int)(samples * Channels * 2));
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + dataBytes);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], SampleRate * Channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], Channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataBytes);
    }

    private static string Sanitize(string id) =>
        new([.. id.Select(static c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').Take(64)]);

    /// <summary>One track: mono PCM16 samples in a temporary file, written in order with silence for gaps.</summary>
    private sealed class Track(string path) : IAsyncDisposable
    {
        private static readonly byte[] Silence = new byte[3200];
        private readonly object _gate = new();
        private FileStream? _file;
        private long _samples;

        public string Path { get; } = path;

        public long Samples
        {
            get
            {
                lock (_gate)
                    return _samples;
            }
        }

        /// <summary>Writes <paramref name="pcm"/> after the track's end, or at <paramref name="at"/> when the track is well behind it.</summary>
        public void Write(long at, ReadOnlySpan<byte> pcm)
        {
            lock (_gate)
            {
                _file ??= new FileStream(Path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
                if (at - _samples > SlackSamples)
                {
                    var gap = (at - _samples) * 2;
                    while (gap > 0)
                    {
                        var count = (int)Math.Min(gap, Silence.Length);
                        _file.Write(Silence, 0, count);
                        gap -= count;
                    }
                    _samples = at;
                }
                _file.Write(pcm);
                _samples += pcm.Length / 2;
            }
        }

        public void Flush()
        {
            lock (_gate)
                _file?.Flush();
        }

        public Stream OpenRead() =>
            File.Exists(Path)
                ? new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16)
                : Stream.Null;

        public async ValueTask DisposeAsync()
        {
            FileStream? file;
            lock (_gate)
            {
                file = _file;
                _file = null;
            }
            if (file is not null)
                await file.DisposeAsync().ConfigureAwait(false);
            try
            {
                File.Delete(Path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
