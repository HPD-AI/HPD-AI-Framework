using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>Describes an audio track to publish with <see cref="LiveKitRoomConnection.PublishAudioTrackAsync"/>.</summary>
public sealed record LiveKitAudioTrackOptions
{
    /// <summary>
    /// Gets the client track id (<c>cid</c>): the <c>a=msid</c> track id the server matches the m-line by, unique among this
    /// connection's tracks and kept across reconnects; or null for a random one.
    /// </summary>
    public string? Cid { get; init; }

    /// <summary>Gets the track name other participants see.</summary>
    public string Name { get; init; } = "";

    /// <summary>Gets the track source. <see cref="LiveKitTrackSource.Microphone"/> by default.</summary>
    public LiveKitTrackSource Source { get; init; } = LiveKitTrackSource.Microphone;

    /// <summary>Gets a value indicating whether the track starts muted.</summary>
    public bool Muted { get; init; }

    /// <summary>
    /// Gets a value indicating whether the receivers may use Opus DTX (the answer's <c>usedtx=1</c>). True by default; false
    /// declares <c>TF_NO_DTX</c>.
    /// </summary>
    public bool Dtx { get; init; } = true;

    /// <summary>Gets a value indicating whether the track is stereo (<c>TF_STEREO</c>, the answer's <c>stereo=1</c>).</summary>
    public bool Stereo { get; init; }

    /// <summary>Gets the <c>a=msid</c> stream id, or null for one derived from the cid.</summary>
    public string? StreamId { get; init; }

    /// <summary>
    /// Gets the codecs of the track's transceiver (<see cref="WebRtcTransceiver.SetCodecPreferences"/>), a subset of the peer
    /// connection's, or null for the peer connection's. LiveKit's SFU forwards without transcoding, so publish Opus.
    /// </summary>
    public IReadOnlyList<RtpCodecCapability>? Codecs { get; init; }

    internal void Validate()
    {
        if (Cid is { } cid && (cid.Length is 0 or > 256 || cid.Any(c => c <= ' ' || c > '~')))
        {
            throw new ArgumentException("The cid must be 1-256 visible ASCII characters (it is an a=msid token).", "options.Cid");
        }

        if (StreamId is { } stream && (stream.Length is 0 or > 256 || stream.Any(c => c <= ' ' || c > '~')))
        {
            throw new ArgumentException("The stream id must be 1-256 visible ASCII characters (it is an a=msid token).", "options.StreamId");
        }

        ArgumentNullException.ThrowIfNull(Name, "options.Name");
        if (Source is not (LiveKitTrackSource.Microphone or LiveKitTrackSource.ScreenShareAudio or LiveKitTrackSource.Unknown))
        {
            throw new ArgumentException("An audio track's source must be Microphone, ScreenShareAudio or Unknown.", "options.Source");
        }
    }
}

/// <summary>
/// A track this side publishes. Write its RTP to <see cref="Stream"/> (the transceiver's plaintext path) once the
/// peer connection is connected. The track lives as long as it is published: a resume keeps it as it is, and a full rejoin
/// publishes it again with the same <see cref="Cid"/> on a new transceiver (<see cref="LiveKitLocalTrackRepublishedEvent"/>).
/// </summary>
public sealed class LiveKitLocalTrack
{
    internal LiveKitLocalTrack(string cid, string name, LiveKitTrackType kind, LiveKitTrackSource source, WebRtcTransceiver transceiver)
    {
        Cid = cid;
        Kind = kind;
        Name = name;
        Source = source;
        Transceiver = transceiver;
    }

    /// <summary>Gets the client track id.</summary>
    public string Cid { get; }

    /// <summary>Gets the media type of the track.</summary>
    public LiveKitTrackType Kind { get; }

    /// <summary>Gets the track name.</summary>
    public string Name { get; }

    /// <summary>Gets the track source.</summary>
    public LiveKitTrackSource Source { get; }

    /// <summary>Gets the server's track id (<c>TR_…</c>), set once published.</summary>
    public string Sid => Info?.Sid ?? "";

    /// <summary>Gets the track as the server published it, or null before.</summary>
    public LiveKitTrackInfo? Info { get; internal set; }

    /// <summary>Gets a value indicating whether the track is muted.</summary>
    public bool Muted { get; internal set; }

    /// <summary>Gets a value indicating whether the track is unpublished (by this side or the server).</summary>
    public bool IsUnpublished { get; internal set; }

    /// <summary>
    /// Gets the send-only transceiver of the track. A full rejoin publishes the track again on the new peer connection, with
    /// a new transceiver (<see cref="LiveKitLocalTrackRepublishedEvent"/>).
    /// </summary>
    public WebRtcTransceiver Transceiver { get; internal set; }

    /// <summary>Gets the sender of the track's current transceiver: an audio pipeline sends on it.</summary>
    public RtpSender Sender => Transceiver.Sender;

    /// <summary>Gets the media identifier of the track's m-line.</summary>
    public string Mid => Transceiver.Mid;
}

/// <summary>
/// A remote track this side receives: the publisher, the track, and the m-line it arrives on. RTP of the track comes
/// out of <see cref="Receiver"/>; it may carry Opus or RED, so decode by payload type.
/// </summary>
/// <param name="ParticipantIdentity">The publisher's identity.</param>
/// <param name="ParticipantSid">The publisher's participant id.</param>
/// <param name="Info">The track.</param>
/// <param name="Transceiver">The receive transceiver the server sends it on.</param>
public sealed record LiveKitRemoteTrack(string ParticipantIdentity, string ParticipantSid, LiveKitTrackInfo Info, WebRtcTransceiver Transceiver)
{
    /// <summary>Gets the track id.</summary>
    public string TrackSid => Info.Sid;

    /// <summary>Gets the media type of the track.</summary>
    public LiveKitTrackType Kind => Info.Type;

    /// <summary>Gets the media identifier of the m-line the track arrives on.</summary>
    public string Mid => Transceiver.Mid;

    /// <summary>Gets the receiver of the m-line: an audio pipeline reads the track's packets from it.</summary>
    public RtpReceiver Receiver => Transceiver.Receiver;
}

/// <summary>
/// Who may subscribe to this side's tracks (LiveKit <c>SubscriptionPermission</c>). Tracks are named by their client
/// track id (cid), so the permissions survive the server assigning new track ids; the connection resolves them and sends
/// them again after every publish and unpublish.
/// </summary>
/// <param name="AllParticipants">Whether every participant may subscribe to every track; <paramref name="Grants"/> are then ignored.</param>
/// <param name="Grants">Per participant, the tracks it may subscribe to.</param>
public sealed record LiveKitSubscriptionPermissions(bool AllParticipants, IReadOnlyList<LiveKitTrackPermission> Grants)
{
    /// <summary>Everyone may subscribe to every track (LiveKit's default).</summary>
    public static LiveKitSubscriptionPermissions Everyone { get; } = new(true, []);

    /// <summary>Nobody may subscribe to any track.</summary>
    public static LiveKitSubscriptionPermissions Nobody { get; } = new(false, []);
}

/// <summary>The tracks one participant may subscribe to.</summary>
/// <param name="ParticipantIdentity">The participant's identity.</param>
/// <param name="AllTracks">Whether it may subscribe to every track of this side.</param>
/// <param name="TrackCids">The client track ids of the tracks it may subscribe to, when not all.</param>
public sealed record LiveKitTrackPermission(string ParticipantIdentity, bool AllTracks, IReadOnlyList<string> TrackCids);
