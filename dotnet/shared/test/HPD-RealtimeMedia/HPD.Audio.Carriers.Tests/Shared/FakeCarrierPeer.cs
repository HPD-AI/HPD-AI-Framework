#nullable enable

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;

namespace HPD.Audio.Carriers.Tests;

/// <summary>
/// The carrier's side of a loopback media socket, speaking <see cref="FakeJsonProtocol"/>. It sends
/// scripted messages, records what the call sends with arrival times, and emulates the carrier's
/// playout buffer: audio plays in real time (optionally with clock drift), marks are echoed once the
/// audio before them has played, and a clear drops the buffer and echoes outstanding marks. The
/// steady state does not allocate.
/// </summary>
internal sealed class FakeCarrierPeer : IAsyncDisposable
{
    private const int Rate = 8000;
    private const int MaxMessages = 16_000;
    private const int MaxSamples = Rate * 120;

    private readonly WebSocket socket;
    private readonly object sendGate = new();
    private readonly ArrayBufferWriter<byte> sendBuffer = new(16 * 1024);
    private readonly Utf8JsonWriter writer;
    private readonly byte[] encoded = new byte[8192];
    private readonly byte[] receiveBuffer = new byte[64 * 1024];
    private readonly byte[] payload = new byte[64 * 1024];
    private readonly object state = new();
    private readonly long[] arrivals = new long[MaxMessages];
    private readonly int[] lengths = new int[MaxMessages];
    private readonly short[] received = new short[MaxSamples];
    private readonly Queue<(string Name, long Position)> marks = new();
    private readonly List<(long Timestamp, int MediaIndex)> clears = [];
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PeriodicTimer tick = new(TimeSpan.FromMilliseconds(2));
    private readonly double rateScale;
    private readonly bool echoMarks;
    private readonly Task receiveLoop;
    private readonly Task tickLoop;
    private AudioEncoding encoding = AudioEncoding.Pcmu;
    private int mediaCount;
    private long receivedSamples;
    private double played;
    private long lastAdvance = Stopwatch.GetTimestamp();
    private int marksReceived;
    private int marksEchoed;
    private int hangUps;
    private WebSocketCloseStatus? closeStatus;
    private long closeTimestamp;

    public FakeCarrierPeer(WebSocket socket, double driftPpm = 0, bool echoMarks = true)
    {
        this.socket = socket;
        this.echoMarks = echoMarks;
        rateScale = 1 - (driftPpm * 1e-6);
        writer = new Utf8JsonWriter(sendBuffer, new JsonWriterOptions { SkipValidation = true });
        receiveLoop = Task.Run(ReceiveLoopAsync);
        tickLoop = Task.Run(TickLoopAsync);
    }

    public int MediaCount { get { lock (state) { return mediaCount; } } }

    public int MarksReceived { get { lock (state) { return marksReceived; } } }

    public int MarksEchoed { get { lock (state) { return marksEchoed; } } }

    public int HangUps { get { lock (state) { return hangUps; } } }

    public WebSocketCloseStatus? CloseStatus { get { lock (state) { return closeStatus; } } }

    public long CloseTimestamp { get { lock (state) { return closeTimestamp; } } }

    public Task Closed => closed.Task;

    /// <summary>Gets the audio buffered at the emulated carrier: received but not yet played.</summary>
    public TimeSpan Buffered
    {
        get
        {
            lock (state)
            {
                Advance(Stopwatch.GetTimestamp());
                return TimeSpan.FromSeconds((receivedSamples - played) / Rate);
            }
        }
    }

    public (long Timestamp, int MediaIndex)[] Clears { get { lock (state) { return [.. clears]; } } }

    public long Arrival(int index) { lock (state) { return arrivals[index]; } }

    public int Length(int index) { lock (state) { return lengths[index]; } }

    public short[] ReceivedAudio() { lock (state) { return received.AsSpan(0, (int)Math.Min(receivedSamples, MaxSamples)).ToArray(); } }

    public void SendConnected() => SendJson("""{"event":"connected"}""");

    public void SendStart(string callId, string encodingName = "PCMU", string account = FakeCarrier.Account, string parameters = "{}")
    {
        encoding = encodingName == "PCMA" ? AudioEncoding.Pcma : AudioEncoding.Pcmu;
        SendJson("{\"event\":\"start\",\"start\":{\"callId\":\"" + callId + "\",\"streamId\":\"MZ1\",\"accountId\":\"" + account +
            "\",\"from\":\"+15550100\",\"to\":\"+15550199\",\"encoding\":\"" + encodingName + "\",\"sampleRate\":8000,\"parameters\":" + parameters + "}}");
    }

    public void SendDtmf(char digit) => SendJson($$"""{"event":"dtmf","digit":"{{digit}}"}""");

    public void SendStop() => SendJson("""{"event":"stop"}""");

    /// <summary>Encodes and sends one media message; null timestamp or chunk leaves the field out.</summary>
    public void SendMedia(ReadOnlySpan<short> pcm, long? timestamp, long? chunk)
    {
        lock (sendGate)
        {
            for (int i = 0; i < pcm.Length; i++)
            {
                encoded[i] = G711Codec.EncodeSample(pcm[i], encoding);
            }

            sendBuffer.ResetWrittenCount();
            writer.Reset(sendBuffer);
            writer.WriteStartObject();
            writer.WriteString("event"u8, "media"u8);
            if (timestamp is { } ts)
            {
                writer.WriteNumber("timestamp"u8, ts);
            }

            if (chunk is { } c)
            {
                writer.WriteNumber("chunk"u8, c);
            }

            writer.WriteBase64String("payload"u8, encoded.AsSpan(0, pcm.Length));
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
            sendBuffer.Write(System.Text.Encoding.UTF8.GetBytes(json));
            SendLocked();
        }
    }

    /// <summary>Drops the connection without a close handshake.</summary>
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
            // The loopback stream completes writes at once, so the send completes synchronously.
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
                            ValueTask close = new(socket.CloseOutputAsync(socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure, null, CancellationToken.None));
                            close.AsTask().GetAwaiter().GetResult();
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
        int payloadLength = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("event"u8))
            {
                reader.Read();
                kind = reader.ValueSpan;
            }
            else if (reader.ValueTextEquals("payload"u8))
            {
                reader.Read();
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

        long now = Stopwatch.GetTimestamp();
        lock (state)
        {
            Advance(now);
            if (kind.SequenceEqual("media"u8))
            {
                if (mediaCount < MaxMessages)
                {
                    arrivals[mediaCount] = now;
                    lengths[mediaCount] = payloadLength;
                }

                mediaCount++;
                for (int i = 0; i < payloadLength; i++)
                {
                    if (receivedSamples + i < MaxSamples)
                    {
                        received[receivedSamples + i] = G711Codec.DecodeSample(payload[i], encoding);
                    }
                }

                receivedSamples += payloadLength;
            }
            else if (kind.SequenceEqual("mark"u8))
            {
                marksReceived++;
                marks.Enqueue((System.Text.Encoding.UTF8.GetString(name), receivedSamples));
            }
            else if (kind.SequenceEqual("clear"u8))
            {
                clears.Add((now, mediaCount));

                // The buffer is dropped; outstanding marks are echoed at once.
                played = receivedSamples;
            }
            else if (kind.SequenceEqual("hangup"u8))
            {
                hangUps++;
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
                    if (echoMarks && marks.Count > 0 && marks.Peek().Position <= (long)played)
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
                    writer.WriteString("name"u8, echo);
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
        played += Math.Min(available, seconds * Rate * rateScale);
    }
}
