using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>
/// Describes a track to publish with <see cref="LiveKitRoomConnection.PublishTrackAsync"/>: what every track has, and, as this
/// type itself, an audio track. A camera or a screen share is a <see cref="LiveKitVideoTrackOptions"/>.
/// </summary>
public record LiveKitTrackOptions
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

    /// <summary>
    /// Gets the name of the stream the track belongs to (its <c>a=msid</c> stream id, and <c>AddTrackRequest.stream</c>), or
    /// null for one derived from the cid. A voice and its picture have the same one, so that a browser may keep them in step.
    /// </summary>
    public string? StreamId { get; init; }

    /// <summary>
    /// Gets the codecs of the track's transceiver (<see cref="WebRtcTransceiver.SetCodecPreferences"/>), a subset of the peer
    /// connection's, or null for the peer connection's. LiveKit's SFU forwards without transcoding, so publish Opus.
    /// </summary>
    public IReadOnlyList<RtpCodecCapability>? Codecs { get; init; }

    internal virtual void Validate()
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
        if (this is LiveKitVideoTrackOptions)
        {
            return;
        }

        if (Source is not (LiveKitTrackSource.Microphone or LiveKitTrackSource.ScreenShareAudio or LiveKitTrackSource.Unknown))
        {
            throw new ArgumentException("An audio track's source must be Microphone, ScreenShareAudio or Unknown.", "options.Source");
        }
    }
}

/// <summary>
/// Describes a camera or screen share track: the size or sizes it is sent in, and the one codec. It is published once its size
/// is known, so the sizes are those of its first picture. <see cref="LiveKitTrackOptions.Dtx"/> and
/// <see cref="LiveKitTrackOptions.Stereo"/> are audio's and must keep their defaults.
/// </summary>
/// <remarks>
/// With more than one size the track is simulcast (RFC 8853): the sender gets one encoding for each size, with the rids
/// <c>q</c>, <c>h</c>, <c>f</c> of as many sizes (two sizes are <c>q</c> and <c>h</c>), and the server is told of one layer for each.
/// The server says which sizes are watched (<c>SubscribedQualityUpdate</c>); the connection turns the others off on the sender
/// (<see cref="RtpSuspendReason.NotWatched"/>). A size that is turned on again needs a keyframe of it.
/// </remarks>
public sealed record LiveKitVideoTrackOptions : LiveKitTrackOptions
{
    /// <summary>Initializes the options of a camera track.</summary>
    public LiveKitVideoTrackOptions() => Source = LiveKitTrackSource.Camera;

    /// <summary>
    /// Gets the sizes the track is sent in, one to three, smallest first: encoding <c>i</c> of the track's sender sends size
    /// <c>i</c>, and the last one is the size of the track.
    /// </summary>
    public required IReadOnlyList<LiveKitVideoSize> Sizes { get; init; }

    /// <summary>
    /// Gets a value indicating whether a track in VP9 or AV1 names VP8 as its backup, for viewers that cannot read the codec. When the
    /// server asks for it, the track gets a second sender (<see cref="LiveKitLocalTrack.Backup"/>), which the publisher sends the same
    /// pictures on from <see cref="LiveKitLocalTrackBackupStartedEvent"/>: set it only where that is done. The server then moves every
    /// viewer to the backup and turns the first codec off, or, in a room of many, asks for both.
    /// </summary>
    public bool HasBackup { get; init; }

    internal override void Validate()
    {
        base.Validate();
        if (Source is not (LiveKitTrackSource.Camera or LiveKitTrackSource.ScreenShare))
        {
            throw new ArgumentException("A video track's source must be Camera or ScreenShare.", "options.Source");
        }

        ArgumentNullException.ThrowIfNull(Sizes, "options.Sizes");
        ArgumentOutOfRangeException.ThrowIfLessThan(Sizes.Count, 1, "options.Sizes");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Sizes.Count, 3, "options.Sizes");
        long area = 0;
        foreach (LiveKitVideoSize size in Sizes)
        {
            ArgumentNullException.ThrowIfNull(size, "options.Sizes");
            size.Validate();
            if ((long)size.Width * size.Height <= area)
            {
                throw new ArgumentException("The sizes must be given smallest first, each larger than the one before.", "options.Sizes");
            }

            area = (long)size.Width * size.Height;
        }

        if (!Dtx || Stereo)
        {
            throw new ArgumentException("DTX and stereo are settings of audio tracks.", "options");
        }
    }
}

/// <summary>One size a video track is sent in.</summary>
public sealed record LiveKitVideoSize
{
    /// <summary>Gets the width of the size in pixels.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the height of the size in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>
    /// Gets how far the sender's encoding scales the source down to this size (<c>scaleResolutionDownBy</c>), at least 1.
    /// </summary>
    public double ScaleResolutionDownBy { get; init; } = 1;

    /// <summary>Gets the highest bit rate the size is sent at, in bits per second, as the server is told, or null when not stated.</summary>
    public int? Bitrate { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Width, "options.Sizes.Width");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Height, "options.Sizes.Height");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Width, 8192, "options.Sizes.Width");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Height, 8192, "options.Sizes.Height");
        if (!(ScaleResolutionDownBy >= 1) || double.IsInfinity(ScaleResolutionDownBy))
        {
            throw new ArgumentOutOfRangeException("options.Sizes.ScaleResolutionDownBy", ScaleResolutionDownBy, "The scale must be at least 1.");
        }

        if (Bitrate is <= 0)
        {
            throw new ArgumentOutOfRangeException("options.Sizes.Bitrate", Bitrate, "The bit rate must be above zero.");
        }
    }
}

/// <summary>
/// What this side wants of a subscribed video track (LiveKit <c>UpdateTrackSettings</c>). Each message replaces the one
/// before, so this is always the whole wish. A new subscription starts with <see cref="Disabled"/>: the server sends nothing
/// until <see cref="LiveKitRoomConnection.SetTrackSettingsAsync"/> says otherwise.
/// </summary>
public sealed record LiveKitTrackSettings
{
    /// <summary>Gets the settings of a track that is not wanted.</summary>
    public static LiveKitTrackSettings Off { get; } = new() { Disabled = true };

    /// <summary>Gets a value indicating whether the server sends nothing of the track.</summary>
    public bool Disabled { get; init; }

    /// <summary>Gets the widest picture wanted in pixels, or null without a limit.</summary>
    public int? MaxWidth { get; init; }

    /// <summary>Gets the highest picture wanted in pixels, or null without a limit.</summary>
    public int? MaxHeight { get; init; }

    /// <summary>Gets the most pictures a second wanted, or null without a limit. The server can only leave out temporal layers.</summary>
    public double? MaxFrameRate { get; init; }

    internal void Validate()
    {
        if (MaxWidth is <= 0 or > 8192 || MaxHeight is <= 0 or > 8192 || MaxFrameRate is <= 0)
        {
            throw new ArgumentException("The limits of track settings must be above zero, and the sizes at most 8192.", "settings");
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

    /// <summary>
    /// Gets a value indicating whether the server asks for any of the track: false once it said that nobody watches a video track,
    /// and every encoding of the sender is turned off (<see cref="RtpSuspendReason.NotWatched"/>). True until the server says
    /// otherwise, and for audio. <see cref="LiveKitLocalTrackWatchedChangedEvent"/> says when it changes.
    /// </summary>
    public bool IsWatched { get => Volatile.Read(ref watched); internal set => Volatile.Write(ref watched, value); }

    private bool watched = true;

    /// <summary>
    /// Gets the index of the largest encoding of <see cref="Sender"/> the server asks for, -1 when it asks for none. Until the
    /// server says otherwise, and for audio, it is the last one. The server names sizes by rank, not in pixels
    /// (<c>SubscribedQualityUpdate</c>). <see cref="LiveKitLocalTrackWatchedChangedEvent"/> says when it changes.
    /// </summary>
    public int LargestWatchedEncoding
    {
        get
        {
            int largest = Volatile.Read(ref largestWatched);
            return largest == AllWatched ? Math.Max(Sender.EncodingCount - 1, 0) : largest;
        }
    }

    internal const int AllWatched = int.MaxValue;

    private int largestWatched = AllWatched;

    internal int LargestWatched { get => Volatile.Read(ref largestWatched); set => Volatile.Write(ref largestWatched, value); }

    /// <summary>Gets a value indicating whether the track is unpublished (by this side or the server).</summary>
    public bool IsUnpublished { get; internal set; }

    /// <summary>
    /// Gets the send-only transceiver of the track. A full rejoin publishes the track again on the new peer connection, with
    /// a new transceiver (<see cref="LiveKitLocalTrackRepublishedEvent"/>).
    /// </summary>
    public WebRtcTransceiver Transceiver { get; internal set; }

    /// <summary>Gets the sender of the track's current transceiver: a media pipeline sends on it.</summary>
    public RtpSender Sender => Transceiver.Sender;

    /// <summary>
    /// Gets the send-only transceiver of the track's backup codec (<see cref="LiveKitVideoTrackOptions.HasBackup"/>), once the server asked
    /// for it and it is negotiated; otherwise null. A full rejoin takes it away, until the server asks again.
    /// </summary>
    public WebRtcTransceiver? Backup { get => Volatile.Read(ref backup); internal set => Volatile.Write(ref backup, value); }

    private WebRtcTransceiver? backup;

    /// <summary>Gets the media identifier of the track's m-line.</summary>
    public string Mid => Transceiver.Mid;
}

/// <summary>
/// A remote track this side receives: the publisher, the track, and the m-line it arrives on. RTP of the track comes
/// out of <see cref="Receiver"/>; audio may carry Opus or RED, so decode by payload type.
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

    /// <summary>Gets the receiver of the m-line: a media pipeline reads the track's packets from it.</summary>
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
