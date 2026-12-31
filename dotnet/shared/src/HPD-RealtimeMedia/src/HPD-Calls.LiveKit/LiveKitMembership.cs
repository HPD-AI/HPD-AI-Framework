using System.Runtime.CompilerServices;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Calls.LiveKit;

/// <summary>
/// One room membership as a room needs it: the room client's state, events and requests. <see cref="LiveKitRoomConnection"/>
/// provides it in production; tests decorate it to inject the recovery states of the membership.
/// </summary>
internal interface ILiveKitMembership : IAsyncDisposable
{
    LiveKitRoomInfo Room { get; }

    LiveKitParticipantInfo LocalParticipant { get; }

    IReadOnlyList<LiveKitRemoteTrack> RemoteTracks { get; }

    IReadOnlyList<LiveKitLocalTrack> PublishedTracks { get; }

    LiveKitRoomDisconnect? Disconnect { get; }

    /// <summary>
    /// The bandwidth estimate of the room's one peer connection, shared by every call in the room, or null while the room has no connected peer
    /// (<see cref="LiveKitRoomConnection.Bandwidth"/>).
    /// </summary>
    RtpBandwidthEstimate? Bandwidth { get; }

    /// <summary>
    /// Whether the path from the server to this side is limited (<see cref="LiveKitRoomConnection.IsReceiveBandwidthLimited"/>): one of the
    /// conditions under which a picture counts as held back (<see cref="LiveKitReceiveHold"/>).
    /// </summary>
    bool IsReceiveBandwidthLimited { get; }

    Task<LiveKitRoomDisconnect> Completion { get; }

    IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync(CancellationToken cancellationToken);

    Task WaitForMediaConnectedAsync(CancellationToken cancellationToken);

    Task<LiveKitLocalTrack> PublishTrackAsync(LiveKitTrackOptions options, CancellationToken cancellationToken);

    Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken);

    Task SetTrackMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken);

    Task UnpublishTrackAsync(LiveKitLocalTrack track, CancellationToken cancellationToken);

    Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken);

    Task RefreshSubscriptionsAsync(CancellationToken cancellationToken);

    Task UpdateAttributesAsync(IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken);

    Task SendDataAsync(ReadOnlyMemory<byte> payload, string? topic, IReadOnlyList<string>? destinationIdentities, bool reliable, CancellationToken cancellationToken);

    Task SendSipDtmfAsync(int code, string digit, IReadOnlyList<string>? destinationIdentities, CancellationToken cancellationToken);

    Task LeaveAsync(CancellationToken cancellationToken);
}

/// <summary>Connects a membership; the production factory is <see cref="LiveKitConnectionMembership.ConnectAsync"/>.</summary>
internal delegate Task<ILiveKitMembership> LiveKitMembershipFactory(LiveKitRoomOptions options, CancellationToken cancellationToken);

/// <summary>A membership over <see cref="LiveKitRoomConnection"/>.</summary>
internal sealed class LiveKitConnectionMembership(LiveKitRoomConnection connection) : ILiveKitMembership
{
    public static async Task<ILiveKitMembership> ConnectAsync(LiveKitRoomOptions options, CancellationToken cancellationToken) =>
        new LiveKitConnectionMembership(await LiveKitRoomConnection.ConnectAsync(options, cancellationToken).ConfigureAwait(false));

    public LiveKitRoomConnection Connection => connection;

    public LiveKitRoomInfo Room => connection.Room;

    public LiveKitParticipantInfo LocalParticipant => connection.LocalParticipant;

    public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => connection.RemoteTracks;

    public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => connection.PublishedTracks;

    public LiveKitRoomDisconnect? Disconnect => connection.Disconnect;

    public RtpBandwidthEstimate? Bandwidth => connection.Bandwidth;

    public bool IsReceiveBandwidthLimited => connection.IsReceiveBandwidthLimited;

    public Task<LiveKitRoomDisconnect> Completion => connection.Completion;

    /// <summary>
    /// Reads the connection's events, with the recovery states of the membership after its state changes: a
    /// <see cref="LiveKitMembershipRecoveringEvent"/> when the connection starts reconnecting, a
    /// <see cref="LiveKitMembershipRecoveredEvent"/> when it is connected again.
    /// </summary>
    public async IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        bool recovering = false;
        await foreach (LiveKitRoomEvent next in connection.ReadEventsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return next;
            if (next is not LiveKitConnectionStateChangedEvent changed)
            {
                continue;
            }

            if (changed.State == LiveKitRoomConnectionState.Reconnecting && !recovering)
            {
                recovering = true;
                yield return new LiveKitMembershipRecoveringEvent();
            }
            else if (changed.State == LiveKitRoomConnectionState.Connected && recovering)
            {
                recovering = false;
                yield return new LiveKitMembershipRecoveredEvent();
            }
        }
    }

    public Task WaitForMediaConnectedAsync(CancellationToken cancellationToken) => connection.WaitForMediaConnectedAsync(cancellationToken);

    public Task<LiveKitLocalTrack> PublishTrackAsync(LiveKitTrackOptions options, CancellationToken cancellationToken) =>
        connection.PublishTrackAsync(options, cancellationToken);

    public Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken) =>
        connection.SetTrackSettingsAsync(trackSid, settings, cancellationToken);

    public Task UnpublishTrackAsync(LiveKitLocalTrack track, CancellationToken cancellationToken) => connection.UnpublishTrackAsync(track, cancellationToken);

    public Task SetTrackMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken) =>
        connection.SetTrackMutedAsync(track, muted, cancellationToken);

    public Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken) =>
        connection.SetSubscriptionPermissionsAsync(permissions, cancellationToken);

    public Task RefreshSubscriptionsAsync(CancellationToken cancellationToken) => connection.RefreshSubscriptionsAsync(cancellationToken);

    public Task UpdateAttributesAsync(IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken) =>
        connection.UpdateLocalParticipantAsync(attributes, cancellationToken: cancellationToken);

    public Task SendDataAsync(ReadOnlyMemory<byte> payload, string? topic, IReadOnlyList<string>? destinationIdentities, bool reliable, CancellationToken cancellationToken) =>
        connection.SendDataAsync(payload, topic, destinationIdentities, reliable, cancellationToken);

    public Task SendSipDtmfAsync(int code, string digit, IReadOnlyList<string>? destinationIdentities, CancellationToken cancellationToken) =>
        connection.SendSipDtmfAsync(code, digit, destinationIdentities, cancellationToken);

    public Task LeaveAsync(CancellationToken cancellationToken) => connection.LeaveAsync(cancellationToken);

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

/// <summary>
/// The membership lost its session and is recovering it (a resume or a full rejoin): every call of the room is
/// <see cref="HPD.Calls.CallState.Disconnected"/> until <see cref="LiveKitMembershipRecoveredEvent"/>.
/// </summary>
/// <remarks><see cref="LiveKitConnectionMembership"/> raises it when the connection starts reconnecting.</remarks>
internal sealed record LiveKitMembershipRecoveringEvent : LiveKitRoomEvent;

/// <summary>The membership recovered its session: the room is joined again and its calls connected.</summary>
internal sealed record LiveKitMembershipRecoveredEvent : LiveKitRoomEvent;
