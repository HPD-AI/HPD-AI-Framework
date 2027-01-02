#nullable enable

using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Calls.Rtp;
using HPD.Media.Sctp;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.WebRTC;

/// <summary>
/// What a call with video tells its peer over the control channel: what it wants of each picture it receives, and whether each picture
/// it sends is over. It belongs to the call. Each connection's <see cref="VideoControlChannel"/> says all of it as it opens, and
/// then each change.
/// </summary>
internal sealed class VideoControlState
{
    private readonly Lock gate = new();
    private readonly VideoReceiveWanted?[] wanted = new VideoReceiveWanted?[2];

    // Of each picture this side sends: the number of its last change, 0 before the first, and whether it is over.
    private readonly (long Number, bool Ended)[] pictures = new (long, bool)[2];
    private VideoControlChannel[] channels = [];

    /// <summary>Takes what this side wants of a video now, to be told the peer. It does not block.</summary>
    public void Want(RtpVideoRole role, VideoReceiveWanted value)
    {
        lock (gate)
        {
            wanted[(int)role] = value;
        }

        foreach (VideoControlChannel channel in Volatile.Read(ref channels))
        {
            channel.WantChanged(role);
        }
    }

    /// <summary>Takes that a picture this side sends ended, or began anew, to be told the peer. It does not block.</summary>
    public void PictureEnded(RtpVideoRole role, bool ended)
    {
        lock (gate)
        {
            pictures[(int)role] = (pictures[(int)role].Number + 1, ended);
        }

        foreach (VideoControlChannel channel in Volatile.Read(ref channels))
        {
            channel.PictureChanged(role);
        }
    }

    public VideoReceiveWanted? Wanted(int role)
    {
        lock (gate)
        {
            return wanted[role];
        }
    }

    public (long Number, bool Ended) Picture(int role)
    {
        lock (gate)
        {
            return pictures[role];
        }
    }

    /// <summary>Tells a channel of every change from now on.</summary>
    public void Add(VideoControlChannel channel)
    {
        lock (gate)
        {
            Volatile.Write(ref channels, [.. channels, channel]);
        }
    }

    public void Remove(VideoControlChannel channel)
    {
        lock (gate)
        {
            Volatile.Write(ref channels, [.. channels.Where(other => !ReferenceEquals(other, channel))]);
        }
    }
}

/// <summary>
/// The control channel of a call with video (design V-S6 section 7.1): the data channel <c>hpd</c>, negotiated with stream
/// id 100, which both sides open. One message goes in both directions, what the sender of a picture is asked for: by
/// this side from <see cref="VideoControlState.Want"/>, and by the peer to <c>apply</c>. Another goes from this side only, that a picture it
/// sends has ended or begun anew (<see cref="VideoControlState.PictureEnded"/>); it is numbered, so that an older one that comes late changes
/// nothing. Each message is the whole of what it says of its source, so only the newest is sent. A peer without the channel is
/// asked nothing, asks nothing and is told nothing. Each connection of a call has one of its own.
/// </summary>
internal sealed class VideoControlChannel
{
    /// <summary>The channel's stream id: above the numbers browsers give out, and below the streams every peer starts with.</summary>
    public const ushort ChannelId = 100;

    public const string ChannelLabel = "hpd";

    /// <summary>The largest message that is read; a larger one is ignored.</summary>
    public const int MaxMessageBytes = 1024;

    /// <summary>More messages than this within a second close the channel.</summary>
    public const int MaxMessagesPerSecond = 20;

    // Between two sends of this side, which keeps it far under the limit of the peer however often the application changes:
    // at least this, and for more than two messages at once this much for each.
    private static readonly TimeSpan SendSpacing = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MessageSpacing = TimeSpan.FromMilliseconds(75);

    private static readonly string[] Sources = ["camera", "screen"];

    private readonly Action<RtpVideoRole, VideoReceiveRequest> apply;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly string callId;

    private readonly VideoControlState state;
    private readonly Lock gate = new();
    private readonly bool[] unsent = new bool[2];
    private readonly bool[] pictureUnsent = new bool[2];
    private readonly Channel<bool> changed = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    // When the last messages arrived, oldest at the next place to write.
    private readonly long[] arrivals = new long[MaxMessagesPerSecond];
    private int arrivalCount;
    private bool ignoredLogged;

    public VideoControlChannel(VideoControlState state, Action<RtpVideoRole, VideoReceiveRequest> apply, TimeProvider time, ILogger logger, string callId)
    {
        this.state = state;
        this.apply = apply;
        this.time = time;
        this.logger = logger;
        this.callId = callId;
    }

    /// <summary>What this side wants of a video changed (<see cref="VideoControlState"/>).</summary>
    public void WantChanged(RtpVideoRole role) => Changed(unsent, role);

    /// <summary>A picture this side sends ended or began anew.</summary>
    public void PictureChanged(RtpVideoRole role) => Changed(pictureUnsent, role);

    private void Changed(bool[] flags, RtpVideoRole role)
    {
        lock (gate)
        {
            flags[(int)role] = true;
        }

        changed.Writer.TryWrite(true);
    }

    /// <summary>
    /// Opens the channel and serves it until it closes or the token is cancelled. The task stays waiting while the peer
    /// connection has no data channel section.
    /// </summary>
    public async Task RunAsync(WebRtcPeerConnection connection, CancellationToken cancellationToken)
    {
        state.Add(this);
        try
        {
            DataChannel channel = await connection.OpenDataChannelAsync(
                new DataChannelOptions { Id = ChannelId, Label = ChannelLabel }, cancellationToken).ConfigureAwait(false);
            using var closed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task sending = SendAsync(channel, closed.Token);
            try
            {
                await ReceiveAsync(channel, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await closed.CancelAsync().ConfigureAwait(false);
                await sending.ConfigureAwait(false);
            }

            // The channel is gone while the call goes on: nothing could take back a pause, so the peer's wishes end with it.
            if (!cancellationToken.IsCancellationRequested)
            {
                apply(RtpVideoRole.Camera, VideoReceiveRequest.Full);
                apply(RtpVideoRole.Screen, VideoReceiveRequest.Full);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is SctpAssociationException or ObjectDisposedException)
        {
            // The association ended, or could not be set up: the call goes on without the channel.
        }
        finally
        {
            state.Remove(this);
        }
    }

    private async Task ReceiveAsync(DataChannel channel, CancellationToken cancellationToken)
    {
        await foreach (DataChannelMessage message in channel.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!TakeArrival())
            {
                WebRtcLog.VideoControlFlooded(logger, callId, MaxMessagesPerSecond);
                _ = channel.DisposeAsync();
                return;
            }

            if (message.Data.Length <= MaxMessageBytes &&
                TryRead(message.Data.Span, out RtpVideoRole role, out VideoReceiveRequest? request, out bool ignored))
            {
                if (ignored && !ignoredLogged)
                {
                    ignoredLogged = true;
                    WebRtcLog.VideoRequestValueIgnored(logger, callId);
                }

                apply(role, request);
            }
        }
    }

    // False for the message that is one too many within a second.
    private bool TakeArrival()
    {
        long now = time.GetTimestamp();
        int at = arrivalCount % arrivals.Length;
        if (arrivalCount >= arrivals.Length && time.GetElapsedTime(arrivals[at], now) < TimeSpan.FromSeconds(1))
        {
            return false;
        }

        arrivals[at] = now;
        arrivalCount = arrivalCount == int.MaxValue ? arrivals.Length : arrivalCount + 1;
        return true;
    }

    private async Task SendAsync(DataChannel channel, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        try
        {
            // First of all, what is wanted as the channel opens, whatever was signalled before.
            lock (gate)
            {
                for (int i = 0; i < Sources.Length; i++)
                {
                    unsent[i] = state.Wanted(i) is not null;
                    pictureUnsent[i] = state.Picture(i).Number != 0;
                }
            }

            while (true)
            {
                int sent = 0;
                for (int i = 0; i < Sources.Length; i++)
                {
                    (long Number, bool Ended) picture;
                    lock (gate)
                    {
                        if (!pictureUnsent[i])
                        {
                            continue;
                        }

                        pictureUnsent[i] = false;
                        picture = state.Picture(i);
                    }

                    buffer.ResetWrittenCount();
                    WritePicture(buffer, Sources[i], picture.Number, picture.Ended);
                    await channel.SendAsync(buffer.WrittenMemory, DataChannelMessageKind.Text, cancellationToken).ConfigureAwait(false);
                    sent++;
                }

                for (int i = 0; i < Sources.Length; i++)
                {
                    VideoReceiveWanted value;
                    lock (gate)
                    {
                        if (!unsent[i])
                        {
                            continue;
                        }

                        unsent[i] = false;
                        value = state.Wanted(i)!.Value;
                    }

                    buffer.ResetWrittenCount();
                    Write(buffer, Sources[i], value);
                    await channel.SendAsync(buffer.WrittenMemory, DataChannelMessageKind.Text, cancellationToken).ConfigureAwait(false);
                    sent++;
                }

                if (sent > 0)
                {
                    TimeSpan spacing = sent * MessageSpacing;
                    await Task.Delay(spacing > SendSpacing ? spacing : SendSpacing, time, cancellationToken).ConfigureAwait(false);
                }

                await changed.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or SctpAssociationException)
        {
            // The channel closed under the send.
        }
    }

    internal static void WritePicture(IBufferWriter<byte> destination, string source, long number, bool ended)
    {
        using var json = new Utf8JsonWriter(destination);
        json.WriteStartObject();
        json.WriteString("type"u8, "video-picture"u8);
        json.WriteString("source"u8, source);
        json.WriteNumber("number"u8, number);
        json.WriteBoolean("ended"u8, ended);
        json.WriteEndObject();
    }

    internal static void Write(IBufferWriter<byte> destination, string source, VideoReceiveWanted value)
    {
        using var json = new Utf8JsonWriter(destination);
        VideoReceiveRequest request = value.Request;
        json.WriteStartObject();
        json.WriteString("type"u8, "video-request"u8);
        json.WriteString("source"u8, source);
        if (request.MaxWidth is { } width)
        {
            json.WriteNumber("maxWidth"u8, width);
        }

        if (request.MaxHeight is { } height)
        {
            json.WriteNumber("maxHeight"u8, height);
        }

        if (request.MaxFrameRate is { } rate)
        {
            json.WriteNumber("maxFrameRate"u8, rate);
        }

        json.WriteBoolean("paused"u8, value.IsPaused);
        json.WriteEndObject();
    }

    /// <summary>
    /// Reads a message: false when it is not a video request for a source. Unknown members are passed over;
    /// <paramref name="ignored"/> says that a known one had a value outside its bounds, which counts as not set.
    /// </summary>
    internal static bool TryRead(
        ReadOnlySpan<byte> message,
        out RtpVideoRole role,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VideoReceiveRequest? request,
        out bool ignored)
    {
        role = default;
        request = null;
        ignored = false;
        bool isRequest = false;
        RtpVideoRole? source = null;
        int? width = null;
        int? height = null;
        double? rate = null;
        bool paused = false;
        try
        {
            var json = new Utf8JsonReader(message);
            if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
            {
                if (json.ValueTextEquals("type"u8))
                {
                    json.Read();
                    isRequest = json.TokenType == JsonTokenType.String && json.ValueTextEquals("video-request"u8);
                }
                else if (json.ValueTextEquals("source"u8))
                {
                    json.Read();
                    source = json.TokenType != JsonTokenType.String ? null
                        : json.ValueTextEquals("camera"u8) ? RtpVideoRole.Camera
                        : json.ValueTextEquals("screen"u8) ? RtpVideoRole.Screen
                        : null;
                }
                else if (json.ValueTextEquals("maxWidth"u8))
                {
                    width = ReadSize(ref json, ref ignored);
                }
                else if (json.ValueTextEquals("maxHeight"u8))
                {
                    height = ReadSize(ref json, ref ignored);
                }
                else if (json.ValueTextEquals("maxFrameRate"u8))
                {
                    json.Read();
                    rate = json.TokenType == JsonTokenType.Number && json.TryGetDouble(out double value) && value is >= 0.1 and <= 120 ? value : null;
                    ignored |= rate is null && json.TokenType != JsonTokenType.Null;
                }
                else if (json.ValueTextEquals("paused"u8))
                {
                    json.Read();
                    paused = json.TokenType == JsonTokenType.True;
                    ignored |= json.TokenType is not (JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null);
                }
                else
                {
                    json.Read();
                }

                json.Skip();
            }

            // The object ends, and nothing follows it.
            if (json.TokenType != JsonTokenType.EndObject || json.Read())
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string whose escapes are no text, which the reader finds only as it compares.
            return false;
        }

        if (!isRequest || source is not { } known)
        {
            return false;
        }

        role = known;
        request = new VideoReceiveRequest { MaxWidth = width, MaxHeight = height, MaxFrameRate = rate, IsPaused = paused };
        return true;
    }

    private static int? ReadSize(ref Utf8JsonReader json, ref bool ignored)
    {
        json.Read();
        int? size = json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int value) && value is >= 16 and <= 8192 ? value : null;
        ignored |= size is null && json.TokenType != JsonTokenType.Null;
        return size;
    }
}
