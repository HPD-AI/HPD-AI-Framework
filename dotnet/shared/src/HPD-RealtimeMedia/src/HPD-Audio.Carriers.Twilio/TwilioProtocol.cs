#nullable enable

using System.Buffers;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>
/// Twilio Media Streams messages: JSON text with base64 audio. In: <c>connected</c>, <c>start</c>,
/// <c>media</c>, <c>dtmf</c>, <c>mark</c>, and <c>stop</c>. Out: <c>media</c>, <c>mark</c>, and
/// <c>clear</c>; Twilio has no in-band hang-up.
/// </summary>
/// <remarks>
/// <para>
/// Reading uses <see cref="Utf8JsonReader"/> and decodes the base64 payload straight into the
/// scratch buffer; <c>chunk</c>, <c>timestamp</c>, and <c>sequenceNumber</c> are accepted as
/// strings or numbers. Media on any track other than <c>inbound</c> is ignored. Writing reuses one
/// <see cref="Utf8JsonWriter"/>, so media in either direction allocates nothing.
/// </para>
/// <para>
/// The start's <c>customParameters</c> become <see cref="CarrierCallInfo.CustomParameters"/>,
/// except the <c>hpd_</c> parameters <see cref="TwilioCarrier"/> adds: <c>hpd_from</c>,
/// <c>hpd_to</c>, and <c>hpd_direction</c> fill <see cref="CarrierCallInfo.From"/>,
/// <see cref="CarrierCallInfo.To"/>, and <see cref="CarrierCallInfo.Direction"/>. The start's
/// <c>mediaFormat</c> gives <see cref="CarrierCallInfo.MediaFormat"/> (PCMU 8000 Hz mono when absent).
/// The stream id from the start addresses every outbound message, so a stream's start is read
/// before anything is written.
/// </para>
/// </remarks>
public sealed class TwilioProtocol : ICarrierProtocol
{
    /// <summary>The prefix of the stream parameters this package reserves for itself.</summary>
    public const string ReservedParameterPrefix = "hpd_";

    internal const string FromParameter = "hpd_from";
    internal const string ToParameter = "hpd_to";
    internal const string DirectionParameter = "hpd_direction";

    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

    private readonly Utf8JsonWriter writer = new(new ArrayBufferWriter<byte>(1), WriterOptions);
    private JsonEncodedText streamSid;
    private bool started;

    /// <inheritdoc />
    public string Carrier => TwilioCarrier.CarrierName;

    /// <summary>Gets the stream id from the start, or null before it.</summary>
    public string? StreamSid => started ? streamSid.Value : null;

    /// <inheritdoc />
    public CarrierEvent Read(ReadOnlySpan<byte> message, WebSocketMessageType type, Span<byte> scratch)
    {
        if (type != WebSocketMessageType.Text)
        {
            throw new CarrierProtocolException("Twilio Media Streams messages are text.");
        }

        try
        {
            return ReadMessage(message, scratch);
        }
        catch (JsonException exception)
        {
            throw new CarrierProtocolException("A Twilio message is not valid JSON: " + exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            throw new CarrierProtocolException("A Twilio message has a field of the wrong type: " + exception.Message);
        }
        catch (OverflowException)
        {
            throw new CarrierProtocolException("A Twilio message has a number out of range.");
        }
    }

    /// <inheritdoc />
    public WebSocketMessageType WriteMedia(ReadOnlySpan<byte> encodedAudio, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Begin(destination, "media"u8);
        writer.WriteStartObject("media"u8);
        writer.WriteBase64String("payload"u8, encodedAudio);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return WebSocketMessageType.Text;
    }

    /// <inheritdoc />
    public bool TryWriteMark(ReadOnlySpan<char> name, IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Begin(destination, "mark"u8);
        writer.WriteStartObject("mark"u8);
        writer.WriteString("name"u8, name);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        type = WebSocketMessageType.Text;
        return true;
    }

    /// <inheritdoc />
    public bool TryWriteClear(IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Begin(destination, "clear"u8);
        writer.WriteEndObject();
        writer.Flush();
        type = WebSocketMessageType.Text;
        return true;
    }

    /// <summary>Returns false: Twilio ends calls through its REST API or when the stream closes.</summary>
    public bool TryWriteHangUp(IBufferWriter<byte> destination, out WebSocketMessageType type)
    {
        type = WebSocketMessageType.Text;
        return false;
    }

    private void Begin(IBufferWriter<byte> destination, ReadOnlySpan<byte> kind)
    {
        if (!started)
        {
            throw new InvalidOperationException("The stream's start must be read before anything is written.");
        }

        writer.Reset(destination);
        writer.WriteStartObject();
        writer.WriteString("event"u8, kind);
        writer.WriteString("streamSid"u8, streamSid);
    }

    private CarrierEvent ReadMessage(ReadOnlySpan<byte> message, Span<byte> scratch)
    {
        var reader = new Utf8JsonReader(message);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new CarrierProtocolException("A Twilio message is not a JSON object.");
        }

        EventKind kind = EventKind.Missing;
        bool sawMedia = false;
        bool inbound = true;
        long? chunk = null;
        long? timestamp = null;
        int payloadLength = -1;
        int markStart = 0;
        int markLength = -1;
        char digit = '\0';
        CarrierCallInfo? start = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("event"u8))
            {
                reader.Read();
                kind = ReadKind(ref reader);
            }
            else if (reader.ValueTextEquals("sequenceNumber"u8))
            {
                reader.Read();
                _ = ReadInteger(ref reader, "sequenceNumber");
            }
            else if (reader.ValueTextEquals("media"u8))
            {
                reader.Read();
                ExpectObject(ref reader, "media");
                sawMedia = true;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("track"u8))
                    {
                        reader.Read();
                        inbound = reader.TokenType != JsonTokenType.String || reader.ValueTextEquals("inbound"u8) || reader.ValueTextEquals("inbound_track"u8);
                    }
                    else if (reader.ValueTextEquals("chunk"u8))
                    {
                        reader.Read();
                        chunk = ReadInteger(ref reader, "chunk");
                    }
                    else if (reader.ValueTextEquals("timestamp"u8))
                    {
                        reader.Read();
                        timestamp = ReadInteger(ref reader, "timestamp");
                    }
                    else if (reader.ValueTextEquals("payload"u8))
                    {
                        reader.Read();
                        payloadLength = DecodePayload(ref reader, scratch);
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            else if (reader.ValueTextEquals("dtmf"u8))
            {
                reader.Read();
                ExpectObject(ref reader, "dtmf");
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("digit"u8))
                    {
                        reader.Read();
                        digit = reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped && reader.ValueSpan.Length == 1
                            ? (char)reader.ValueSpan[0]
                            : throw new CarrierProtocolException("A Twilio dtmf digit must be one character.");
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            else if (reader.ValueTextEquals("mark"u8))
            {
                reader.Read();
                ExpectObject(ref reader, "mark");
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("name"u8))
                    {
                        reader.Read();
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            throw new CarrierProtocolException("A Twilio mark name must be a string.");
                        }

                        // The payload is decoded only in media messages, so the scratch's end is free here.
                        markStart = payloadLength < 0 ? 0 : payloadLength;
                        markLength = reader.ValueIsEscaped
                            ? reader.CopyString(scratch[markStart..])
                            : CopyTo(reader.ValueSpan, scratch[markStart..]);
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }
            }
            else if (reader.ValueTextEquals("start"u8))
            {
                reader.Read();
                start = ReadStart(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        switch (kind)
        {
            case EventKind.Media:
                if (!sawMedia || payloadLength < 0)
                {
                    throw new CarrierProtocolException("A Twilio media message has no payload.");
                }

                return inbound ? CarrierEvent.Media(scratch[..payloadLength], timestamp, chunk) : CarrierEvent.None;
            case EventKind.Dtmf:
                return DtmfDigits.TryParse(digit, out DtmfDigit parsed)
                    ? CarrierEvent.Dtmf(parsed)
                    : throw new CarrierProtocolException("A Twilio dtmf message has no valid digit.");
            case EventKind.Mark:
                return markLength >= 0
                    ? CarrierEvent.Mark(scratch.Slice(markStart, markLength))
                    : throw new CarrierProtocolException("A Twilio mark message has no name.");
            case EventKind.Start:
                if (start is null)
                {
                    throw new CarrierProtocolException("A Twilio start message has no start object.");
                }

                streamSid = JsonEncodedText.Encode(start.StreamId ?? throw new CarrierProtocolException("A Twilio start has no streamSid."));
                started = true;
                return CarrierEvent.Started(start);
            case EventKind.Connected:
                return CarrierEvent.Connected;
            case EventKind.Stop:
                return CarrierEvent.Stopped;
            case EventKind.Missing:
                throw new CarrierProtocolException("A Twilio message has no event.");
            default:
                return CarrierEvent.None;
        }
    }

    private static EventKind ReadKind(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new CarrierProtocolException("A Twilio event must be a string.");
        }

        if (reader.ValueTextEquals("media"u8))
        {
            return EventKind.Media;
        }

        if (reader.ValueTextEquals("mark"u8))
        {
            return EventKind.Mark;
        }

        if (reader.ValueTextEquals("dtmf"u8))
        {
            return EventKind.Dtmf;
        }

        if (reader.ValueTextEquals("start"u8))
        {
            return EventKind.Start;
        }

        if (reader.ValueTextEquals("connected"u8))
        {
            return EventKind.Connected;
        }

        return reader.ValueTextEquals("stop"u8) ? EventKind.Stop : EventKind.Unknown;
    }

    private static void ExpectObject(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new CarrierProtocolException($"The Twilio '{name}' field must be an object.");
        }
    }

    private static int CopyTo(ReadOnlySpan<byte> value, Span<byte> destination)
    {
        value.CopyTo(destination);
        return value.Length;
    }

    /// <summary>Reads an integer sent as a JSON number or a string of digits.</summary>
    private static long ReadInteger(ref Utf8JsonReader reader, string name)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long number))
        {
            return number;
        }

        if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped &&
            Utf8Parser.TryParse(reader.ValueSpan, out long parsed, out int consumed) && consumed == reader.ValueSpan.Length)
        {
            return parsed;
        }

        throw new CarrierProtocolException($"The Twilio '{name}' field must be an integer.");
    }

    private static int DecodePayload(ref Utf8JsonReader reader, Span<byte> scratch)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new CarrierProtocolException("A Twilio media payload must be a string.");
        }

        if (!reader.ValueIsEscaped)
        {
            return Base64.DecodeFromUtf8(reader.ValueSpan, scratch, out int consumed, out int written) == OperationStatus.Done &&
                consumed == reader.ValueSpan.Length
                ? written
                : throw new CarrierProtocolException("A Twilio media payload is not base64.");
        }

        // A sender may escape '/' or '+'; unescape into the scratch, then decode in place.
        int length = reader.CopyString(scratch);
        return Base64.DecodeFromUtf8InPlace(scratch[..length], out int decoded) == OperationStatus.Done
            ? decoded
            : throw new CarrierProtocolException("A Twilio media payload is not base64.");
    }

    private static CarrierCallInfo ReadStart(ref Utf8JsonReader reader)
    {
        ExpectObject(ref reader, "start");
        string? accountSid = null;
        string? streamSid = null;
        string? callSid = null;
        string? from = null;
        string? to = null;
        AudioCallDirection direction = AudioCallDirection.Inbound;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        EncodedAudioFormat format = new() { Encoding = AudioEncoding.Pcmu, SampleRate = 8000, ChannelCount = 1 };
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("accountSid"u8))
            {
                reader.Read();
                accountSid = ReadString(ref reader, "accountSid");
            }
            else if (reader.ValueTextEquals("streamSid"u8))
            {
                reader.Read();
                streamSid = ReadString(ref reader, "streamSid");
            }
            else if (reader.ValueTextEquals("callSid"u8))
            {
                reader.Read();
                callSid = ReadString(ref reader, "callSid");
            }
            else if (reader.ValueTextEquals("customParameters"u8))
            {
                reader.Read();
                ExpectObject(ref reader, "customParameters");
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string key = reader.GetString()!;
                    reader.Read();
                    string value = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()!
                        : throw new CarrierProtocolException("Twilio custom parameters must be strings.");
                    switch (key)
                    {
                        case FromParameter:
                            from = value;
                            break;
                        case ToParameter:
                            to = value;
                            break;
                        case DirectionParameter:
                            direction = value == "outbound" ? AudioCallDirection.Outbound : AudioCallDirection.Inbound;
                            break;
                        default:
                            if (!key.StartsWith(ReservedParameterPrefix, StringComparison.Ordinal))
                            {
                                parameters[key] = value;
                            }

                            break;
                    }
                }
            }
            else if (reader.ValueTextEquals("mediaFormat"u8))
            {
                reader.Read();
                format = ReadMediaFormat(ref reader);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new CarrierCallInfo
        {
            Carrier = TwilioCarrier.CarrierName,
            CallId = callSid ?? throw new CarrierProtocolException("A Twilio start has no callSid."),
            StreamId = streamSid ?? throw new CarrierProtocolException("A Twilio start has no streamSid."),
            AccountId = accountSid,
            From = from,
            To = to,
            Direction = direction,
            CustomParameters = parameters,
            MediaFormat = format
        };
    }

    private static EncodedAudioFormat ReadMediaFormat(ref Utf8JsonReader reader)
    {
        ExpectObject(ref reader, "mediaFormat");
        AudioEncoding encoding = AudioEncoding.Pcmu;
        int sampleRate = 8000;
        int channels = 1;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("encoding"u8))
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.String)
                {
                    throw new CarrierProtocolException("The Twilio media encoding must be a string.");
                }

                encoding = reader.ValueTextEquals("audio/x-mulaw"u8) ? AudioEncoding.Pcmu
                    : reader.ValueTextEquals("audio/x-alaw"u8) ? AudioEncoding.Pcma
                    : reader.ValueTextEquals("audio/x-l16"u8) ? AudioEncoding.L16LittleEndian
                    : throw new CarrierProtocolException($"The Twilio media encoding '{reader.GetString()}' is not supported.");
            }
            else if (reader.ValueTextEquals("sampleRate"u8))
            {
                reader.Read();
                sampleRate = checked((int)ReadInteger(ref reader, "sampleRate"));
            }
            else if (reader.ValueTextEquals("channels"u8))
            {
                reader.Read();
                channels = checked((int)ReadInteger(ref reader, "channels"));
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new EncodedAudioFormat { Encoding = encoding, SampleRate = sampleRate, ChannelCount = channels };
    }

    private static string ReadString(ref Utf8JsonReader reader, string name) =>
        reader.TokenType == JsonTokenType.String
            ? reader.GetString()!
            : throw new CarrierProtocolException($"The Twilio '{name}' field must be a string.");

    private enum EventKind
    {
        Missing,
        Unknown,
        Connected,
        Start,
        Media,
        Dtmf,
        Mark,
        Stop
    }
}
