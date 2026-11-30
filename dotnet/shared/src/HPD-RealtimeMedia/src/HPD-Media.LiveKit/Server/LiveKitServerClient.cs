using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Media.LiveKit.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.LiveKit;

/// <summary>
/// The LiveKit server API (design T-S9 section 6.6): RoomService (rooms, participants, tracks, data) and SIP (placing and
/// transferring phone calls), over Twirp with protobuf bodies (<c>POST {url}/twirp/livekit.{Service}/{Method}</c>, content
/// type <c>application/protobuf</c>), and access tokens for users (<see cref="CreateToken"/>). Thread safe; one instance per
/// server is enough.
/// </summary>
/// <remarks>
/// <para>
/// Each request carries a short-lived admin token with only the grants its method needs (<c>roomCreate</c>,
/// <c>roomList</c>, <c>roomAdmin</c> of the one room, <c>sip.call</c>): ten minutes long, cached per grant set and reused
/// until a minute before it expires.
/// </para>
/// <para>
/// A failed call throws <see cref="LiveKitServerException"/> with the server's Twirp code. Idempotent methods (creating a
/// room, which returns the room when it exists; listing; reading; updating a participant, a track, the subscriptions, the
/// room metadata; sending data, which the server deduplicates by its nonce) are retried when the server is unavailable or
/// cannot be reached, up to <see cref="LiveKitServerOptions.MaxAttempts"/> attempts with a growing back-off. Deleting a room,
/// removing a participant, and placing or transferring a SIP call are attempted once: a retry could act twice, or report
/// <c>not_found</c> for an action that succeeded.
/// </para>
/// <para>
/// Every call is a <c>livekit.server</c> activity and counts in <c>hpd.livekit.server.requests</c> and
/// <c>hpd.livekit.server.duration</c>; failures log event 5497. Tokens, the API secret and data payloads are never logged.
/// </para>
/// </remarks>
public sealed class LiveKitServerClient : IDisposable
{
    private const string RoomService = "livekit.RoomService";
    private const string SipService = "livekit.SIP";
    private const int MaxResponseBytes = 32 * 1024 * 1024;
    private const int MaxErrorTextLength = 512;

    /// <summary>How long the server waits for a SIP participant to join before it answers CreateSIPParticipant.</summary>
    private static readonly TimeSpan SipJoinWait = TimeSpan.FromSeconds(30);

    /// <summary>How long the server waits for an answer with <c>wait_until_answered</c>.</summary>
    private static readonly TimeSpan SipAnswerWait = TimeSpan.FromSeconds(80);

    /// <summary>The server's transfer timeout when the request sets no ringing timeout.</summary>
    private static readonly TimeSpan TransferDefaultWait = TimeSpan.FromSeconds(30);

    /// <summary>How much longer than the server this client waits for a SIP answer.</summary>
    private static readonly TimeSpan ServerSlack = TimeSpan.FromSeconds(10);

    private readonly LiveKitServerOptions options;
    private readonly LiveKitApiCredentials credentials;
    private readonly LiveKitServerTokens tokens;
    private readonly HttpClient? ownedClient;
    private readonly Func<HttpClient> client;
    private readonly ILogger logger;
    private readonly LiveKitMetrics metrics;
    private readonly string baseUrl;
    private volatile bool disposed;

    /// <summary>Initializes a new instance of the <see cref="LiveKitServerClient"/> class.</summary>
    /// <param name="options">The server, credentials, timeouts and retries.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public LiveKitServerClient(LiveKitServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        credentials = new LiveKitApiCredentials(options.ApiKey, options.ApiSecret);
        tokens = new LiveKitServerTokens(credentials, options.TimeProvider);
        if (options.HttpClient is { } factory)
        {
            client = factory;
        }
        else
        {
            ownedClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            HttpClient owned = ownedClient;
            client = () => owned;
        }

        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(LiveKitLog.ServerCategory);
        metrics = LiveKitMetrics.Get(options.MeterFactory);
        baseUrl = HttpBase(options.Url);
    }

    /// <summary>Gets the options.</summary>
    public LiveKitServerOptions Options => options;

    /// <summary>Gets the number of admin tokens cached now (one per grant set in use); for tests and diagnostics.</summary>
    internal int CachedTokens => tokens.Count;

    // ---- tokens ----

    /// <summary>
    /// Mints an access token a user joins a room with: the identity, the room, what the participant may do, and how long the
    /// token is valid, signed with the API secret.
    /// </summary>
    /// <param name="request">The token's identity, room, permissions and lifetime.</param>
    /// <returns>The token (a JWT). A secret of the user's: pass it to them, never log it.</returns>
    /// <exception cref="ArgumentException">The request is invalid; the message names the member.</exception>
    public string CreateToken(LiveKitTokenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Identity, "request.Identity");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Room, "request.Room");
        return LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions
        {
            Identity = request.Identity,
            Name = request.Name,
            Kind = request.Kind,
            Metadata = request.Metadata,
            Attributes = request.Attributes,
            TimeToLive = request.TimeToLive,
            Video = new LiveKitVideoGrant
            {
                RoomJoin = true,
                Room = request.Room,
                CanPublish = request.CanPublish,
                CanSubscribe = request.CanSubscribe,
                CanPublishData = request.CanPublishData,
                CanUpdateOwnMetadata = request.CanUpdateOwnMetadata,
                CanPublishSources = request.CanPublishSources,
                Hidden = request.Hidden
            }
        }, options.TimeProvider);
    }

    // ---- RoomService ----

    /// <summary>Creates a room, or returns it when it exists (RoomService <c>CreateRoom</c>, grant <c>roomCreate</c>).</summary>
    /// <param name="room">The room to create.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The room.</returns>
    /// <exception cref="ArgumentException">A value is invalid.</exception>
    /// <exception cref="LiveKitServerException">The server refused the call or could not be reached.</exception>
    public async Task<LiveKitRoomInfo> CreateRoomAsync(LiveKitCreateRoom room, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentException.ThrowIfNullOrWhiteSpace(room.Name, "room.Name");
        var request = new CreateRoomRequest
        {
            Name = room.Name,
            EmptyTimeout = Seconds(room.EmptyTimeout, "room.EmptyTimeout"),
            DepartureTimeout = Seconds(room.DepartureTimeout, "room.DepartureTimeout"),
            MaxParticipants = room.MaxParticipants is { } max ? (uint)CheckNonNegative(max, "room.MaxParticipants") : 0,
            Metadata = room.Metadata ?? "",
            MinPlayoutDelay = Milliseconds(room.MinPlayoutDelay, "room.MinPlayoutDelay"),
            MaxPlayoutDelay = Milliseconds(room.MaxPlayoutDelay, "room.MaxPlayoutDelay"),
            SyncStreams = room.SyncStreams,
            NodeId = room.NodeId ?? ""
        };
        Room created = await CallAsync<Room>(RoomService, "CreateRoom", request, LiveKitServerGrant.Create, idempotent: true, room.Name, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        return LiveKitModelMapping.ToRoomInfo(created);
    }

    /// <summary>Deletes a room, disconnecting everyone in it (RoomService <c>DeleteRoom</c>, grant <c>roomCreate</c>).</summary>
    /// <param name="room">The room name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="LiveKitServerException">The room does not exist (<see cref="LiveKitServerException.IsNotFound"/>), or the server refused the call or could not be reached.</exception>
    public async Task DeleteRoomAsync(string room, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        await CallAsync<DeleteRoomResponse>(RoomService, "DeleteRoom", new DeleteRoomRequest { Room = room }, LiveKitServerGrant.Create, idempotent: false, room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the active rooms, or the ones named (RoomService <c>ListRooms</c>, grant <c>roomList</c>).</summary>
    /// <param name="names">The rooms to list, or null (or empty) for every active room.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The rooms; a named room that is not active is not listed.</returns>
    /// <exception cref="LiveKitServerException">The server refused the call or could not be reached.</exception>
    public async Task<IReadOnlyList<LiveKitRoomInfo>> ListRoomsAsync(IReadOnlyList<string>? names = null, CancellationToken cancellationToken = default)
    {
        var request = new ListRoomsRequest();
        if (names is not null)
        {
            foreach (string name in names)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(names));
                request.Names.Add(name);
            }
        }

        ListRoomsResponse response = await CallAsync<ListRoomsResponse>(RoomService, "ListRooms", request, LiveKitServerGrant.List, idempotent: true, null, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        var rooms = new LiveKitRoomInfo[response.Rooms.Count];
        for (int i = 0; i < rooms.Length; i++)
        {
            rooms[i] = LiveKitModelMapping.ToRoomInfo(response.Rooms[i]);
        }

        return rooms;
    }

    /// <summary>Lists the participants of a room (RoomService <c>ListParticipants</c>, grant <c>roomAdmin</c> of the room).</summary>
    /// <param name="room">The room name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The participants.</returns>
    /// <exception cref="LiveKitServerException">The server refused the call or could not be reached.</exception>
    public async Task<IReadOnlyList<LiveKitParticipantInfo>> ListParticipantsAsync(string room, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ListParticipantsResponse response = await CallAsync<ListParticipantsResponse>(
            RoomService, "ListParticipants", new ListParticipantsRequest { Room = room }, LiveKitServerGrant.Admin(room), idempotent: true, room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        var participants = new LiveKitParticipantInfo[response.Participants.Count];
        for (int i = 0; i < participants.Length; i++)
        {
            participants[i] = LiveKitModelMapping.ToParticipantInfo(response.Participants[i]);
        }

        return participants;
    }

    /// <summary>Gets one participant of a room (RoomService <c>GetParticipant</c>, grant <c>roomAdmin</c> of the room).</summary>
    /// <param name="room">The room name.</param>
    /// <param name="identity">The participant's identity.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The participant.</returns>
    /// <exception cref="LiveKitServerException">The participant is not in the room (<see cref="LiveKitServerException.IsNotFound"/>), or the server refused the call or could not be reached.</exception>
    public async Task<LiveKitParticipantInfo> GetParticipantAsync(string room, string identity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        ParticipantInfo info = await CallAsync<ParticipantInfo>(
            RoomService, "GetParticipant", new RoomParticipantIdentity { Room = room, Identity = identity }, LiveKitServerGrant.Admin(room), idempotent: true, room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        return LiveKitModelMapping.ToParticipantInfo(info);
    }

    /// <summary>
    /// Removes a participant from a room (RoomService <c>RemoveParticipant</c>, grant <c>roomAdmin</c> of the room). Removing a
    /// SIP participant hangs up its phone leg.
    /// </summary>
    /// <param name="room">The room name.</param>
    /// <param name="identity">The participant's identity.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="LiveKitServerException">The participant is not in the room (<see cref="LiveKitServerException.IsNotFound"/>), or the server refused the call or could not be reached.</exception>
    public async Task RemoveParticipantAsync(string room, string identity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        await CallAsync<RemoveParticipantResponse>(
            RoomService, "RemoveParticipant", new RoomParticipantIdentity { Room = room, Identity = identity }, LiveKitServerGrant.Admin(room), idempotent: false, room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes a participant's name, metadata, attributes or permissions; everyone in the room sees the change (RoomService
    /// <c>UpdateParticipant</c>, grant <c>roomAdmin</c> of the room).
    /// </summary>
    /// <param name="update">What to change.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The participant as it is now.</returns>
    /// <exception cref="LiveKitServerException">The participant is not in the room, or the server refused the call or could not be reached.</exception>
    public async Task<LiveKitParticipantInfo> UpdateParticipantAsync(LiveKitUpdateParticipant update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Room, "update.Room");
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Identity, "update.Identity");
        var request = new UpdateParticipantRequest
        {
            Room = update.Room,
            Identity = update.Identity,
            Name = update.Name ?? "",
            Metadata = update.Metadata ?? "",
            Permission = update.Permission is { } permission ? ToProto(permission) : null
        };
        if (update.Attributes is { } attributes)
        {
            foreach (KeyValuePair<string, string> attribute in attributes)
            {
                ArgumentException.ThrowIfNullOrEmpty(attribute.Key, "update.Attributes");
                request.Attributes[attribute.Key] = attribute.Value ?? "";
            }
        }

        ParticipantInfo info = await CallAsync<ParticipantInfo>(
            RoomService, "UpdateParticipant", request, LiveKitServerGrant.Admin(update.Room), idempotent: true, update.Room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        return LiveKitModelMapping.ToParticipantInfo(info);
    }

    /// <summary>Mutes or unmutes a participant's published track (RoomService <c>MutePublishedTrack</c>, grant <c>roomAdmin</c> of the room).</summary>
    /// <param name="room">The room name.</param>
    /// <param name="identity">The publisher's identity.</param>
    /// <param name="trackSid">The track id (<c>TR_…</c>).</param>
    /// <param name="muted">True to mute, false to unmute (the server allows unmuting only with <c>room.enable_remote_unmute</c>).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The track as it is now.</returns>
    /// <exception cref="LiveKitServerException">The participant or track does not exist, or the server refused the call or could not be reached.</exception>
    public async Task<LiveKitTrackInfo> MutePublishedTrackAsync(string room, string identity, string trackSid, bool muted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(trackSid);
        MuteRoomTrackResponse response = await CallAsync<MuteRoomTrackResponse>(
            RoomService,
            "MutePublishedTrack",
            new MuteRoomTrackRequest { Room = room, Identity = identity, TrackSid = trackSid, Muted = muted },
            LiveKitServerGrant.Admin(room),
            idempotent: true,
            room,
            options.RequestTimeout,
            cancellationToken).ConfigureAwait(false);
        return LiveKitModelMapping.ToTrackInfo(response.Track ?? new TrackInfo { Sid = trackSid, Muted = muted });
    }

    /// <summary>Subscribes a participant to tracks, or unsubscribes it (RoomService <c>UpdateSubscriptions</c>, grant <c>roomAdmin</c> of the room).</summary>
    /// <param name="update">The participant and the tracks.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="LiveKitServerException">The server refused the call or could not be reached.</exception>
    public async Task UpdateSubscriptionsAsync(LiveKitUpdateSubscriptions update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Room, "update.Room");
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Identity, "update.Identity");
        ArgumentNullException.ThrowIfNull(update.TrackSids, "update.TrackSids");
        ArgumentNullException.ThrowIfNull(update.ParticipantTracks, "update.ParticipantTracks");
        var request = new UpdateSubscriptionsRequest { Room = update.Room, Identity = update.Identity, Subscribe = update.Subscribe };
        request.TrackSids.AddRange(update.TrackSids);
        foreach (LiveKitParticipantTracks tracks in update.ParticipantTracks)
        {
            var entry = new ParticipantTracks { ParticipantSid = tracks.ParticipantSid };
            entry.TrackSids.AddRange(tracks.TrackSids);
            request.ParticipantTracks.Add(entry);
        }

        await CallAsync<UpdateSubscriptionsResponse>(
            RoomService, "UpdateSubscriptions", request, LiveKitServerGrant.Admin(update.Room), idempotent: true, update.Room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a data message into a room, to everyone or to the named identities (RoomService <c>SendData</c>, grant
    /// <c>roomAdmin</c> of the room). Receivers see it without a sender. Each message carries a random nonce, so a retry is
    /// delivered once.
    /// </summary>
    /// <param name="data">The message.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="LiveKitServerException">The server refused the call or could not be reached.</exception>
    public async Task SendDataAsync(LiveKitSendData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(data.Room, "data.Room");
        byte[] nonce = new byte[16];
        RandomNumberGenerator.Fill(nonce);
        var request = new SendDataRequest
        {
            Room = data.Room,
            Data = data.Data,
            Kind = data.Reliable ? DataPacket.Types.Kind.Reliable : DataPacket.Types.Kind.Lossy,
            Topic = data.Topic,
            Nonce = nonce
        };
        if (data.DestinationIdentities is { } destinations)
        {
            foreach (string identity in destinations)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(identity, "data.DestinationIdentities");
                request.DestinationIdentities.Add(identity);
            }
        }

        await CallAsync<SendDataResponse>(RoomService, "SendData", request, LiveKitServerGrant.Admin(data.Room), idempotent: true, data.Room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets a room's metadata; everyone in the room sees the change (RoomService <c>UpdateRoomMetadata</c>, grant <c>roomAdmin</c> of the room).</summary>
    /// <param name="room">The room name.</param>
    /// <param name="metadata">The metadata.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The room as it is now.</returns>
    /// <exception cref="LiveKitServerException">The room does not exist, or the server refused the call or could not be reached.</exception>
    public async Task<LiveKitRoomInfo> UpdateRoomMetadataAsync(string room, string metadata, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ArgumentNullException.ThrowIfNull(metadata);
        Room updated = await CallAsync<Room>(
            RoomService, "UpdateRoomMetadata", new UpdateRoomMetadataRequest { Room = room, Metadata = metadata }, LiveKitServerGrant.Admin(room), idempotent: true, room, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        return LiveKitModelMapping.ToRoomInfo(updated);
    }

    // ---- SIP ----

    /// <summary>
    /// Places a phone call through a LiveKit SIP outbound trunk; the phone leg joins the room as a SIP participant (SIP
    /// <c>CreateSIPParticipant</c>, grant <c>sip.call</c>). Attempted once. Without
    /// <see cref="LiveKitCreateSipParticipant.WaitUntilAnswered"/> the server answers once the participant joined, and the
    /// call's progress shows in its <c>sip.callStatus</c> attribute (<c>dialing</c>, <c>ringing</c>, <c>active</c>).
    /// </summary>
    /// <param name="call">The call to place.</param>
    /// <param name="cancellationToken">Stops waiting; the call may still be placed.</param>
    /// <returns>The SIP participant.</returns>
    /// <exception cref="LiveKitServerException">
    /// The trunk does not exist (<see cref="LiveKitServerException.IsNotFound"/>), the API key lacks the SIP grant, SIP is not
    /// connected to the server (<see cref="LiveKitServerErrorCode.Internal"/>), or the server could not be reached.
    /// </exception>
    public async Task<LiveKitSipParticipant> CreateSipParticipantAsync(LiveKitCreateSipParticipant call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentException.ThrowIfNullOrWhiteSpace(call.TrunkId, "call.TrunkId");
        ArgumentException.ThrowIfNullOrWhiteSpace(call.CallTo, "call.CallTo");
        ArgumentException.ThrowIfNullOrWhiteSpace(call.Room, "call.Room");
        if (!Enum.IsDefined(call.Dialtone))
        {
            throw new ArgumentOutOfRangeException("call.Dialtone", call.Dialtone, "The dial tone is not defined.");
        }

        var request = new CreateSIPParticipantRequest
        {
            SipTrunkId = call.TrunkId,
            SipCallTo = call.CallTo,
            SipNumber = call.Number ?? "",
            RoomName = call.Room,
            ParticipantIdentity = call.ParticipantIdentity ?? "",
            ParticipantName = call.ParticipantName ?? "",
            ParticipantMetadata = call.ParticipantMetadata ?? "",
            Dtmf = call.Dtmf ?? "",
            Dialtone = (SIPDialtone)call.Dialtone,
            HidePhoneNumber = call.HidePhoneNumber,
            RingingTimeout = Duration(call.RingingTimeout, "call.RingingTimeout"),
            MaxCallDuration = Duration(call.MaxCallDuration, "call.MaxCallDuration"),
            KrispEnabled = call.KrispEnabled,
            WaitUntilAnswered = call.WaitUntilAnswered,
            DisplayName = call.DisplayName
        };
        Copy(call.ParticipantAttributes, request.ParticipantAttributes, "call.ParticipantAttributes");
        Copy(call.Headers, request.Headers, "call.Headers");
        TimeSpan wait = (call.WaitUntilAnswered ? SipAnswerWait : SipJoinWait) + ServerSlack;
        SIPParticipantInfo info = await CallAsync<SIPParticipantInfo>(
            SipService, "CreateSIPParticipant", request, LiveKitServerGrant.SipCalls, idempotent: false, call.Room, Max(options.RequestTimeout, wait), cancellationToken).ConfigureAwait(false);
        return new LiveKitSipParticipant(info.ParticipantId, info.ParticipantIdentity, string.IsNullOrEmpty(info.RoomName) ? call.Room : info.RoomName, info.SipCallId);
    }

    /// <summary>
    /// Transfers a SIP participant's call (a SIP REFER) and returns once the transfer target answered (SIP
    /// <c>TransferSIPParticipant</c>, grants <c>sip.call</c> and <c>roomAdmin</c> of the room). Attempted once. LiveKit SIP
    /// then ends the phone leg in the room: the participant leaves.
    /// </summary>
    /// <param name="transfer">The participant and the target.</param>
    /// <param name="cancellationToken">Stops waiting; the transfer may still happen.</param>
    /// <returns>The completed transfer.</returns>
    /// <exception cref="LiveKitServerException">
    /// The participant is not in the room or is not a SIP participant, the target rejected the transfer or did not answer
    /// (the code follows the SIP status: busy is <see cref="LiveKitServerErrorCode.ResourceExhausted"/>, no answer
    /// <see cref="LiveKitServerErrorCode.DeadlineExceeded"/>), the API key lacks a grant, or the server could not be reached.
    /// </exception>
    public async Task<LiveKitSipTransfer> TransferSipParticipantAsync(LiveKitTransferSipParticipant transfer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentException.ThrowIfNullOrWhiteSpace(transfer.Room, "transfer.Room");
        ArgumentException.ThrowIfNullOrWhiteSpace(transfer.Identity, "transfer.Identity");
        ArgumentException.ThrowIfNullOrWhiteSpace(transfer.TransferTo, "transfer.TransferTo");
        if (!Enum.IsDefined(transfer.Dialtone))
        {
            throw new ArgumentOutOfRangeException("transfer.Dialtone", transfer.Dialtone, "The dial tone is not defined.");
        }

        var request = new TransferSIPParticipantRequest
        {
            RoomName = transfer.Room,
            ParticipantIdentity = transfer.Identity,
            TransferTo = transfer.TransferTo,
            Dialtone = (SIPDialtone)transfer.Dialtone,
            RingingTimeout = Duration(transfer.RingingTimeout, "transfer.RingingTimeout")
        };
        Copy(transfer.Headers, request.Headers, "transfer.Headers");
        TimeSpan wait = (transfer.RingingTimeout ?? TransferDefaultWait) + ServerSlack;
        TransferSIPParticipantResponse response = await CallAsync<TransferSIPParticipantResponse>(
            SipService, "TransferSIPParticipant", request, LiveKitServerGrant.SipAdmin(transfer.Room), idempotent: false, transfer.Room, Max(options.RequestTimeout, wait), cancellationToken).ConfigureAwait(false);

        // A server whose protocol predates the transfer outcome answers an empty message for a completed transfer.
        LiveKitSipTransferReason reason = response.Reason == SIPTransferReason.StrUnspecified && response.Status == SIPTransferStatus.StsTransferOngoing
            ? LiveKitSipTransferReason.Completed
            : (LiveKitSipTransferReason)response.Reason;
        return new LiveKitSipTransfer(response.TransferId, reason, response.SipStatus is { Code: not SIPStatusCode.SipStatusUnknown } status ? (int)status.Code : null);
    }

    /// <summary>Releases the HTTP client this instance created; a client from <see cref="LiveKitServerOptions.HttpClient"/> is left alone.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        ownedClient?.Dispose();
    }

    // ---- the call ----

    private async Task<TResponse> CallAsync<TResponse>(
        string service,
        string method,
        IProtoMessage request,
        LiveKitServerGrant grant,
        bool idempotent,
        string? room,
        TimeSpan attemptTimeout,
        CancellationToken cancellationToken)
        where TResponse : IProtoMessage<TResponse>
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string name = service[(service.IndexOf('.') + 1)..] + "/" + method;
        var uri = new Uri(baseUrl + "twirp/" + service + "/" + method);
        byte[] body = request.ToByteArray();
        TimeProvider time = options.TimeProvider;
        long started = time.GetTimestamp();
        using Activity? activity = LiveKitMetrics.ActivitySource.StartActivity(LiveKitMetrics.ServerActivityName, ActivityKind.Client);
        if (activity is not null)
        {
            activity.DisplayName = LiveKitMetrics.ServerActivityName + " " + name;
            activity.SetTag("rpc.system", "twirp");
            activity.SetTag("rpc.service", service);
            activity.SetTag("rpc.method", method);
            activity.SetTag("server.address", options.Url.Host);
            if (room is not null)
            {
                activity.SetTag("livekit.room", room);
            }
        }

        for (int attempt = 1; ; attempt++)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            string token = tokens.Get(grant, out bool minted);
            if (minted)
            {
                LiveKitLog.ServerTokenMinted(logger, Describe(grant), LiveKitServerTokens.TimeToLive.TotalMinutes);
            }

            LiveKitServerException failure;
            bool transport = false;
            using (var timeout = new CancellationTokenSource(attemptTimeout, time))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            {
                try
                {
                    using var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
                    message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
                    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using HttpResponseMessage response = await client().SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                    byte[] payload = await ReadBodyAsync(response, linked.Token).ConfigureAwait(false);
                    activity?.SetTag("http.response.status_code", (int)response.StatusCode);
                    if (response.IsSuccessStatusCode)
                    {
                        TResponse result;
                        try
                        {
                            result = TResponse.Parse(payload);
                        }
                        catch (FormatException exception)
                        {
                            throw Failed(new LiveKitServerException(name, LiveKitServerErrorCode.Malformed, "The server's answer could not be decoded: " + exception.Message, (int)response.StatusCode, null, exception), attempt, started, activity);
                        }

                        double elapsed = time.GetElapsedTime(started).TotalMilliseconds;
                        LiveKitLog.ServerCall(logger, name, elapsed, attempt);
                        metrics.ServerRequests.Add(1, new KeyValuePair<string, object?>("method", name), new KeyValuePair<string, object?>("outcome", "ok"));
                        metrics.ServerDuration.Record(elapsed, new KeyValuePair<string, object?>("method", name));
                        return result;
                    }

                    failure = ToException(name, response, payload);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "canceled");
                    metrics.ServerRequests.Add(1, new KeyValuePair<string, object?>("method", name), new KeyValuePair<string, object?>("outcome", "canceled"));
                    throw;
                }
                catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
                {
                    transport = true;
                    failure = new LiveKitServerException(name, LiveKitServerErrorCode.DeadlineExceeded,
                        $"No answer within {attemptTimeout.TotalSeconds:0.#} s.", null, null, exception);
                }
                catch (HttpRequestException exception)
                {
                    transport = true;
                    failure = new LiveKitServerException(name, LiveKitServerErrorCode.Unavailable,
                        "The server could not be reached: " + exception.Message, null, null, exception);
                }
                catch (IOException exception)
                {
                    transport = true;
                    failure = new LiveKitServerException(name, LiveKitServerErrorCode.Unavailable,
                        "The connection to the server failed: " + exception.Message, null, null, exception);
                }
            }

            bool retry = idempotent && attempt < options.MaxAttempts && (transport || failure.Code == LiveKitServerErrorCode.Unavailable);
            if (!retry)
            {
                throw Failed(failure, attempt, started, activity);
            }

            TimeSpan delay = RetryDelay(attempt);
            LiveKitLog.ServerCallRetry(logger, name, attempt, LiveKitServerException.CodeName(failure.Code), delay.TotalMilliseconds);
            activity?.AddEvent(new ActivityEvent("retry", tags: new ActivityTagsCollection { ["attempt"] = attempt, ["error.type"] = LiveKitServerException.CodeName(failure.Code) }));
            try
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "canceled");
                metrics.ServerRequests.Add(1, new KeyValuePair<string, object?>("method", name), new KeyValuePair<string, object?>("outcome", "canceled"));
                throw;
            }
        }
    }

    private LiveKitServerException Failed(LiveKitServerException failure, int attempts, long started, Activity? activity)
    {
        string code = LiveKitServerException.CodeName(failure.Code);
        double elapsed = options.TimeProvider.GetElapsedTime(started).TotalMilliseconds;
        LiveKitLog.ServerCallFailed(logger, failure.Method, code, failure.StatusCode, attempts, failure.ServerMessage);
        metrics.ServerRequests.Add(1, new KeyValuePair<string, object?>("method", failure.Method), new KeyValuePair<string, object?>("outcome", code));
        metrics.ServerDuration.Record(elapsed, new KeyValuePair<string, object?>("method", failure.Method));
        if (activity is not null)
        {
            activity.SetTag("error.type", code);
            activity.SetStatus(ActivityStatusCode.Error, code);
        }

        return failure;
    }

    private TimeSpan RetryDelay(int attempt)
    {
        double ticks = options.RetryDelay.Ticks * Math.Pow(4, attempt - 1);
        return TimeSpan.FromTicks((long)(ticks * (0.8 + (Random.Shared.NextDouble() * 0.4))));
    }

    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new HttpRequestException($"The server's answer is larger than {MaxResponseBytes} bytes.");
        }

        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                {
                    throw new HttpRequestException($"The server's answer is larger than {MaxResponseBytes} bytes.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    /// <summary>The exception of an error answer: the Twirp error body, or the HTTP status when the body is not one.</summary>
    internal static LiveKitServerException ToException(string method, HttpResponseMessage response, byte[] payload)
    {
        int status = (int)response.StatusCode;
        if (payload.Length > 0 && payload[0] == (byte)'{')
        {
            try
            {
                LiveKitTwirpError? error = JsonSerializer.Deserialize(payload, LiveKitJsonContext.Default.LiveKitTwirpError);
                if (error?.Code is { Length: > 0 } code)
                {
                    return new LiveKitServerException(method, LiveKitServerException.ParseCode(code), Truncate(error.Message ?? ""), status, error.Meta);
                }
            }
            catch (JsonException)
            {
                // Not a Twirp error body: classified by its status below.
            }
        }

        string text = payload.Length == 0 ? response.ReasonPhrase ?? "" : Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, MaxErrorTextLength * 4));
        return new LiveKitServerException(method, LiveKitServerException.FromHttpStatus(status), Truncate(text.Trim()), status);
    }

    private static string Truncate(string text) => text.Length <= MaxErrorTextLength ? text : text[..MaxErrorTextLength] + "…";

    /// <summary>The HTTP base of the server API: the URL with an HTTP scheme and a trailing slash, keeping a path prefix.</summary>
    internal static string HttpBase(Uri url)
    {
        string scheme = url.Scheme.ToLowerInvariant() switch
        {
            "wss" or "https" => "https",
            "ws" or "http" => "http",
            _ => throw new ArgumentException($"The LiveKit URL scheme must be wss, ws, https or http, not '{url.Scheme}'.", nameof(url))
        };

        var builder = new UriBuilder(url)
        {
            Scheme = scheme,
            Port = url.IsDefaultPort ? -1 : url.Port,
            Path = url.AbsolutePath.EndsWith('/') ? url.AbsolutePath : url.AbsolutePath + "/",
            Query = "",
            Fragment = ""
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string Describe(LiveKitServerGrant grant)
    {
        var parts = new List<string>(3);
        if (grant.RoomCreate)
        {
            parts.Add("roomCreate");
        }

        if (grant.RoomList)
        {
            parts.Add("roomList");
        }

        if (grant.AdminRoom is { } room)
        {
            parts.Add("roomAdmin " + room);
        }

        if (grant.SipCall)
        {
            parts.Add("sip.call");
        }

        return string.Join(", ", parts);
    }

    private static ParticipantPermission ToProto(LiveKitParticipantPermission permission)
    {
        var proto = new ParticipantPermission
        {
            CanSubscribe = permission.CanSubscribe,
            CanPublish = permission.CanPublish,
            CanPublishData = permission.CanPublishData,
            CanUpdateMetadata = permission.CanUpdateMetadata,
            Hidden = permission.Hidden,
            Recorder = permission.Recorder,
            Agent = permission.Agent
        };
        if (permission.CanPublishSources is { } sources)
        {
            foreach (LiveKitTrackSource source in sources)
            {
                proto.CanPublishSources.Add(LiveKitModelMapping.ToProto(source));
            }
        }

        return proto;
    }

    private static void Copy(IReadOnlyDictionary<string, string>? from, Dictionary<string, string> to, string name)
    {
        if (from is null)
        {
            return;
        }

        foreach (KeyValuePair<string, string> entry in from)
        {
            ArgumentException.ThrowIfNullOrEmpty(entry.Key, name);
            to[entry.Key] = entry.Value ?? "";
        }
    }

    private static uint Seconds(TimeSpan? value, string name)
    {
        if (value is not { } duration)
        {
            return 0;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero, name);
        double seconds = Math.Ceiling(duration.TotalSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, uint.MaxValue, name);
        return (uint)seconds;
    }

    private static uint Milliseconds(TimeSpan? value, string name)
    {
        if (value is not { } duration)
        {
            return 0;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero, name);
        double milliseconds = Math.Ceiling(duration.TotalMilliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, uint.MaxValue, name);
        return (uint)milliseconds;
    }

    private static Protocol.WellKnownTypes.Duration? Duration(TimeSpan? value, string name)
    {
        if (value is not { } duration)
        {
            return null;
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero, name);
        long ticks = duration.Ticks;
        return new Protocol.WellKnownTypes.Duration
        {
            Seconds = ticks / TimeSpan.TicksPerSecond,
            Nanos = (int)(ticks % TimeSpan.TicksPerSecond * 100)
        };
    }

    private static int CheckNonNegative(int value, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value, name);
        return value;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;
}
