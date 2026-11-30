using System.Text;

namespace HPD.Media.LiveKit;

/// <summary>A room to create with <see cref="LiveKitServerClient.CreateRoomAsync"/> (RoomService <c>CreateRoom</c>).</summary>
public sealed record LiveKitCreateRoom
{
    /// <summary>Gets the room name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets how long the room stays open when nobody joins, in whole seconds, or null for the server's default.</summary>
    public TimeSpan? EmptyTimeout { get; init; }

    /// <summary>Gets how long the room stays open after the last participant left, in whole seconds, or null for the server's default.</summary>
    public TimeSpan? DepartureTimeout { get; init; }

    /// <summary>Gets the participant limit (agents and egress do not count), or null for none.</summary>
    public int? MaxParticipants { get; init; }

    /// <summary>Gets the room metadata, or null.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the subscribers' minimum playout delay, in milliseconds, or null.</summary>
    public TimeSpan? MinPlayoutDelay { get; init; }

    /// <summary>Gets the subscribers' maximum playout delay, in milliseconds, or null.</summary>
    public TimeSpan? MaxPlayoutDelay { get; init; }

    /// <summary>Gets a value indicating whether subscribers synchronize the room's streams (useful with a playout delay above 200 ms).</summary>
    public bool SyncStreams { get; init; }

    /// <summary>Gets the server node to place the room on, or null to let the server choose (for debugging).</summary>
    public string? NodeId { get; init; }
}

/// <summary>A change to a participant with <see cref="LiveKitServerClient.UpdateParticipantAsync"/> (RoomService <c>UpdateParticipant</c>).</summary>
public sealed record LiveKitUpdateParticipant
{
    /// <summary>Gets the room.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the participant's identity.</summary>
    public required string Identity { get; init; }

    /// <summary>Gets the new display name, or null to keep it.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the new metadata, or null to keep it.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the attributes to set (merged into the current ones; an empty value removes one), or null to keep them.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>Gets the participant's new permissions, or null to keep them.</summary>
    public LiveKitParticipantPermission? Permission { get; init; }
}

/// <summary>The tracks of one participant, named by the participant's server id.</summary>
/// <param name="ParticipantSid">The participant's server id (<c>PA_…</c>).</param>
/// <param name="TrackSids">The track ids (<c>TR_…</c>).</param>
public sealed record LiveKitParticipantTracks(string ParticipantSid, IReadOnlyList<string> TrackSids);

/// <summary>A subscription change with <see cref="LiveKitServerClient.UpdateSubscriptionsAsync"/> (RoomService <c>UpdateSubscriptions</c>).</summary>
public sealed record LiveKitUpdateSubscriptions
{
    /// <summary>Gets the room.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the identity of the subscribing participant.</summary>
    public required string Identity { get; init; }

    /// <summary>Gets the tracks to subscribe to or unsubscribe from, by track id.</summary>
    public IReadOnlyList<string> TrackSids { get; init; } = [];

    /// <summary>Gets the tracks to subscribe to or unsubscribe from, by publisher.</summary>
    public IReadOnlyList<LiveKitParticipantTracks> ParticipantTracks { get; init; } = [];

    /// <summary>Gets a value indicating whether the participant subscribes (true) or unsubscribes (false).</summary>
    public bool Subscribe { get; init; } = true;
}

/// <summary>
/// A data message to send into a room with <see cref="LiveKitServerClient.SendDataAsync"/> (RoomService <c>SendData</c>).
/// The receivers see it without a sender. <see cref="ToString"/> never prints the payload.
/// </summary>
public sealed record LiveKitSendData
{
    /// <summary>Gets the room.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the payload.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>Gets the topic, or null.</summary>
    public string? Topic { get; init; }

    /// <summary>Gets the identities to send to, or null (or empty) for everyone.</summary>
    public IReadOnlyList<string>? DestinationIdentities { get; init; }

    /// <summary>Gets a value indicating whether the message goes on the reliable channel (true, the default) or the lossy one.</summary>
    public bool Reliable { get; init; } = true;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Room = ").Append(Room)
            .Append(", Data = ").Append(Data.Length).Append(" bytes")
            .Append(", Topic = ").Append(Topic)
            .Append(", Reliable = ").Append(Reliable);
        return true;
    }
}

/// <summary>The tone LiveKit SIP plays while a call is placed or transferred.</summary>
public enum LiveKitSipDialtone
{
    /// <summary>No tone.</summary>
    Disabled = 0,

    /// <summary>425 Hz, one second on and four off.</summary>
    Etsi = 1,

    /// <summary>The tone of the called number's country, ETSI when unknown.</summary>
    Auto = 2,

    /// <summary>The North American tone.</summary>
    UnitedStates = 3,

    /// <summary>The United Kingdom tone.</summary>
    UnitedKingdom = 4,

    /// <summary>The Japanese tone.</summary>
    Japan = 5,

    /// <summary>The Australian tone.</summary>
    Australia = 6
}

/// <summary>
/// A phone call to place into a room with <see cref="LiveKitServerClient.CreateSipParticipantAsync"/> (SIP
/// <c>CreateSIPParticipant</c>): LiveKit SIP calls <see cref="CallTo"/> through an outbound trunk, and the phone leg joins
/// <see cref="Room"/> as a SIP participant.
/// </summary>
public sealed record LiveKitCreateSipParticipant
{
    /// <summary>Gets the id of the outbound SIP trunk (<c>ST_…</c>).</summary>
    public required string TrunkId { get; init; }

    /// <summary>Gets the number or SIP user to call.</summary>
    public required string CallTo { get; init; }

    /// <summary>Gets the caller number to present, or null for the trunk's number.</summary>
    public string? Number { get; init; }

    /// <summary>Gets the room the phone leg joins.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the SIP participant's identity, or null for one LiveKit derives from the number.</summary>
    public string? ParticipantIdentity { get; init; }

    /// <summary>Gets the SIP participant's display name, or null.</summary>
    public string? ParticipantName { get; init; }

    /// <summary>Gets the SIP participant's metadata, or null.</summary>
    public string? ParticipantMetadata { get; init; }

    /// <summary>Gets attributes the SIP participant gets besides the <c>sip.*</c> ones LiveKit sets, or null.</summary>
    public IReadOnlyDictionary<string, string>? ParticipantAttributes { get; init; }

    /// <summary>Gets DTMF digits to send once the call is answered (<c>w</c> waits half a second), or null.</summary>
    public string? Dtmf { get; init; }

    /// <summary>Gets the tone played into the room while the call rings. <see cref="LiveKitSipDialtone.Disabled"/> by default.</summary>
    public LiveKitSipDialtone Dialtone { get; init; }

    /// <summary>Gets a value indicating whether the number is kept out of the participant's identity and attributes.</summary>
    public bool HidePhoneNumber { get; init; }

    /// <summary>Gets SIP headers sent with the INVITE as they are, or null.</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Gets how long the call may ring, or null for LiveKit's default.</summary>
    public TimeSpan? RingingTimeout { get; init; }

    /// <summary>Gets how long the call may last, or null for LiveKit's default.</summary>
    public TimeSpan? MaxCallDuration { get; init; }

    /// <summary>Gets a value indicating whether LiveKit's noise cancellation runs on the callee's audio. False by default.</summary>
    public bool KrispEnabled { get; init; }

    /// <summary>
    /// Gets a value indicating whether the server answers only once the call is answered (or failed). False by default: the
    /// server answers once the participant joined the room, and the call's progress shows in its <c>sip.callStatus</c>
    /// attribute.
    /// </summary>
    public bool WaitUntilAnswered { get; init; }

    /// <summary>
    /// Gets the display name of the INVITE's <c>From</c>: null for LiveKit's default (the caller number), empty for none (a
    /// CNAM lookup downstream), or a name.
    /// </summary>
    public string? DisplayName { get; init; }
}

/// <summary>The SIP participant a <see cref="LiveKitServerClient.CreateSipParticipantAsync"/> call created.</summary>
/// <param name="ParticipantSid">The participant's server id (<c>PA_…</c>).</param>
/// <param name="ParticipantIdentity">The participant's identity.</param>
/// <param name="Room">The room.</param>
/// <param name="SipCallId">The LiveKit SIP call id (<c>SCL_…</c>, the participant's <c>sip.callID</c>).</param>
public sealed record LiveKitSipParticipant(string ParticipantSid, string ParticipantIdentity, string Room, string SipCallId);

/// <summary>A SIP participant to transfer with <see cref="LiveKitServerClient.TransferSipParticipantAsync"/> (SIP <c>TransferSIPParticipant</c>).</summary>
public sealed record LiveKitTransferSipParticipant
{
    /// <summary>Gets the room.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the SIP participant's identity.</summary>
    public required string Identity { get; init; }

    /// <summary>Gets where to transfer the call: a <c>tel:</c> or <c>sip:</c> URI (the REFER's <c>Refer-To</c>).</summary>
    public required string TransferTo { get; init; }

    /// <summary>Gets the tone played to the phone participant while the transfer rings. <see cref="LiveKitSipDialtone.Disabled"/> by default.</summary>
    public LiveKitSipDialtone Dialtone { get; init; }

    /// <summary>Gets SIP headers added to the REFER, or null.</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Gets how long the transfer target may take to answer, or null for LiveKit's default (30 seconds).</summary>
    public TimeSpan? RingingTimeout { get; init; }
}

/// <summary>How a SIP transfer ended, as LiveKit SIP reports it.</summary>
public enum LiveKitSipTransferReason
{
    /// <summary>No reason reported.</summary>
    Unspecified = 0,

    /// <summary>The transfer target answered and the transfer completed.</summary>
    Completed = 1,

    /// <summary>The call ended before the transfer completed.</summary>
    CallEnded = 2,

    /// <summary>The transfer target, or its provider, rejected the transfer.</summary>
    Rejected = 3,

    /// <summary>The transfer target did not answer in time.</summary>
    RingingTimeout = 4,

    /// <summary>The provider stopped reporting the transfer without a final status.</summary>
    SubscriptionTerminated = 5,

    /// <summary>Canceled through the API.</summary>
    Canceled = 6
}

/// <summary>A completed SIP transfer.</summary>
/// <param name="TransferId">LiveKit's id of the transfer.</param>
/// <param name="Reason">How it ended (<see cref="LiveKitSipTransferReason.Completed"/> for a transfer the server reports as done).</param>
/// <param name="SipStatusCode">The SIP status that reported the outcome, or null.</param>
public sealed record LiveKitSipTransfer(string TransferId, LiveKitSipTransferReason Reason, int? SipStatusCode);

/// <summary>
/// A participant token to mint with <see cref="LiveKitServerClient.CreateToken"/>: who joins which room, for how long, and
/// what they may do there. <see cref="ToString"/> prints no attributes or metadata.
/// </summary>
public sealed record LiveKitTokenRequest
{
    /// <summary>Gets the participant identity.</summary>
    public required string Identity { get; init; }

    /// <summary>Gets the room the token joins.</summary>
    public required string Room { get; init; }

    /// <summary>Gets the display name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the participant metadata, or null.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the participant attributes, or null.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>Gets the participant kind, or null for a standard participant.</summary>
    public LiveKitParticipantKind? Kind { get; init; }

    /// <summary>Gets how long the token is valid. Six hours by default.</summary>
    public TimeSpan TimeToLive { get; init; } = LiveKitTokenOptions.DefaultTimeToLive;

    /// <summary>Gets a value indicating whether the participant may publish. True by default.</summary>
    public bool CanPublish { get; init; } = true;

    /// <summary>Gets a value indicating whether the participant may subscribe. True by default.</summary>
    public bool CanSubscribe { get; init; } = true;

    /// <summary>Gets a value indicating whether the participant may send data. True by default.</summary>
    public bool CanPublishData { get; init; } = true;

    /// <summary>Gets a value indicating whether the participant may update its own name, metadata and attributes. False by default.</summary>
    public bool CanUpdateOwnMetadata { get; init; }

    /// <summary>Gets the only sources the participant may publish, or null for any.</summary>
    public IReadOnlyList<LiveKitTrackSource>? CanPublishSources { get; init; }

    /// <summary>Gets a value indicating whether the participant is hidden from the others.</summary>
    public bool Hidden { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Identity = ").Append(Identity)
            .Append(", Room = ").Append(Room)
            .Append(", Kind = ").Append(Kind)
            .Append(", TimeToLive = ").Append(TimeToLive);
        return true;
    }
}
