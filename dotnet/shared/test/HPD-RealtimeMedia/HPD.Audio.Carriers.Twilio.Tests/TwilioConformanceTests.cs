#nullable enable

using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>Runs every fixture in <c>contracts/conformance/carriers/twilio.json</c>.</summary>
public sealed class TwilioConformanceTests
{
    private static readonly Lazy<JsonDocument> Document = new(() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "twilio.json"))));

    public static TheoryData<string> Inbound => Names("inbound");

    public static TheoryData<string> Outbound => Names("outbound");

    public static TheoryData<string> Sequences => Names("sequence");

    public static TheoryData<string> Signatures => Names("signature");

    public static TheoryData<string> Twiml => Names("twiml");

    [Fact]
    public void Fixtures_CoverEveryKind_AndEverySdkValidatorCase()
    {
        Assert.True(CountOf("inbound") >= 20, $"{CountOf("inbound")} inbound fixtures.");
        Assert.True(CountOf("outbound") >= 4);
        Assert.True(CountOf("sequence") >= 1);
        Assert.True(CountOf("twiml") >= 4);
        Assert.Equal(22, CountOf("signature", "SDK "));
    }

    [Theory]
    [MemberData(nameof(Inbound))]
    public void Inbound_ReadsAsExpected(string name)
    {
        JsonElement fixture = Find(name);
        AssertRead(new TwilioProtocol(), MessageBytes(fixture), fixture.GetProperty("expected"));
    }

    [Theory]
    [MemberData(nameof(Outbound))]
    public void Outbound_WritesExactly(string name)
    {
        JsonElement fixture = Find(name);
        var protocol = new TwilioProtocol();
        string streamSid = fixture.GetProperty("streamSid").GetString()!;
        Start(protocol, streamSid);
        AssertWrite(protocol, fixture);
    }

    [Theory]
    [MemberData(nameof(Sequences))]
    public void Sequence_RunsInOrderOnOneProtocol(string name)
    {
        var protocol = new TwilioProtocol();
        foreach (JsonElement step in Find(name).GetProperty("steps").EnumerateArray())
        {
            if (step.TryGetProperty("in", out JsonElement message))
            {
                AssertRead(protocol, Serialize(message), step.GetProperty("expected"));
            }
            else
            {
                AssertWrite(protocol, step);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Signatures))]
    public void Signature_ValidatesAsExpected(string name)
    {
        JsonElement fixture = Find(name);
        string secret = fixture.GetProperty("secret").GetString()!;
        string url = fixture.GetProperty("url").GetString()!;
        string signature = fixture.GetProperty("signature").GetString()!;
        bool valid = fixture.GetProperty("valid").GetBoolean();
        KeyValuePair<string, string>[] parameters = fixture.GetProperty("params").EnumerateArray()
            .Select(pair => new KeyValuePair<string, string>(pair[0].GetString()!, pair[1].GetString()!))
            .ToArray();
        string? algorithmName = fixture.GetProperty("algorithm").GetString();
        string? settings = fixture.TryGetProperty("settingsHeader", out JsonElement header) ? header.GetString() : null;

        // The public static API, when the fixture names the algorithm directly.
        if (algorithmName is not null)
        {
            TwilioSignatureAlgorithm algorithm = Enum.Parse<TwilioSignatureAlgorithm>(algorithmName);
            Assert.Equal(valid, TwilioCarrier.ValidateSignature(secret, url, parameters, signature, algorithm));
            if (valid && TwilioSignature.TrySort(parameters, out _) && parameters.Length > 0)
            {
                // A valid signature over the URL as given is what ComputeSignature returns, or else over its port variant.
                string computed = TwilioCarrier.ComputeSignature(secret, url, parameters, algorithm);
                Assert.True(TwilioSignature.TryGetPortVariant(url, out string variant));
                Assert.True(computed == signature || TwilioCarrier.ComputeSignature(secret, variant, parameters, algorithm) == signature);
            }
        }

        // The carrier, as a request arrives: the auth token without a settings header, the SharedKey with one.
        if (settings is null && algorithmName == nameof(TwilioSignatureAlgorithm.HmacSha256))
        {
            settings = "key=webhooks_sharedkey_test,algorithm=HMAC_SHA256";
        }

        using var carrier = new TwilioCarrier(new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = secret,
            WebhookSharedKeySecret = secret,
            HttpHandler = new FakeTwilioApi()
        });
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Twilio-Signature"] = signature };
        if (settings is not null)
        {
            headers["X-Twilio-Webhooks-Signature-Settings"] = settings;
        }

        if (parameters.Length == 0)
        {
            Assert.Equal(valid, carrier.ValidateMediaSocket(new CarrierHttpRequest { Url = url, Method = "GET", Headers = headers }));
        }
        else
        {
            var request = new CarrierHttpRequest
            {
                Url = url,
                Method = "POST",
                Headers = headers,
                Body = FormBody(parameters),
                ContentType = "application/x-www-form-urlencoded"
            };
            Assert.Equal(valid, carrier.ValidateWebhook(request));
        }
    }

    [Theory]
    [MemberData(nameof(Twiml))]
    public void Twiml_IsExactly(string name)
    {
        JsonElement fixture = Find(name);
        using var carrier = new TwilioCarrier(new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = "token",
            HttpHandler = new FakeTwilioApi()
        });
        CarrierHttpResponse response;
        if (fixture.GetProperty("answer").GetString() == "reject")
        {
            response = carrier.Reject(Enum.Parse<CarrierRejectReason>(fixture.GetProperty("reason").GetString()!));
        }
        else
        {
            var call = new CarrierIncomingCall
            {
                Carrier = TwilioCarrier.CarrierName,
                CallId = TwilioTestValues.CallSid,
                From = fixture.GetProperty("from").GetString(),
                To = fixture.GetProperty("to").GetString(),
                Direction = Enum.Parse<CarrierCallDirection>(fixture.GetProperty("direction").GetString()!)
            };
            Dictionary<string, string> parameters = fixture.GetProperty("parameters").EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.GetString()!, StringComparer.Ordinal);
            response = carrier.Connect(call, fixture.GetProperty("streamUrl").GetString()!, parameters);
        }

        Assert.Equal(200, response.Status);
        Assert.Equal("text/xml", response.ContentType);
        Assert.Equal(fixture.GetProperty("expected").GetString(), response.Body);
    }

    internal static byte[] FormBody(IEnumerable<KeyValuePair<string, string>> fields) =>
        new FormUrlEncodedContent(fields).ReadAsByteArrayAsync().GetAwaiter().GetResult();

    private static void Start(TwilioProtocol protocol, string streamSid)
    {
        byte[] start = Encoding.UTF8.GetBytes(
            $$$"""{"event":"start","start":{"accountSid":"{{{TwilioTestValues.AccountSid}}}","streamSid":"{{{streamSid}}}","callSid":"{{{TwilioTestValues.CallSid}}}"}}""");
        Assert.Equal(CarrierEventKind.Start, protocol.Read(start, WebSocketMessageType.Text, new byte[start.Length]).Kind);
        Assert.Equal(streamSid, protocol.StreamSid);
    }

    private static void AssertRead(TwilioProtocol protocol, byte[] message, JsonElement expected)
    {
        byte[] scratch = new byte[message.Length];
        if (expected.TryGetProperty("error", out _))
        {
            Assert.Throws<CarrierProtocolException>(() => { protocol.Read(message, WebSocketMessageType.Text, scratch); });
            return;
        }

        CarrierEvent read = protocol.Read(message, WebSocketMessageType.Text, scratch);
        Assert.Equal(Enum.Parse<CarrierEventKind>(expected.GetProperty("kind").GetString()!), read.Kind);
        switch (read.Kind)
        {
            case CarrierEventKind.Media:
                Assert.Equal(expected.GetProperty("payloadHex").GetString(), Convert.ToHexStringLower(read.Payload));
                Assert.Equal(OptionalLong(expected, "timestamp"), read.TimestampMs);
                Assert.Equal(OptionalLong(expected, "chunk"), read.Chunk);
                break;
            case CarrierEventKind.Dtmf:
                Assert.Equal(expected.GetProperty("digit").GetString()![0], DtmfDigits.ToChar(read.Digit));
                break;
            case CarrierEventKind.Mark:
                Assert.Equal(expected.GetProperty("name").GetString(), Encoding.UTF8.GetString(read.MarkName));
                break;
            case CarrierEventKind.Start when expected.TryGetProperty("callId", out JsonElement callId):
                CarrierCallInfo start = read.Start!;
                Assert.Equal(TwilioCarrier.CarrierName, start.Carrier);
                Assert.Equal(callId.GetString(), start.CallId);
                Assert.Equal(expected.GetProperty("streamId").GetString(), start.StreamId);
                Assert.Equal(expected.GetProperty("accountId").GetString(), start.AccountId);
                Assert.Equal(expected.GetProperty("from").GetString(), start.From);
                Assert.Equal(expected.GetProperty("to").GetString(), start.To);
                Assert.Equal(Enum.Parse<CarrierCallDirection>(expected.GetProperty("direction").GetString()!), start.Direction);
                Assert.Equal(
                    expected.GetProperty("customParameters").EnumerateObject().Select(p => (p.Name, p.Value.GetString()!)).OrderBy(p => p.Name, StringComparer.Ordinal),
                    start.CustomParameters.Select(p => (p.Key, p.Value)).OrderBy(p => p.Key, StringComparer.Ordinal));
                Assert.Equal(Enum.Parse<HPD.Audio.Codecs.AudioEncoding>(expected.GetProperty("encoding").GetString()!), start.MediaFormat.Encoding);
                Assert.Equal(expected.GetProperty("sampleRate").GetInt32(), start.MediaFormat.SampleRate);
                Assert.Equal(expected.GetProperty("channels").GetInt32(), start.MediaFormat.ChannelCount);
                break;
        }
    }

    private static void AssertWrite(TwilioProtocol protocol, JsonElement step)
    {
        var buffer = new ArrayBufferWriter<byte>();
        string write = step.GetProperty("write").GetString()!;
        if (step.TryGetProperty("expectedError", out _))
        {
            Assert.Throws<InvalidOperationException>(() => protocol.WriteMedia(Convert.FromHexString(step.GetProperty("payloadHex").GetString()!), buffer));
            return;
        }

        bool written;
        WebSocketMessageType type;
        switch (write)
        {
            case "media":
                type = protocol.WriteMedia(Convert.FromHexString(step.GetProperty("payloadHex").GetString()!), buffer);
                written = true;
                break;
            case "mark":
                written = protocol.TryWriteMark(step.GetProperty("markName").GetString(), buffer, out type);
                break;
            case "clear":
                written = protocol.TryWriteClear(buffer, out type);
                break;
            case "hangup":
                written = protocol.TryWriteHangUp(buffer, out type);
                break;
            default:
                throw new InvalidOperationException($"Unknown write '{write}'.");
        }

        string? expected = step.GetProperty("expectedRaw").GetString();
        if (expected is null)
        {
            Assert.False(written);
            Assert.Equal(0, buffer.WrittenCount);
            return;
        }

        Assert.True(written);
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal(expected, Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static long? OptionalLong(JsonElement element, string name) =>
        element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : element.GetProperty(name).GetInt64();

    private static byte[] MessageBytes(JsonElement fixture) =>
        fixture.TryGetProperty("raw", out JsonElement raw)
            ? Encoding.UTF8.GetBytes(raw.GetString()!)
            : Serialize(fixture.GetProperty("message"));

    private static byte[] Serialize(JsonElement message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            message.WriteTo(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static JsonElement Find(string name) =>
        Document.Value.RootElement.GetProperty("fixtures").EnumerateArray().Single(fixture => fixture.GetProperty("name").GetString() == name);

    private static int CountOf(string kind, string prefix = "") =>
        Document.Value.RootElement.GetProperty("fixtures").EnumerateArray()
            .Count(fixture => fixture.GetProperty("kind").GetString() == kind && fixture.GetProperty("name").GetString()!.StartsWith(prefix, StringComparison.Ordinal));

    private static TheoryData<string> Names(string kind)
    {
        var names = new TheoryData<string>();
        foreach (JsonElement fixture in Document.Value.RootElement.GetProperty("fixtures").EnumerateArray())
        {
            if (fixture.GetProperty("kind").GetString() == kind)
            {
                names.Add(fixture.GetProperty("name").GetString()!);
            }
        }

        return names;
    }
}
