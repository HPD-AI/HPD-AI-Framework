using System.Diagnostics;
using HPD.Calls;
using HPD.Media.LiveKit;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// Places phone calls through LiveKit SIP on a LiveKit route (design T-S9 section 7.6): each call is a room this side joins
/// and a SIP participant LiveKit SIP dials into it. The returned call is a <see cref="LiveKitCall"/>,
/// <see cref="CallDirection.Outbound"/>, run by the application's handler like any other call.
/// </summary>
/// <remarks>
/// <para>
/// <b>Placing a call.</b> The room is <see cref="CallDialRequest.Parameters"/><c>["livekit.room"]</c>, or
/// <c>{DialRoomPrefix}-{call id}</c> (<see cref="LiveKitSipOptions.DialRoomPrefix"/>). It is created (with
/// <see cref="LiveKitSipOptions.DialRoomEmptyTimeout"/>) unless it exists, and joined (a room already joined is used as it
/// is; one joined for the call is left when its last call ends). The call is admitted to the host before anything is
/// dialed, so a host at <see cref="CallHostOptions.MaxCalls"/> refuses it with <see cref="CallFailure.Busy"/>
/// without creating a room or dialing. Then LiveKit SIP is asked to call <see cref="CallDialRequest.To"/>
/// (<c>CreateSIPParticipant</c>: the route's trunk, <see cref="CallDialRequest.From"/> or
/// <see cref="LiveKitSipOptions.From"/> as the caller number, participant identity <c>sip-{call id}</c>,
/// <see cref="CallDialRequest.DigitsAfterAnswer"/> as its DTMF, no dial tone in the room, the ringing timeout, and the
/// parameters other than <c>livekit.*</c> as the participant's attributes).
/// </para>
/// <para>
/// <b>Progress.</b> The SIP participant joins the room while it dials and is bound to the call (it is not admitted again).
/// Its <c>sip.callStatus</c> <c>dialing</c>, <c>ringing</c> and <c>automation</c> keep the call
/// <see cref="CallState.Connecting"/>; <c>active</c> connects it. A participant that leaves before that ends the call
/// as LiveKit says why: no answer <see cref="CallFailure.NoAnswer"/>, busy or rejected
/// <see cref="CallFailure.RemoteBusy"/>, a trunk failure <see cref="CallFailure.Unreachable"/>, a media failure
/// <see cref="CallFailure.MediaTimeout"/>. A call LiveKit refuses to place fails at once: an unknown trunk or a token
/// without the SIP grant is the route's configuration (<see cref="CallFailure.InvalidRequest"/>,
/// <see cref="CallFailure.AuthenticationFailed"/>, logged as an error), anything else
/// <see cref="CallFailure.Unreachable"/>. A call still unanswered 15 seconds after its ringing timeout fails with
/// <see cref="CallFailure.NoAnswer"/>.
/// </para>
/// <para>
/// <b>Ending.</b> Hanging up removes the SIP participant, which ends the phone leg (also when the call is hung up while it is
/// being placed: the leg is removed once it exists; hung up before the request was sent, nothing is dialed). A room the
/// dialer created is deleted once its call ended, this side left it and nobody else is in it; a room with other participants
/// is left to the server, which closes it after its departure timeout.
/// </para>
/// </remarks>
public sealed class LiveKitDialer : ICallDialer
{
    /// <summary>The dial parameter that names the room to place the call into.</summary>
    public const string RoomParameter = "livekit.room";

    /// <summary>The prefix of dial parameters this route reads itself; they are not passed on as participant attributes.</summary>
    public const string ParameterPrefix = "livekit.";

    /// <summary>The prefix of the SIP participant's identity: <c>sip-{call id}</c>.</summary>
    public const string IdentityPrefix = "sip-";

    /// <summary>How long after the ringing timeout an unanswered call is failed here, if LiveKit SIP has not ended it.</summary>
    private static readonly TimeSpan AnswerGrace = TimeSpan.FromSeconds(15);

    /// <summary>How long the dialer waits for this side to leave a room it created before it gives up deleting the room.</summary>
    private static readonly TimeSpan LeaveWait = TimeSpan.FromSeconds(30);

    private readonly LiveKitRooms rooms;
    private readonly LiveKitSipOptions sip;
    private readonly LiveKitServerClient server;
    private readonly ILogger logger;
    private readonly string[] routes;

    /// <summary>Initializes a dialer on a route's rooms.</summary>
    /// <param name="rooms">The route's rooms; their options configure dialing (<see cref="LiveKitOptions.Sip"/>).</param>
    /// <exception cref="InvalidOperationException">The route has no <see cref="LiveKitOptions.Sip"/> options or no server API (no API key and secret).</exception>
    public LiveKitDialer(LiveKitRooms rooms)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        this.rooms = rooms;
        sip = rooms.Options.Sip ?? throw new InvalidOperationException(
            $"LiveKit route {rooms.RouteName} does not dial: set LiveKitOptions.Sip (Sip:TrunkId) to place calls through LiveKit SIP.");
        server = rooms.Server ?? throw new InvalidOperationException(
            $"LiveKit route {rooms.RouteName} cannot dial without the server API: configure the API key and secret.");
        logger = rooms.Logger;
        routes = [rooms.RouteName];
    }

    /// <summary>Gets the route this dialer places calls on: the LiveKit route's name (<c>livekit</c> by default).</summary>
    public IReadOnlyList<string> Routes => routes;

    /// <summary>Gets the kinds of media the dialer's calls carry: <see cref="CallMediaKinds.Audio"/>, as a phone does.</summary>
    public CallMediaKinds Media => CallMediaKinds.Audio;

    /// <summary>Gets or sets how long after the ringing timeout an unanswered call is failed here; tests shorten it.</summary>
    internal TimeSpan AnswerGraceOverride { get; set; } = AnswerGrace;

    /// <summary>Gets or sets how long the dialer waits for this side to leave a room it created; tests shorten it.</summary>
    internal TimeSpan LeaveWaitOverride { get; set; } = LeaveWait;

    /// <summary>Gets the background work of the calls placed so far (dialing and room cleanup); tests wait for it.</summary>
    internal Task Background
    {
        get
        {
            lock (background)
            {
                return Task.WhenAll(background);
            }
        }
    }

    private readonly List<Task> background = [];

    /// <summary>
    /// Places a phone call through LiveKit SIP and returns it admitted and connecting (see the remarks of
    /// <see cref="LiveKitDialer"/>).
    /// </summary>
    /// <param name="request">
    /// The call: <see cref="CallDialRequest.To"/> a number (or <c>tel:</c> URI) LiveKit SIP's trunk can call;
    /// <see cref="CallDialRequest.Route"/> null or this route's name.
    /// </param>
    /// <param name="cancellationToken">Cancels placing the call while its room is created and joined, before it is admitted.</param>
    /// <returns>The call (a <see cref="LiveKitCall"/>), admitted and connecting.</returns>
    /// <exception cref="ArgumentException">
    /// The route is not this one, <see cref="CallDialRequest.To"/> is empty or a SIP URI, the digits are not DTMF, a
    /// timeout is not positive, or a <c>livekit.*</c> parameter is unknown.
    /// </exception>
    /// <exception cref="CallException">
    /// The request asks for a kind of media the route does not carry (<see cref="CallFailure.MediaNotSupported"/>); the host is
    /// full (<see cref="CallFailure.Busy"/>) or already runs a call with the id
    /// (<see cref="CallFailure.InvalidState"/>); or the call's room could not be created or joined
    /// (<see cref="CallFailure.AuthenticationFailed"/> when the server refused the credentials, else
    /// <see cref="CallFailure.Unreachable"/>). Nothing was dialed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the call was admitted.</exception>
    /// <exception cref="ObjectDisposedException">The rooms or the host are stopped.</exception>
    public async ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.RequireMedia(Media);
        Placement placement = Prepare(request);
        string callId = placement.CallId;
        LiveKitRoom? room = null;
        bool created = false;
        LiveKitCall call;
        try
        {
            call = await rooms.Calls.AdmitAsync(callId, rooms.RouteName, async ct =>
            {
                (room, created) = await OpenRoomAsync(placement, ct).ConfigureAwait(false);
                return room.CreateDialedCall(callId, placement.Identity, placement.To, From(placement, room));
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (LiveKitServerException exception)
        {
            throw new CallException(
                exception.IsUnauthenticated || exception.IsPermissionDenied ? CallFailure.AuthenticationFailed : CallFailure.Unreachable,
                $"The room {placement.Room} for the call could not be created: {exception.Message}");
        }
        catch (LiveKitJoinException exception)
        {
            throw new CallException(
                exception.Failure == LiveKitJoinFailure.Unauthorized ? CallFailure.AuthenticationFailed : CallFailure.Unreachable,
                $"The room {placement.Room} for the call could not be joined ({exception.Failure}): {exception.Message}");
        }

        using (logger.BeginScope(call.LogScope))
        {
            LiveKitAudioLog.DialStarted(logger, callId, placement.CallTo, sip.TrunkId, placement.Room, placement.Identity);
            if (created)
            {
                LiveKitAudioLog.DialRoomCreated(logger, callId, placement.Room, sip.DialRoomEmptyTimeout.TotalSeconds);
            }
        }

        LiveKitRoom joined = room!;
        try
        {
            await joined.BindDialedCallAsync(call).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            using (logger.BeginScope(call.LogScope))
            {
                LiveKitAudioLog.DialFailed(logger, callId, CallFailure.ConnectionLost, "room", exception.Message);
            }

            call.FailDial(CallFailure.ConnectionLost, "The call could not be placed into its room: " + exception.Message);
            Track(CleanUpAsync(call, joined, placement, created, dialed: false));
            return call;
        }

        Track(RunAsync(call, joined, placement, created));
        return call;
    }

    /// <summary>Checks the request and works out the call id, room, identity and the CreateSIPParticipant values.</summary>
    private Placement Prepare(CallDialRequest request)
    {
        if (request.Route is { } route && !string.Equals(route, rooms.RouteName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The LiveKit dialer places calls on route '{rooms.RouteName}', not '{route}'.", "request.Route");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.To, "request.To");
        string to = request.To.Trim();
        if (to.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || to.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("LiveKit SIP calls numbers through the route's trunk; a SIP URI cannot be dialed on this route.", "request.To");
        }

        if (to.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            to = to[4..];
        }

        if (to.Length == 0 || to.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"'{request.To}' is not a number LiveKit SIP can call.", "request.To");
        }

        string? from = request.From is { } requested ? requested.Trim() : sip.From;
        if (from is { Length: 0 })
        {
            throw new ArgumentException("The caller number must not be empty; leave it null for the route's.", "request.From");
        }

        TimeSpan ringing = request.RingingTimeout ?? sip.RingingTimeout;
        if (ringing <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("request.RingingTimeout", ringing, "The ringing timeout must be positive.");
        }

        string? digits = request.DigitsAfterAnswer is { } after ? Digits(after) : null;
        if (request.Parameters is null)
        {
            throw new ArgumentException("Parameters must not be null; use an empty dictionary.", "request.Parameters");
        }

        string? roomName = null;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> parameter in request.Parameters)
        {
            if (string.IsNullOrEmpty(parameter.Key))
            {
                throw new ArgumentException("A parameter name must not be empty.", "request.Parameters");
            }

            if (string.Equals(parameter.Key, RoomParameter, StringComparison.Ordinal))
            {
                roomName = string.IsNullOrWhiteSpace(parameter.Value)
                    ? throw new ArgumentException($"The {RoomParameter} parameter must name a room.", "request.Parameters")
                    : parameter.Value.Trim();
            }
            else if (parameter.Key.StartsWith(ParameterPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unknown dial parameter '{parameter.Key}': the LiveKit route reads {RoomParameter}; other parameters become the SIP participant's attributes.", "request.Parameters");
            }
            else
            {
                attributes[parameter.Key] = parameter.Value ?? "";
            }
        }

        if (request.Id is { } id && string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("The call id must not be empty; leave it null for a generated one.", "request.Id");
        }

        string callId = request.Id ?? "lk-" + Guid.NewGuid().ToString("N");
        string room = roomName ?? sip.DialRoomPrefix + "-" + callId;
        string identity = IdentityPrefix + callId;
        var party = new CallParty
        {
            UserId = identity,
            Number = LiveKitMedia.E164(to)
        };
        return new Placement(callId, room, roomName is null, identity, to, from, ringing, digits, attributes, party);
    }

    /// <summary>Creates the room unless it exists, and joins it unless this side is in it.</summary>
    private async Task<(LiveKitRoom Room, bool Created)> OpenRoomAsync(Placement placement, CancellationToken cancellationToken)
    {
        foreach (LiveKitRoom existing in rooms.Rooms)
        {
            if (string.Equals(existing.Name, placement.Room, StringComparison.Ordinal) && existing.State != LiveKitRoomState.Left)
            {
                return (existing, false);
            }
        }

        bool created = false;
        bool exists = !placement.Generated &&
            (await server.ListRoomsAsync([placement.Room], cancellationToken).ConfigureAwait(false)).Any(info => string.Equals(info.Name, placement.Room, StringComparison.Ordinal));
        if (!exists)
        {
            await server.CreateRoomAsync(new LiveKitCreateRoom { Name = placement.Room, EmptyTimeout = sip.DialRoomEmptyTimeout }, cancellationToken).ConfigureAwait(false);
            created = true;
        }

        Task<LiveKitRoom> joining = rooms.JoinAsync(placement.Room, new LiveKitJoinOptions { LeaveWhenEmpty = true }, CancellationToken.None).AsTask();
        try
        {
            return (await joining.WaitAsync(cancellationToken).ConfigureAwait(false), created);
        }
        catch (Exception exception) when (exception is OperationCanceledException or LiveKitJoinException or ObjectDisposedException or InvalidOperationException)
        {
            // Canceled or failed before the call was admitted: the room is left (once joined) and deleted when it was made for the call.
            Track(AbandonRoomAsync(joining, placement, created));
            throw;
        }
    }

    /// <summary>The caller party of a dialed call: this side in the room, presenting the caller number.</summary>
    private static CallParty From(Placement placement, LiveKitRoom room) => new()
    {
        UserId = room.LocalParticipant.Identity,
        Uri = "livekit:" + room.Name,
        Number = LiveKitMedia.E164(placement.From)
    };

    /// <summary>Asks LiveKit SIP to place the call, watches it until it is answered or ends, then cleans up the room.</summary>
    private async Task RunAsync(LiveKitCall call, LiveKitRoom room, Placement placement, bool created)
    {
        await Task.Yield();
        bool dialed = false;
        ActivityContext setup = call.SetupActivityContext;
        using (Activity? activity = CallDiagnostics.ActivitySource.StartActivity(
            "livekit.dial", ActivityKind.Client, parentContext: default, links: setup == default ? null : [new ActivityLink(setup)]))
        using (logger.BeginScope(call.LogScope))
        {
            activity?.SetTag("hpd.call.id", call.Id);
            activity?.SetTag("hpd.call.route", call.Route);
            activity?.SetTag("livekit.room", placement.Room);
            activity?.SetTag("livekit.sip.trunk_id", sip.TrunkId);
            activity?.SetTag("livekit.participant.identity", placement.Identity);
            if (call.HasEnded)
            {
                // Hung up before anything was sent: nothing is dialed.
                LiveKitAudioLog.DialCanceled(logger, call.Id);
                activity?.SetTag("livekit.dial.outcome", "canceled");
            }
            else
            {
                dialed = await PlaceAsync(call, placement, activity).ConfigureAwait(false);
            }

            if (dialed)
            {
                string outcome = await WatchAsync(call, placement).ConfigureAwait(false);
                activity?.SetTag("livekit.dial.outcome", outcome);
                if (outcome is not ("answered" or "hung_up"))
                {
                    activity?.SetStatus(ActivityStatusCode.Error, outcome);
                }
            }
        }

        await CleanUpAsync(call, room, placement, created, dialed).ConfigureAwait(false);
    }

    /// <summary>Sends CreateSIPParticipant; a refusal fails the call. Returns whether LiveKit SIP placed it.</summary>
    private async Task<bool> PlaceAsync(LiveKitCall call, Placement placement, Activity? activity)
    {
        LiveKitSipParticipant created;
        try
        {
            created = await server.CreateSipParticipantAsync(new LiveKitCreateSipParticipant
            {
                TrunkId = sip.TrunkId,
                CallTo = placement.CallTo,
                Number = placement.From,
                Room = placement.Room,
                ParticipantIdentity = placement.Identity,
                ParticipantAttributes = placement.Attributes,
                Dtmf = placement.Digits,
                Dialtone = LiveKitSipDialtone.Disabled,
                RingingTimeout = placement.RingingTimeout,
                KrispEnabled = false,
                WaitUntilAnswered = false
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (LiveKitServerException exception)
        {
            CallFailure failure = LiveKitSipFailures.ForDial(exception);
            string code = LiveKitServerException.CodeName(exception.Code);
            if (LiveKitSipFailures.IsConfigurationError(exception))
            {
                LiveKitAudioLog.DialConfigurationError(logger, call.Id, code, sip.TrunkId, exception.ServerMessage);
            }
            else
            {
                LiveKitAudioLog.DialFailed(logger, call.Id, failure, code, exception.ServerMessage);
            }

            activity?.SetTag("livekit.dial.outcome", code);
            activity?.SetStatus(ActivityStatusCode.Error, code);
            call.FailDial(failure, $"LiveKit SIP did not place the call ({code}): {exception.ServerMessage}");
            return false;
        }
        catch (ObjectDisposedException exception)
        {
            call.FailDial(CallFailure.Unreachable, "The route stopped while the call was being placed: " + exception.Message);
            return false;
        }

        activity?.SetTag("livekit.sip.call_id", created.SipCallId);
        LiveKitAudioLog.DialRequested(logger, call.Id, created.SipCallId, created.ParticipantIdentity, created.ParticipantSid);
        if (!string.Equals(created.ParticipantIdentity, placement.Identity, StringComparison.Ordinal) && created.ParticipantIdentity.Length > 0)
        {
            LiveKitAudioLog.DialIdentityMismatch(logger, call.Id, placement.Identity, created.ParticipantIdentity);
        }

        call.OnLegCreated();
        return true;
    }

    /// <summary>Waits until the call is answered or ends; fails it with no answer when LiveKit SIP keeps it ringing too long.</summary>
    private async Task<string> WatchAsync(LiveKitCall call, Placement placement)
    {
        TimeSpan limit = placement.RingingTimeout + AnswerGraceOverride;
        Task connected = call.WaitForConnectedAsync(CancellationToken.None);
        Task first = await Task.WhenAny(connected, Task.Delay(limit, rooms.Options.TimeProvider, CancellationToken.None)).ConfigureAwait(false);
        if (first == connected)
        {
            return connected.IsCompletedSuccessfully ? "answered" : Outcome(call);
        }

        if (call.State is CallState.Connecting or CallState.New)
        {
            LiveKitAudioLog.DialNotAnswered(logger, call.Id, limit.TotalSeconds);
            call.FailDial(CallFailure.NoAnswer, $"The call was not answered within {limit.TotalSeconds:0} s.");
            return "no_answer";
        }

        return Outcome(call);
    }

    private static string Outcome(Call call) => call.Failure switch
    {
        CallFailure.NoAnswer => "no_answer",
        CallFailure.RemoteBusy => "busy",
        CallFailure.Unreachable => "unreachable",
        { } other => other.ToString(),
        null => "hung_up"
    };

    /// <summary>
    /// After the call ended: deletes the room when the dialer created it, this side left it, and nobody else is in it. A room
    /// that still has participants (or that this side does not leave in time) is left to the server's timeouts.
    /// </summary>
    private async Task CleanUpAsync(LiveKitCall call, LiveKitRoom room, Placement placement, bool created, bool dialed)
    {
        await call.WaitForEndAsync(CancellationToken.None).ConfigureAwait(false);
        if (!created)
        {
            return;
        }

        using IDisposable? scope = logger.BeginScope(call.LogScope);
        if (!dialed && room.Calls.Count == 0)
        {
            // Nothing was dialed, so the room may never have had a call that ended (a room only leaves when its last call ends).
            await room.LeaveAsync(CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            await room.Completion.WaitAsync(LeaveWaitOverride, rooms.Options.TimeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LiveKitAudioLog.DialRoomKept(logger, call.Id, placement.Room, "this side is still in it for other calls");
            return;
        }

        await DeleteIfEmptyAsync(call.Id, placement, room.LocalParticipant.Identity).ConfigureAwait(false);
    }

    private async Task DeleteIfEmptyAsync(string callId, Placement placement, string localIdentity)
    {
        try
        {
            IReadOnlyList<LiveKitParticipantInfo> remaining = await server.ListParticipantsAsync(placement.Room, CancellationToken.None).ConfigureAwait(false);
            int others = remaining.Count(p =>
                !string.Equals(p.Identity, placement.Identity, StringComparison.Ordinal) &&
                !string.Equals(p.Identity, localIdentity, StringComparison.Ordinal));
            if (others > 0)
            {
                LiveKitAudioLog.DialRoomKept(logger, callId, placement.Room, $"{others} other participant(s) are in it");
                return;
            }

            await server.DeleteRoomAsync(placement.Room, CancellationToken.None).ConfigureAwait(false);
            LiveKitAudioLog.DialRoomDeleted(logger, callId, placement.Room);
        }
        catch (LiveKitServerException exception) when (exception.IsNotFound)
        {
            // The server already closed the room.
        }
        catch (LiveKitServerException exception)
        {
            LiveKitAudioLog.DialRoomCleanupFailed(logger, callId, placement.Room, LiveKitServerException.CodeName(exception.Code), exception.ServerMessage);
        }
        catch (ObjectDisposedException exception)
        {
            LiveKitAudioLog.DialRoomCleanupFailed(logger, callId, placement.Room, "disposed", exception.Message);
        }
    }

    /// <summary>A placement canceled or failed before admission: leaves the room once joined (it has no call) and deletes it when it was made for the call.</summary>
    private async Task AbandonRoomAsync(Task<LiveKitRoom> joining, Placement placement, bool created)
    {
        string localIdentity = "";
        try
        {
            LiveKitRoom room = await joining.ConfigureAwait(false);
            localIdentity = room.LocalParticipant.Identity;
            if (room.Calls.Count == 0)
            {
                await room.LeaveAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is LiveKitJoinException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
        }

        if (created)
        {
            await DeleteIfEmptyAsync(placement.CallId, placement, localIdentity).ConfigureAwait(false);
        }
    }

    private void Track(Task task)
    {
        lock (background)
        {
            background.RemoveAll(static t => t.IsCompleted);
            background.Add(task);
        }

        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>The DTMF digits LiveKit SIP sends after the answer: 0-9, *, #, A-D, and <c>w</c> (or <c>,</c>) for a half-second pause.</summary>
    private static string Digits(string digits)
    {
        var text = new System.Text.StringBuilder(digits.Length);
        foreach (char c in digits)
        {
            switch (c)
            {
                case >= '0' and <= '9' or '*' or '#':
                    text.Append(c);
                    break;
                case >= 'A' and <= 'D':
                    text.Append(c);
                    break;
                case >= 'a' and <= 'd':
                    text.Append(char.ToUpperInvariant(c));
                    break;
                case 'w' or 'W' or ',':
                    text.Append('w');
                    break;
                case ' ' or '-':
                    break;
                default:
                    throw new ArgumentException($"'{digits}' holds '{c}', which is not a DTMF digit (0-9, *, #, A-D) or a pause (w or ,).", "request.DigitsAfterAnswer");
            }
        }

        return text.Length == 0 ? throw new ArgumentException("DigitsAfterAnswer holds no digits.", "request.DigitsAfterAnswer") : text.ToString();
    }

    /// <summary>One call to place.</summary>
    private sealed record Placement(
        string CallId,
        string Room,
        bool Generated,
        string Identity,
        string CallTo,
        string? From,
        TimeSpan RingingTimeout,
        string? Digits,
        IReadOnlyDictionary<string, string> Attributes,
        CallParty To);
}
