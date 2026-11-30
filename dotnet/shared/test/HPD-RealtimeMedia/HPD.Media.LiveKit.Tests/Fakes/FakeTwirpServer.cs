#nullable enable

using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests.Fakes;

/// <summary>One server API request the fake received: the route, the decoded token, and the protobuf body.</summary>
internal sealed record TwirpCall(string Service, string Method, string Path, string? ContentType, string? Token, byte[] Body)
{
    /// <summary>Gets <c>Service/Method</c> without the package, such as <c>RoomService/CreateRoom</c>.</summary>
    public string Name => Service["livekit.".Length..] + "/" + Method;

    /// <summary>Decodes the protobuf request body.</summary>
    public T Decode<T>()
        where T : IProtoMessage<T> => T.Parse(Body);

    /// <summary>Gets the token's claims (unverified), or an empty object without a token.</summary>
    public JsonElement Claims => Token is null
        ? JsonDocument.Parse("{}").RootElement
        : JsonDocument.Parse(Base64Url.DecodeFromChars(Token.Split('.')[1])).RootElement.Clone();

    /// <summary>Gets a grant flag of the token (<c>video.roomAdmin</c>, <c>sip.call</c>), false when absent.</summary>
    public bool Grant(string section, string name) =>
        Claims.TryGetProperty(section, out JsonElement grant) && grant.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    /// <summary>Gets the token's <c>video.room</c>, or null.</summary>
    public string? GrantRoom => Claims.TryGetProperty("video", out JsonElement video) && video.TryGetProperty("room", out JsonElement room) ? room.GetString() : null;
}

/// <summary>
/// An in-process LiveKit server API for tests, as an <see cref="HttpMessageHandler"/>: it routes <c>POST /twirp/livekit.*</c>
/// like the server, verifies the bearer token's signature and grants as livekit's <c>auth.go</c> does (401 plain text for a
/// bad token, Twirp <c>unauthenticated</c> / <c>permission_denied</c> for a missing grant), decodes the protobuf requests,
/// and answers from an in-memory model of rooms and participants. <see cref="Respond"/> overrides any answer.
/// </summary>
internal sealed class FakeTwirpServer : HttpMessageHandler
{
    public const string ApiKey = "APItest";
    public const string ApiSecret = "test-secret-of-at-least-thirty-two-characters";

    private readonly object gate = new();
    private readonly Dictionary<string, Room> rooms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, ParticipantInfo>> participants = new(StringComparer.Ordinal);
    private int sequence;

    /// <summary>Gets every request, in arrival order.</summary>
    public ConcurrentQueue<TwirpCall> Calls { get; } = new();

    /// <summary>
    /// Gets or sets an override: return a response to answer a request with it, or null to answer from the model. It runs
    /// before the token check, so it can also stand in for transport failures (throw <see cref="HttpRequestException"/>).
    /// </summary>
    public Func<TwirpCall, CancellationToken, Task<HttpResponseMessage?>>? Respond { get; set; }

    /// <summary>Gets an <see cref="HttpClient"/> over this handler that does not dispose it.</summary>
    public HttpClient Client() => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Gets the requests of one method.</summary>
    public IReadOnlyList<TwirpCall> CallsTo(string method) => [.. Calls.Where(call => call.Method == method)];

    /// <summary>Gets the names of the rooms the model holds.</summary>
    public IReadOnlyCollection<string> RoomNames
    {
        get
        {
            lock (gate)
            {
                return [.. rooms.Keys];
            }
        }
    }

    /// <summary>Puts a room into the model.</summary>
    public void AddRoom(string name)
    {
        lock (gate)
        {
            rooms[name] = NewRoom(name, 0);
            participants.TryAdd(name, new Dictionary<string, ParticipantInfo>(StringComparer.Ordinal));
        }
    }

    /// <summary>Puts a participant into a room of the model (creating the room).</summary>
    public void AddParticipant(string room, ParticipantInfo participant)
    {
        lock (gate)
        {
            if (!rooms.ContainsKey(room))
            {
                rooms[room] = NewRoom(room, 0);
            }

            if (!participants.TryGetValue(room, out Dictionary<string, ParticipantInfo>? members))
            {
                participants[room] = members = new Dictionary<string, ParticipantInfo>(StringComparer.Ordinal);
            }

            members[participant.Identity] = participant;
        }
    }

    /// <summary>Gets whether a participant is in a room of the model.</summary>
    public bool HasParticipant(string room, string identity)
    {
        lock (gate)
        {
            return participants.TryGetValue(room, out Dictionary<string, ParticipantInfo>? members) && members.ContainsKey(identity);
        }
    }

    /// <summary>A Twirp error answer.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string code, string message, IReadOnlyDictionary<string, string>? meta = null)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("code", code);
            json.WriteString("msg", message);
            if (meta is not null)
            {
                json.WriteStartObject("meta");
                foreach ((string key, string value) in meta)
                {
                    json.WriteString(key, value);
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(buffer.ToArray()) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return response;
    }

    /// <summary>A protobuf answer.</summary>
    public static HttpResponseMessage Ok(IProtoMessage message)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(message.ToByteArray()) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
        return response;
    }

    /// <summary>A plain-text answer, as the server's authentication middleware writes.</summary>
    public static HttpResponseMessage Text(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        string? token = request.Headers.Authorization is { Scheme: "Bearer" } auth ? auth.Parameter : null;
        int twirp = path.IndexOf("/twirp/", StringComparison.Ordinal);
        if (request.Method != HttpMethod.Post || twirp < 0)
        {
            return Text(HttpStatusCode.NotFound, "404 page not found");
        }

        string[] route = path[(twirp + "/twirp/".Length)..].Split('/');
        var call = new TwirpCall(route[0], route.Length > 1 ? route[1] : "", path, request.Content?.Headers.ContentType?.MediaType, token, body);
        Calls.Enqueue(call);
        if (Respond is { } respond && await respond(call, cancellationToken) is { } overridden)
        {
            return overridden;
        }

        if (call.ContentType != "application/protobuf")
        {
            return Error(HttpStatusCode.NotFound, "bad_route", "unexpected Content-Type: " + call.ContentType);
        }

        if (token is null || !Verify(token))
        {
            return Text(HttpStatusCode.Unauthorized, "invalid authorization token");
        }

        return Answer(call);
    }

    private HttpResponseMessage Answer(TwirpCall call)
    {
        lock (gate)
        {
            switch (call.Service + "/" + call.Method)
            {
                case "livekit.RoomService/CreateRoom":
                {
                    if (!call.Grant("video", "roomCreate"))
                    {
                        return Unauthenticated();
                    }

                    CreateRoomRequest request = call.Decode<CreateRoomRequest>();
                    if (!rooms.TryGetValue(request.Name, out Room? room))
                    {
                        room = NewRoom(request.Name, request.EmptyTimeout);
                        room.DepartureTimeout = request.DepartureTimeout;
                        room.MaxParticipants = request.MaxParticipants;
                        room.Metadata = request.Metadata;
                        rooms[request.Name] = room;
                        participants[request.Name] = new Dictionary<string, ParticipantInfo>(StringComparer.Ordinal);
                    }

                    return Ok(room);
                }

                case "livekit.RoomService/ListRooms":
                {
                    if (!call.Grant("video", "roomList"))
                    {
                        return PermissionDenied();
                    }

                    ListRoomsRequest request = call.Decode<ListRoomsRequest>();
                    var response = new ListRoomsResponse();
                    response.Rooms.AddRange(rooms.Values.Where(room => request.Names.Count == 0 || request.Names.Contains(room.Name)));
                    return Ok(response);
                }

                case "livekit.RoomService/DeleteRoom":
                {
                    if (!call.Grant("video", "roomCreate"))
                    {
                        return Unauthenticated();
                    }

                    DeleteRoomRequest request = call.Decode<DeleteRoomRequest>();
                    if (!rooms.Remove(request.Room))
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "requested room does not exist");
                    }

                    participants.Remove(request.Room);
                    return Ok(new DeleteRoomResponse());
                }

                case "livekit.RoomService/ListParticipants":
                {
                    ListParticipantsRequest request = call.Decode<ListParticipantsRequest>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    var response = new ListParticipantsResponse();
                    if (participants.TryGetValue(request.Room, out Dictionary<string, ParticipantInfo>? members))
                    {
                        response.Participants.AddRange(members.Values);
                    }

                    return Ok(response);
                }

                case "livekit.RoomService/GetParticipant":
                case "livekit.RoomService/RemoveParticipant":
                {
                    RoomParticipantIdentity request = call.Decode<RoomParticipantIdentity>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    if (!participants.TryGetValue(request.Room, out Dictionary<string, ParticipantInfo>? members) ||
                        !members.TryGetValue(request.Identity, out ParticipantInfo? found))
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "participant does not exist");
                    }

                    if (call.Method == "GetParticipant")
                    {
                        return Ok(found);
                    }

                    members.Remove(request.Identity);
                    return Ok(new RemoveParticipantResponse());
                }

                case "livekit.RoomService/UpdateParticipant":
                {
                    UpdateParticipantRequest request = call.Decode<UpdateParticipantRequest>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    if (!participants.TryGetValue(request.Room, out Dictionary<string, ParticipantInfo>? members) ||
                        !members.TryGetValue(request.Identity, out ParticipantInfo? found))
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "participant does not exist");
                    }

                    if (request.Name.Length > 0)
                    {
                        found.Name = request.Name;
                    }

                    if (request.Metadata.Length > 0)
                    {
                        found.Metadata = request.Metadata;
                    }

                    foreach ((string key, string value) in request.Attributes)
                    {
                        if (value.Length == 0)
                        {
                            found.Attributes.Remove(key);
                        }
                        else
                        {
                            found.Attributes[key] = value;
                        }
                    }

                    found.Version++;
                    return Ok(found);
                }

                case "livekit.RoomService/MutePublishedTrack":
                {
                    MuteRoomTrackRequest request = call.Decode<MuteRoomTrackRequest>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    TrackInfo? track = participants.GetValueOrDefault(request.Room)?.GetValueOrDefault(request.Identity)?.Tracks.FirstOrDefault(t => t.Sid == request.TrackSid);
                    if (track is null)
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "track is not found");
                    }

                    track.Muted = request.Muted;
                    return Ok(new MuteRoomTrackResponse { Track = track });
                }

                case "livekit.RoomService/UpdateSubscriptions":
                    return IsAdmin(call, call.Decode<UpdateSubscriptionsRequest>().Room) ? Ok(new UpdateSubscriptionsResponse()) : PermissionDenied();

                case "livekit.RoomService/SendData":
                {
                    SendDataRequest request = call.Decode<SendDataRequest>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    return request.Nonce.Length is 0 or 16
                        ? Ok(new SendDataResponse())
                        : Error(HttpStatusCode.BadRequest, "invalid_argument", "nonce should be 16-bytes or not present");
                }

                case "livekit.RoomService/UpdateRoomMetadata":
                {
                    UpdateRoomMetadataRequest request = call.Decode<UpdateRoomMetadataRequest>();
                    if (!IsAdmin(call, request.Room))
                    {
                        return PermissionDenied();
                    }

                    if (!rooms.TryGetValue(request.Room, out Room? room))
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "requested room does not exist");
                    }

                    room.Metadata = request.Metadata;
                    return Ok(room);
                }

                case "livekit.SIP/CreateSIPParticipant":
                {
                    if (!call.Grant("sip", "call"))
                    {
                        return Unauthenticated();
                    }

                    CreateSIPParticipantRequest request = call.Decode<CreateSIPParticipantRequest>();
                    int n = ++sequence;
                    string identity = request.ParticipantIdentity.Length > 0 ? request.ParticipantIdentity : "sip_" + request.SipCallTo;
                    var info = new ParticipantInfo
                    {
                        Sid = "PA_sip" + n,
                        Identity = identity,
                        Kind = ParticipantInfo.Types.Kind.Sip,
                        State = ParticipantInfo.Types.State.Active
                    };
                    info.Attributes["sip.callID"] = "SCL_" + n;
                    info.Attributes["sip.callStatus"] = "dialing";
                    info.Attributes["sip.phoneNumber"] = request.SipCallTo;
                    foreach ((string key, string value) in request.ParticipantAttributes)
                    {
                        info.Attributes[key] = value;
                    }

                    if (!participants.TryGetValue(request.RoomName, out Dictionary<string, ParticipantInfo>? members))
                    {
                        participants[request.RoomName] = members = new Dictionary<string, ParticipantInfo>(StringComparer.Ordinal);
                    }

                    members[identity] = info;
                    return Ok(new SIPParticipantInfo { ParticipantId = info.Sid, ParticipantIdentity = identity, RoomName = request.RoomName, SipCallId = "SCL_" + n });
                }

                case "livekit.SIP/TransferSIPParticipant":
                {
                    TransferSIPParticipantRequest request = call.Decode<TransferSIPParticipantRequest>();
                    if (!call.Grant("sip", "call") || !IsAdmin(call, request.RoomName))
                    {
                        return Unauthenticated();
                    }

                    if (participants.GetValueOrDefault(request.RoomName)?.GetValueOrDefault(request.ParticipantIdentity) is not { } found)
                    {
                        return Error(HttpStatusCode.NotFound, "not_found", "participant does not exist");
                    }

                    return found.Attributes.ContainsKey("sip.callID")
                        ? Ok(new TransferSIPParticipantResponse { TransferId = "TR_x", Status = SIPTransferStatus.StsTransferSuccessful, Reason = SIPTransferReason.StrCompleted })
                        : Error(HttpStatusCode.BadRequest, "invalid_argument", "no SIP session associated with participant");
                }

                default:
                    return Error(HttpStatusCode.NotFound, "bad_route", "no handler for path " + call.Path);
            }
        }
    }

    private static bool IsAdmin(TwirpCall call, string room) => call.Grant("video", "roomAdmin") && call.GrantRoom == room;

    private static HttpResponseMessage Unauthenticated() => Error(HttpStatusCode.Unauthorized, "unauthenticated", "permissions denied");

    private static HttpResponseMessage PermissionDenied() => Error(HttpStatusCode.Forbidden, "permission_denied", "permissions denied");

    private static Room NewRoom(string name, uint emptyTimeout) => new()
    {
        Sid = "RM_" + name,
        Name = name,
        EmptyTimeout = emptyTimeout,
        CreationTime = 1_700_000_000
    };

    /// <summary>Verifies the token as the server does: HS256 with the secret of its issuer, and within <c>nbf</c>..<c>exp</c>.</summary>
    private static bool Verify(string token)
    {
        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiSecret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
        if (!CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(parts[2])))
        {
            return false;
        }

        using JsonDocument claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        return claims.RootElement.GetProperty("iss").GetString() == ApiKey;
    }
}
