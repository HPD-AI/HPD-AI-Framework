#nullable enable

using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;

namespace HPD.Audio.Carriers.Tests;

/// <summary>
/// A made-up JSON carrier protocol with the event set of real media streams. In: <c>connected</c>,
/// <c>start {callId, streamId, accountId, from, to, encoding, sampleRate, parameters}</c>,
/// <c>media {timestamp, chunk, payload}</c>, <c>dtmf {digit}</c>, <c>mark {name}</c>, <c>stop</c>.
/// Out: <c>media {payload}</c>, <c>mark {name}</c>, <c>clear</c>, and optionally <c>hangup</c>.
/// </summary>
internal sealed class FakeJsonProtocol(bool inBandHangUp = false, bool marks = true) : ICarrierProtocol
{
    public const string Name = "fake";

    private readonly Utf8JsonWriter writer = new(new ArrayBufferWriter<byte>(), new JsonWriterOptions { SkipValidation = true });

    public string Carrier => Name;

    public CarrierEvent Read(ReadOnlySpan<byte> message, WebSocketMessageType type, Span<byte> scratch)
    {
        try
        {
            var reader = new Utf8JsonReader(message);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new CarrierProtocolException("Not a JSON object.");
            }

            ReadOnlySpan<byte> kind = default;
            ReadOnlySpan<byte> payload = default;
            ReadOnlySpan<byte> name = default;
            long? timestamp = null;
            long? chunk = null;
            char digit = '\0';
            CarrierCallInfo? start = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("event"u8))
                {
                    reader.Read();
                    kind = reader.ValueSpan;
                }
                else if (reader.ValueTextEquals("timestamp"u8))
                {
                    reader.Read();
                    timestamp = reader.GetInt64();
                }
                else if (reader.ValueTextEquals("chunk"u8))
                {
                    reader.Read();
                    chunk = reader.GetInt64();
                }
                else if (reader.ValueTextEquals("payload"u8))
                {
                    reader.Read();
                    if (Base64.DecodeFromUtf8(reader.ValueSpan, scratch, out _, out int written) != OperationStatus.Done)
                    {
                        throw new CarrierProtocolException("The payload is not base64.");
                    }

                    payload = scratch[..written];
                }
                else if (reader.ValueTextEquals("digit"u8))
                {
                    reader.Read();
                    digit = reader.ValueSpan.Length == 1 ? (char)reader.ValueSpan[0] : '\0';
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    reader.Read();
                    name = reader.ValueSpan;
                }
                else if (reader.ValueTextEquals("start"u8))
                {
                    start = ReadStart(ref reader);
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (kind.SequenceEqual("media"u8))
            {
                return CarrierEvent.Media(payload, timestamp, chunk);
            }

            if (kind.SequenceEqual("dtmf"u8))
            {
                return DtmfDigits.TryParse(digit, out DtmfDigit parsed)
                    ? CarrierEvent.Dtmf(parsed)
                    : throw new CarrierProtocolException("Unknown digit.");
            }

            if (kind.SequenceEqual("mark"u8))
            {
                return CarrierEvent.Mark(name);
            }

            if (kind.SequenceEqual("start"u8))
            {
                return CarrierEvent.Started(start ?? throw new CarrierProtocolException("No start object."));
            }

            if (kind.SequenceEqual("connected"u8))
            {
                return CarrierEvent.Connected;
            }

            return kind.SequenceEqual("stop"u8) ? CarrierEvent.Stopped : CarrierEvent.None;
        }
        catch (JsonException exception)
        {
            throw new CarrierProtocolException(exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            throw new CarrierProtocolException(exception.Message);
        }
    }

    public WebSocketMessageType WriteMedia(ReadOnlySpan<byte> encodedAudio, IBufferWriter<byte> destination)
    {
        writer.Reset(destination);
        writer.WriteStartObject();
        writer.WriteString("event"u8, "media"u8);
        writer.WriteBase64String("payload"u8, encodedAudio);
        writer.WriteEndObject();
        writer.Flush();
        return WebSocketMessageType.Text;
    }

    public bool TryWriteMark(ReadOnlySpan<char> name, IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        type = WebSocketMessageType.Text;
        if (!marks)
        {
            return false;
        }

        writer.Reset(destination);
        writer.WriteStartObject();
        writer.WriteString("event"u8, "mark"u8);
        writer.WriteString("name"u8, name);
        writer.WriteEndObject();
        writer.Flush();
        return true;
    }

    public bool TryWriteClear(IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        type = WebSocketMessageType.Text;
        writer.Reset(destination);
        writer.WriteStartObject();
        writer.WriteString("event"u8, "clear"u8);
        writer.WriteEndObject();
        writer.Flush();
        return true;
    }

    public bool TryWriteHangUp(IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        type = WebSocketMessageType.Text;
        if (!inBandHangUp)
        {
            return false;
        }

        writer.Reset(destination);
        writer.WriteStartObject();
        writer.WriteString("event"u8, "hangup"u8);
        writer.WriteEndObject();
        writer.Flush();
        return true;
    }

    private static CarrierCallInfo ReadStart(ref Utf8JsonReader reader)
    {
        reader.Read();
        string? callId = null, streamId = null, accountId = null, from = null, to = null;
        string encoding = "PCMU";
        int sampleRate = 8000;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string property = reader.GetString()!;
            reader.Read();
            switch (property)
            {
                case "callId": callId = reader.GetString(); break;
                case "streamId": streamId = reader.GetString(); break;
                case "accountId": accountId = reader.GetString(); break;
                case "from": from = reader.GetString(); break;
                case "to": to = reader.GetString(); break;
                case "encoding": encoding = reader.GetString()!; break;
                case "sampleRate": sampleRate = reader.GetInt32(); break;
                case "parameters":
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        string key = reader.GetString()!;
                        reader.Read();
                        parameters[key] = reader.GetString()!;
                    }

                    break;
                default: reader.Skip(); break;
            }
        }

        return new CarrierCallInfo
        {
            Carrier = Name,
            CallId = callId ?? throw new CarrierProtocolException("No callId."),
            StreamId = streamId ?? "MZ1",
            AccountId = accountId,
            From = from,
            To = to,
            CustomParameters = parameters,
            MediaFormat = new EncodedAudioFormat
            {
                Encoding = encoding == "PCMA" ? AudioEncoding.Pcma : AudioEncoding.Pcmu,
                SampleRate = sampleRate,
                ChannelCount = 1
            }
        };
    }
}

/// <summary>Records hang-ups through the carrier's "REST API".</summary>
internal sealed class RecordingCallControl : ICarrierCallControl
{
    private readonly ConcurrentQueue<(string CallId, long Timestamp)> hangUps = new();

    public int Count => hangUps.Count;

    public IReadOnlyCollection<(string CallId, long Timestamp)> HangUps => hangUps;

    public ValueTask<bool> HangUpAsync(CarrierCallInfo call, CancellationToken cancellationToken)
    {
        hangUps.Enqueue((call.CallId, System.Diagnostics.Stopwatch.GetTimestamp()));
        return ValueTask.FromResult(true);
    }
}

/// <summary>
/// A carrier for endpoint tests. A request is signed when its <c>X-Fake-Signature</c> header is
/// <c>valid:{public url}</c>; the account is <c>AC1</c>; the status callback is an extra webhook path.
/// </summary>
internal sealed class FakeCarrier(string name = FakeJsonProtocol.Name) : Carrier
{
    public const string Account = "AC1";

    public RecordingCallControl Control { get; } = new();

    public CarrierSignatureMode MediaSignature { get; init; } = CarrierSignatureMode.Required;

    public ConcurrentQueue<(string Path, CarrierHttpRequest Request)> ExtraRequests { get; } = new();

    public override string Name => name;

    public IReadOnlyList<string> ExtraPaths { get; init; } = ["status"];

    public override IReadOnlyList<string> ExtraWebhookPaths => ExtraPaths;

    public override ICarrierCallControl? CallControl => Control;

    public static string Sign(string url) => "valid:" + url;

    public override bool ValidateWebhook(CarrierHttpRequest request) =>
        request.Headers.TryGetValue("X-Fake-Signature", out string? signature) && signature == Sign(request.Url);

    public override bool ValidateMediaSocket(CarrierHttpRequest upgrade)
    {
        if (MediaSignature == CarrierSignatureMode.Off)
        {
            return true;
        }

        if (!upgrade.Headers.TryGetValue("X-Fake-Signature", out string? signature))
        {
            return MediaSignature == CarrierSignatureMode.IfPresent;
        }

        return signature == Sign(upgrade.Url);
    }

    public override CarrierIncomingCall ReadIncomingCall(CarrierHttpRequest request)
    {
        IReadOnlyList<KeyValuePair<string, string>> form = request.Form!;
        string? Field(string key) => form.FirstOrDefault(pair => pair.Key == key).Value;
        return new CarrierIncomingCall
        {
            Carrier = Name,
            CallId = Field("CallId") ?? throw new ArgumentException("No CallId."),
            From = Field("From"),
            To = Field("To"),
            AccountId = Field("AccountId"),
            Direction = Field("Direction") == "outbound" ? AudioCallDirection.Outbound : AudioCallDirection.Inbound,
            Form = form,
            Query = request.Query ?? []
        };
    }

    public override CarrierHttpResponse Connect(CarrierIncomingCall call, string streamUrl, IReadOnlyDictionary<string, string> parameters)
    {
        var body = new StringBuilder("connect ").Append(streamUrl);
        foreach ((string key, string value) in parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            body.Append(' ').Append(key).Append('=').Append(value);
        }

        return new CarrierHttpResponse(200, "text/plain", body.ToString());
    }

    public override CarrierHttpResponse Reject(CarrierRejectReason reason) =>
        new(200, "text/plain", "reject " + reason.ToString().ToLowerInvariant());

    public override ICarrierProtocol CreateProtocol() => new FakeJsonProtocol();

    public override bool Matches(CarrierCallInfo start, CarrierIncomingCall? fromToken) =>
        start.AccountId == Account && (fromToken is null || fromToken.CallId == start.CallId);

    public override ValueTask<CarrierHttpResponse> HandleExtraWebhookAsync(string path, CarrierHttpRequest request, CancellationToken cancellationToken)
    {
        ExtraRequests.Enqueue((path, request));
        return ValueTask.FromResult(new CarrierHttpResponse(204, null, null));
    }

    /// <summary>Gets the webhook URLs dials were placed with, in order.</summary>
    public ConcurrentQueue<string> PlacedWith { get; } = new();

    /// <summary>Dials through the endpoint; <paramref name="place"/> stands in for the carrier's API and returns the call id (default <c>CA9</c>).</summary>
    public ValueTask<CarrierAudioCall> DialAsync(
        string to = "+15557654321",
        string from = "+15551234567",
        TimeSpan? ringing = null,
        Func<string, Task<string>>? place = null,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default) =>
        DialCoreAsync(
            new CarrierDialRequest
            {
                To = to,
                From = from,
                RingingTimeout = ringing ?? TimeSpan.FromSeconds(60),
                Parameters = parameters ?? new Dictionary<string, string>()
            },
            (webhookUrl, _) =>
            {
                PlacedWith.Enqueue(webhookUrl);
                return place is null ? Task.FromResult("CA9") : place(webhookUrl);
            },
            cancellationToken);

    /// <summary>Reports a dialed call's outcome, as a status callback would.</summary>
    public bool Report(string callId, AudioCallFailure? failure) => EndDialedCall(callId, failure);
}
