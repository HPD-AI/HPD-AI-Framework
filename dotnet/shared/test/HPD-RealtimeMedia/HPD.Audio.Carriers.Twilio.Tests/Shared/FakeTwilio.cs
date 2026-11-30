#nullable enable

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HPD.Audio.Codecs.G711;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>
/// Twilio's side of a Media Streams socket, emulated over a loopback WebSocket. It sends
/// <c>connected</c>, <c>start</c>, media (chunk, timestamp, and sequence number as strings, as
/// Twilio does), <c>dtmf</c>, and <c>stop</c>; it records what the call sends with arrival times and
/// checks every message names the stream. It emulates Twilio's playout buffer: audio plays in real
/// time, a mark is echoed once the audio before it has played, and a clear drops the buffer and
/// echoes the outstanding marks.
/// </summary>
internal sealed class FakeTwilio : IAsyncDisposable
{
    private const int Rate = 8000;
    private const int MaxMessages = 16_000;
    private const int MaxSamples = Rate * 120;

    private readonly WebSocket socket;
    private readonly string streamSid;
    private readonly object sendGate = new();
    private readonly ArrayBufferWriter<byte> sendBuffer = new(16 * 1024);
    private readonly Utf8JsonWriter writer;
    private readonly byte[] encoded = new byte[8192];
    private readonly byte[] receiveBuffer = new byte[64 * 1024];
    private readonly byte[] payload = new byte[64 * 1024];
    private readonly object state = new();
    private readonly long[] arrivals = new long[MaxMessages];
    private readonly short[] received = new short[MaxSamples];
    private readonly Queue<(string Name, long Position)> marks = new();
    private readonly List<(long Timestamp, int MediaIndex)> clears = [];
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PeriodicTimer tick = new(TimeSpan.FromMilliseconds(2));
    private readonly Task receiveLoop;
    private readonly Task tickLoop;
    private int sequenceNumber;
    private int mediaCount;
    private long receivedSamples;
    private double played;
    private long lastAdvance = Stopwatch.GetTimestamp();
    private int marksReceived;
    private int marksEchoed;
    private int wrongStream;
    private int unknownMessages;
    private WebSocketCloseStatus? closeStatus;
    private long closeTimestamp;

    public FakeTwilio(WebSocket socket, string streamSid = TwilioTestValues.StreamSid)
    {
        this.socket = socket;
        this.streamSid = streamSid;
        writer = new Utf8JsonWriter(sendBuffer, new JsonWriterOptions { SkipValidation = true });
        receiveLoop = Task.Run(ReceiveLoopAsync);
        tickLoop = Task.Run(TickLoopAsync);
    }

    public int MediaCount { get { lock (state) { return mediaCount; } } }

    public int MarksReceived { get { lock (state) { return marksReceived; } } }

    public int MarksEchoed { get { lock (state) { return marksEchoed; } } }

    /// <summary>Gets how much audio this fake has played out so far, in milliseconds: real time, but never past what it received.</summary>
    public double PlayedMilliseconds
    {
        get
        {
            lock (state)
            {
                Advance(System.Diagnostics.Stopwatch.GetTimestamp());
                return played / 8.0;
            }
        }
    }

    /// <summary>Gets the messages that named another stream or none.</summary>
    public int WrongStream { get { lock (state) { return wrongStream; } } }

    /// <summary>Gets the messages whose event Twilio does not accept (anything but media, mark, and clear).</summary>
    public int UnknownMessages { get { lock (state) { return unknownMessages; } } }

    public WebSocketCloseStatus? CloseStatus { get { lock (state) { return closeStatus; } } }

    public long CloseTimestamp { get { lock (state) { return closeTimestamp; } } }

    public Task Closed => closed.Task;

    public (long Timestamp, int MediaIndex)[] Clears { get { lock (state) { return [.. clears]; } } }

    public long Arrival(int index) { lock (state) { return arrivals[index]; } }

    public short[] ReceivedAudio() { lock (state) { return received.AsSpan(0, (int)Math.Min(receivedSamples, MaxSamples)).ToArray(); } }

    public void SendConnected() => SendJson("""{"event":"connected","protocol":"Call","version":"1.0.0"}""");

    public void SendStart(string callSid = TwilioTestValues.CallSid, string account = TwilioTestValues.AccountSid, string customParameters = """{"hpd_from":"+14158675309","hpd_to":"+18005551212","hpd_direction":"inbound"}""")
    {
        int sequence = Interlocked.Increment(ref sequenceNumber);
        SendJson(
            $$"""{"event":"start","sequenceNumber":"{{sequence}}","start":{"accountSid":"{{account}}","streamSid":"{{streamSid}}","callSid":"{{callSid}}","tracks":["inbound"],"mediaFormat":{"encoding":"audio/x-mulaw","sampleRate":8000,"channels":1},"customParameters":{{customParameters}}},"streamSid":"{{streamSid}}"}""");
    }

    public void SendDtmf(char digit)
    {
        int sequence = Interlocked.Increment(ref sequenceNumber);
        SendJson($$$"""{"event":"dtmf","streamSid":"{{{streamSid}}}","sequenceNumber":"{{{sequence}}}","dtmf":{"track":"inbound_track","digit":"{{{digit}}}"}}""");
    }

    public void SendStop(string callSid = TwilioTestValues.CallSid)
    {
        int sequence = Interlocked.Increment(ref sequenceNumber);
        SendJson($$$"""{"event":"stop","sequenceNumber":"{{{sequence}}}","streamSid":"{{{streamSid}}}","stop":{"accountSid":"{{{TwilioTestValues.AccountSid}}}","callSid":"{{{callSid}}}"}}""");
    }

    /// <summary>Encodes and sends one mu-law media message as Twilio does, numbers as strings.</summary>
    public void SendMedia(ReadOnlySpan<short> pcm, long timestamp, long chunk)
    {
        lock (sendGate)
        {
            for (int i = 0; i < pcm.Length; i++)
            {
                encoded[i] = G711Codec.EncodeSample(pcm[i], HPD.Audio.Codecs.AudioEncoding.Pcmu);
            }

            Span<byte> number = stackalloc byte[20];
            sendBuffer.ResetWrittenCount();
            writer.Reset(sendBuffer);
            writer.WriteStartObject();
            writer.WriteString("event"u8, "media"u8);
            Utf8Formatter.TryFormat(++sequenceNumber, number, out int length);
            writer.WriteString("sequenceNumber"u8, number[..length]);
            writer.WriteStartObject("media"u8);
            writer.WriteString("track"u8, "inbound"u8);
            Utf8Formatter.TryFormat(chunk, number, out length);
            writer.WriteString("chunk"u8, number[..length]);
            Utf8Formatter.TryFormat(timestamp, number, out length);
            writer.WriteString("timestamp"u8, number[..length]);
            writer.WriteBase64String("payload"u8, encoded.AsSpan(0, pcm.Length));
            writer.WriteEndObject();
            writer.WriteString("streamSid"u8, streamSid);
            writer.WriteEndObject();
            writer.Flush();
            SendLocked();
        }
    }

    public void SendJson(string json)
    {
        lock (sendGate)
        {
            sendBuffer.ResetWrittenCount();
            sendBuffer.Write(Encoding.UTF8.GetBytes(json));
            SendLocked();
        }
    }

    /// <summary>Drops the connection without a close handshake or a stop.</summary>
    public void Abort() => socket.Abort();

    public async ValueTask DisposeAsync()
    {
        socket.Abort();
        tick.Dispose();
        await Task.WhenAll(receiveLoop, tickLoop).ConfigureAwait(false);
        socket.Dispose();
    }

    private void SendLocked()
    {
        try
        {
            ValueTask send = socket.SendAsync(sendBuffer.WrittenMemory, WebSocketMessageType.Text, true, CancellationToken.None);
            if (!send.IsCompletedSuccessfully)
            {
                send.AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // The call closed the socket.
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (true)
            {
                int length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(receiveBuffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
                    length += result.Count;
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    lock (state)
                    {
                        closeStatus = socket.CloseStatus;
                        closeTimestamp = Stopwatch.GetTimestamp();
                    }

                    lock (sendGate)
                    {
                        try
                        {
                            socket.CloseOutputAsync(socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).GetAwaiter().GetResult();
                        }
                        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or IOException or InvalidOperationException)
                        {
                        }
                    }

                    break;
                }

                Handle(receiveBuffer.AsSpan(0, length));
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or IOException or InvalidOperationException or OperationCanceledException)
        {
        }
        finally
        {
            closed.TrySetResult();
        }
    }

    private void Handle(ReadOnlySpan<byte> message)
    {
        var reader = new Utf8JsonReader(message);
        reader.Read();
        ReadOnlySpan<byte> kind = default;
        ReadOnlySpan<byte> name = default;
        bool rightStream = false;
        int payloadLength = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("event"u8))
            {
                reader.Read();
                kind = reader.ValueSpan;
            }
            else if (reader.ValueTextEquals("streamSid"u8))
            {
                reader.Read();
                rightStream = reader.ValueTextEquals(streamSid);
            }
            else if (reader.ValueTextEquals("media"u8) || reader.ValueTextEquals("mark"u8))
            {
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("payload"u8))
                    {
                        reader.Read();
                        // Twilio decodes the raw text: an escaped payload would fail here.
                        Base64.DecodeFromUtf8(reader.ValueSpan, payload, out _, out payloadLength);
                    }
                    else if (reader.ValueTextEquals("name"u8))
                    {
                        reader.Read();
                        name = reader.ValueSpan;
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        long now = Stopwatch.GetTimestamp();
        lock (state)
        {
            Advance(now);
            if (!rightStream)
            {
                wrongStream++;
            }

            if (kind.SequenceEqual("media"u8))
            {
                if (mediaCount < MaxMessages)
                {
                    arrivals[mediaCount] = now;
                }

                mediaCount++;
                for (int i = 0; i < payloadLength; i++)
                {
                    if (receivedSamples + i < MaxSamples)
                    {
                        received[receivedSamples + i] = G711Codec.DecodeSample(payload[i], HPD.Audio.Codecs.AudioEncoding.Pcmu);
                    }
                }

                receivedSamples += payloadLength;
            }
            else if (kind.SequenceEqual("mark"u8))
            {
                marksReceived++;
                marks.Enqueue((Encoding.UTF8.GetString(name), receivedSamples));
            }
            else if (kind.SequenceEqual("clear"u8))
            {
                clears.Add((now, mediaCount));

                // Twilio drops its buffer; the outstanding marks are echoed on the next tick.
                played = receivedSamples;
            }
            else
            {
                unknownMessages++;
            }
        }
    }

    private async Task TickLoopAsync()
    {
        while (await tick.WaitForNextTickAsync().ConfigureAwait(false))
        {
            while (true)
            {
                string? echo = null;
                lock (state)
                {
                    Advance(Stopwatch.GetTimestamp());
                    if (marks.Count > 0 && marks.Peek().Position <= (long)played)
                    {
                        echo = marks.Dequeue().Name;
                        marksEchoed++;
                    }
                }

                if (echo is null)
                {
                    break;
                }

                lock (sendGate)
                {
                    sendBuffer.ResetWrittenCount();
                    writer.Reset(sendBuffer);
                    writer.WriteStartObject();
                    writer.WriteString("event"u8, "mark"u8);
                    writer.WriteString("sequenceNumber"u8, (++sequenceNumber).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    writer.WriteString("streamSid"u8, streamSid);
                    writer.WriteStartObject("mark"u8);
                    writer.WriteString("name"u8, echo);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.Flush();
                    SendLocked();
                }
            }
        }
    }

    private void Advance(long now)
    {
        double seconds = (double)(now - lastAdvance) / Stopwatch.Frequency;
        lastAdvance = now;
        double available = receivedSamples - played;
        played += Math.Min(available, seconds * Rate);
    }
}
