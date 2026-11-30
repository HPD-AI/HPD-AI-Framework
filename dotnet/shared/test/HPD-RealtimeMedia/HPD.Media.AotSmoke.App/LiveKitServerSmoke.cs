#nullable enable

using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;

/// <summary>
/// The LiveKit server API block of the AOT smoke app: the Twirp client against an in-process server (an
/// <see cref="HttpMessageHandler"/>): protobuf requests and answers, the admin token's signature and grants, a Twirp error body
/// decoded by the source-generated JSON context, a retried <c>unavailable</c>, a SIP call, and a user token.
/// </summary>
internal static class LiveKitServerSmoke
{
    private const string Key = "APIsmoke";
    private const string Secret = "smoke-secret-of-thirty-two-characters!";

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        var server = new SmokeTwirpServer();
        using var client = new LiveKitServerClient(new LiveKitServerOptions
        {
            Url = new Uri("wss://livekit.smoke.test/prefix"),
            ApiKey = Key,
            ApiSecret = Secret,
            HttpClient = () => new HttpClient(server, disposeHandler: false),
            RetryDelay = TimeSpan.FromMilliseconds(1)
        });

        LiveKitRoomInfo room = await client.CreateRoomAsync(new LiveKitCreateRoom { Name = "smoke", EmptyTimeout = TimeSpan.FromMinutes(1) });
        Require(room.Name == "smoke" && room.EmptyTimeout == 60, "LiveKit CreateRoom did not round-trip the room.");
        Require(server.LastPath == "/prefix/twirp/livekit.RoomService/CreateRoom", "LiveKit server API path is wrong: " + server.LastPath);
        Require(server.LastClaims!.RootElement.GetProperty("video").GetProperty("roomCreate").GetBoolean(), "LiveKit admin token lacks roomCreate.");

        IReadOnlyList<LiveKitParticipantInfo> participants = await client.ListParticipantsAsync("smoke");
        Require(participants.Single().Kind == LiveKitParticipantKind.Sip && participants[0].Attributes["sip.callStatus"] == "active", "LiveKit ListParticipants lost the SIP participant.");
        Require(server.LastClaims!.RootElement.GetProperty("video").GetProperty("room").GetString() == "smoke", "LiveKit admin token names the wrong room.");

        try
        {
            await client.GetParticipantAsync("smoke", "nobody");
            Require(false, "LiveKit GetParticipant of a missing participant did not fail.");
        }
        catch (LiveKitServerException exception)
        {
            Require(exception.IsNotFound && exception.ServerMessage == "participant does not exist" && exception.Metadata["k"] == "v", "LiveKit Twirp error was not decoded.");
        }

        server.FailNext = 2;
        IReadOnlyList<LiveKitRoomInfo> rooms = await client.ListRoomsAsync();
        Require(rooms.Count == 1 && server.Requests == 6, $"LiveKit ListRooms was not retried after unavailable ({server.Requests} requests).");

        LiveKitSipParticipant sip = await client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant
        {
            TrunkId = "ST_smoke",
            CallTo = "+15551234567",
            Room = "smoke",
            ParticipantIdentity = "sip-smoke",
            RingingTimeout = TimeSpan.FromSeconds(30)
        });
        Require(sip.SipCallId == "SCL_smoke" && sip.ParticipantIdentity == "sip-smoke", "LiveKit CreateSIPParticipant did not round-trip.");
        Require(server.LastClaims!.RootElement.GetProperty("sip").GetProperty("call").GetBoolean(), "LiveKit SIP token lacks sip.call.");

        string user = client.CreateToken(new LiveKitTokenRequest { Identity = "user-1", Room = "smoke", TimeToLive = TimeSpan.FromHours(1) });
        using JsonDocument claims = JsonDocument.Parse(Base64Url.DecodeFromChars(user.Split('.')[1]));
        Require(claims.RootElement.GetProperty("sub").GetString() == "user-1" && claims.RootElement.GetProperty("video").GetProperty("roomJoin").GetBoolean(), "LiveKit user token is wrong.");
        Console.WriteLine("LiveKit server API smoke passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>The server API's side: verifies each token's signature, decodes the request, answers in protobuf or a Twirp error.</summary>
    private sealed class SmokeTwirpServer : HttpMessageHandler
    {
        public string? LastPath { get; private set; }

        public JsonDocument? LastClaims { get; private set; }

        public int Requests { get; private set; }

        public int FailNext { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastPath = request.RequestUri!.AbsolutePath;
            string token = request.Headers.Authorization!.Parameter!;
            string[] parts = token.Split('.');
            byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(parts[2])))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("invalid token") };
            }

            LastClaims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            string method = LastPath[(LastPath.LastIndexOf('/') + 1)..];
            if (FailNext > 0)
            {
                FailNext--;
                return Error(HttpStatusCode.ServiceUnavailable, "unavailable", "node draining");
            }

            switch (method)
            {
                case "CreateRoom":
                    CreateRoomRequest create = CreateRoomRequest.Parse(body);
                    return Ok(new Room { Sid = "RM_smoke", Name = create.Name, EmptyTimeout = create.EmptyTimeout });
                case "ListRooms":
                    var list = new ListRoomsResponse();
                    list.Rooms.Add(new Room { Sid = "RM_smoke", Name = "smoke" });
                    return Ok(list);
                case "ListParticipants":
                    var participants = new ListParticipantsResponse();
                    var sip = new ParticipantInfo { Sid = "PA_s", Identity = "sip-1", Kind = ParticipantInfo.Types.Kind.Sip };
                    sip.Attributes["sip.callStatus"] = "active";
                    participants.Participants.Add(sip);
                    return Ok(participants);
                case "GetParticipant":
                    return Error(HttpStatusCode.NotFound, "not_found", "participant does not exist");
                case "CreateSIPParticipant":
                    CreateSIPParticipantRequest dial = CreateSIPParticipantRequest.Parse(body);
                    return dial.RingingTimeout?.Seconds == 30 && dial.SipTrunkId == "ST_smoke"
                        ? Ok(new SIPParticipantInfo { ParticipantId = "PA_x", ParticipantIdentity = dial.ParticipantIdentity, RoomName = dial.RoomName, SipCallId = "SCL_smoke" })
                        : Error(HttpStatusCode.BadRequest, "invalid_argument", "unexpected request");
                default:
                    return Error(HttpStatusCode.NotFound, "bad_route", "no handler");
            }
        }

        private static HttpResponseMessage Ok(IProtoMessage message)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(message.ToByteArray()) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
            return response;
        }

        private static HttpResponseMessage Error(HttpStatusCode status, string code, string message)
        {
            string json = "{\"code\":\"" + code + "\",\"msg\":\"" + message + "\",\"meta\":{\"k\":\"v\"}}";
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return response;
        }
    }
}
