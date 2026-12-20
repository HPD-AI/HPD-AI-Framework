using System.Collections.ObjectModel;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit;

/// <summary>What kind of client a participant is (LiveKit <c>ParticipantInfo.Kind</c>).</summary>
public enum LiveKitParticipantKind
{
    /// <summary>A regular client: a browser, mobile or server SDK user.</summary>
    Standard = 0,

    /// <summary>An ingress feeding an external stream into the room.</summary>
    Ingress = 1,

    /// <summary>An egress recording or streaming the room.</summary>
    Egress = 2,

    /// <summary>A phone call bridged in by LiveKit SIP.</summary>
    Sip = 3,

    /// <summary>An agent.</summary>
    Agent = 4,

    /// <summary>A connector (such as a WhatsApp or Twilio connector).</summary>
    Connector = 7,

    /// <summary>A bridge (such as an RTSP bridge).</summary>
    Bridge = 8,

    /// <summary>A kind this client does not know.</summary>
    Unknown = -1
}

/// <summary>A participant's connection state (LiveKit <c>ParticipantInfo.State</c>).</summary>
public enum LiveKitParticipantState
{
    /// <summary>Websocket connected, join response not yet sent.</summary>
    Joining = 0,

    /// <summary>The server sent the join response.</summary>
    Joined = 1,

    /// <summary>The participant's media connection is up.</summary>
    Active = 2,

    /// <summary>The participant left.</summary>
    Disconnected = 3
}

/// <summary>Why a participant or this client left a room (LiveKit <c>DisconnectReason</c>; values match the protocol).</summary>
public enum LiveKitDisconnectReason
{
    /// <summary>No reason given.</summary>
    Unknown = 0,

    /// <summary>The client left on its own.</summary>
    ClientInitiated = 1,

    /// <summary>Another participant joined with the same identity.</summary>
    DuplicateIdentity = 2,

    /// <summary>The server is shutting down.</summary>
    ServerShutdown = 3,

    /// <summary>The server API removed the participant.</summary>
    ParticipantRemoved = 4,

    /// <summary>The server API deleted the room.</summary>
    RoomDeleted = 5,

    /// <summary>The client's state was inconsistent with the server's; it must rejoin.</summary>
    StateMismatch = 6,

    /// <summary>The client could not complete the join.</summary>
    JoinFailure = 7,

    /// <summary>The participant moved to another server.</summary>
    Migration = 8,

    /// <summary>The signal connection closed unexpectedly.</summary>
    SignalClose = 9,

    /// <summary>The room was closed because every participant left.</summary>
    RoomClosed = 10,

    /// <summary>The SIP callee did not answer or was unavailable.</summary>
    UserUnavailable = 11,

    /// <summary>The SIP callee rejected the call (busy).</summary>
    UserRejected = 12,

    /// <summary>The SIP trunk failed.</summary>
    SipTrunkFailure = 13,

    /// <summary>The server timed out waiting for the participant's connection.</summary>
    ConnectionTimeout = 14,

    /// <summary>The participant's media failed.</summary>
    MediaFailure = 15,

    /// <summary>An agent failed.</summary>
    AgentError = 16
}

/// <summary>A track's media type.</summary>
public enum LiveKitTrackType
{
    /// <summary>Audio.</summary>
    Audio = 0,

    /// <summary>Video.</summary>
    Video = 1,

    /// <summary>A data track.</summary>
    Data = 2
}

/// <summary>Where a track comes from.</summary>
public enum LiveKitTrackSource
{
    /// <summary>Not stated.</summary>
    Unknown = 0,

    /// <summary>A camera.</summary>
    Camera = 1,

    /// <summary>A microphone.</summary>
    Microphone = 2,

    /// <summary>A shared screen.</summary>
    ScreenShare = 3,

    /// <summary>The audio of a shared screen.</summary>
    ScreenShareAudio = 4
}

/// <summary>A track's end-to-end encryption.</summary>
public enum LiveKitTrackEncryption
{
    /// <summary>Not end-to-end encrypted.</summary>
    None = 0,

    /// <summary>AES-GCM frame encryption.</summary>
    Gcm = 1,

    /// <summary>An application-defined frame encryption.</summary>
    Custom = 2
}

/// <summary>A participant's connection quality as the server measures it.</summary>
public enum LiveKitConnectionQuality
{
    /// <summary>Poor.</summary>
    Poor = 0,

    /// <summary>Good.</summary>
    Good = 1,

    /// <summary>Excellent.</summary>
    Excellent = 2,

    /// <summary>The connection is lost.</summary>
    Lost = 3
}

/// <summary>A room as the server describes it.</summary>
/// <param name="Sid">The room's server id (<c>RM_…</c>).</param>
/// <param name="Name">The room name.</param>
/// <param name="Metadata">The room metadata.</param>
/// <param name="NumParticipants">The number of participants the server counts.</param>
/// <param name="NumPublishers">The number of publishing participants.</param>
/// <param name="ActiveRecording">Whether the room is being recorded.</param>
/// <param name="CreatedAt">When the room was created.</param>
/// <param name="EmptyTimeout">How long the room stays open with no participants after its first, in seconds.</param>
/// <param name="DepartureTimeout">How long the room stays open after the last participant left, in seconds.</param>
/// <param name="MaxParticipants">The participant limit, or 0 for none.</param>
public sealed record LiveKitRoomInfo(
    string Sid,
    string Name,
    string Metadata,
    uint NumParticipants,
    uint NumPublishers,
    bool ActiveRecording,
    DateTimeOffset CreatedAt,
    uint EmptyTimeout,
    uint DepartureTimeout,
    uint MaxParticipants);

/// <summary>A published track as the server describes it.</summary>
/// <param name="Sid">The track's server id (<c>TR_…</c>).</param>
/// <param name="Name">The track name the publisher gave.</param>
/// <param name="Type">The media type.</param>
/// <param name="Source">Where the track comes from.</param>
/// <param name="Muted">Whether the publisher muted it.</param>
/// <param name="MimeType">The codec MIME type, such as <c>audio/opus</c>, when known.</param>
/// <param name="Mid">The publisher's media identifier for the track.</param>
/// <param name="Encryption">The track's end-to-end encryption; encrypted tracks are never subscribed.</param>
/// <param name="Stereo">Whether the audio is stereo.</param>
/// <param name="DtxDisabled">Whether Opus DTX is off.</param>
/// <param name="RedDisabled">Whether RED is off.</param>
/// <param name="Stream">The publisher's stream name, when given.</param>
/// <param name="Width">The video width in pixels the room reports, or 0 for audio and when not stated.</param>
/// <param name="Height">The video height in pixels the room reports, or 0 for audio and when not stated.</param>
/// <param name="Layers">The video layers the room reports (quality, size, bitrate); empty for audio.</param>
/// <param name="Codecs">The codecs the publisher offers the track in (MIME type and client track id); empty when not stated.</param>
public sealed record LiveKitTrackInfo(
    string Sid,
    string Name,
    LiveKitTrackType Type,
    LiveKitTrackSource Source,
    bool Muted,
    string MimeType,
    string Mid,
    LiveKitTrackEncryption Encryption,
    bool Stereo,
    bool DtxDisabled,
    bool RedDisabled,
    string Stream,
    int Width,
    int Height,
    IReadOnlyList<LiveKitVideoLayer> Layers,
    IReadOnlyList<LiveKitTrackCodec> Codecs);

/// <summary>A video quality tier of a track.</summary>
public enum LiveKitVideoQuality
{
    /// <summary>The lowest tier.</summary>
    Low = 0,

    /// <summary>The middle tier.</summary>
    Medium = 1,

    /// <summary>The highest tier.</summary>
    High = 2,

    /// <summary>The layer is off.</summary>
    Off = 3
}

/// <summary>One video layer of a remote track, as the room reports it.</summary>
/// <param name="Quality">The quality tier.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Bitrate">The bitrate in bits per second.</param>
public sealed record LiveKitVideoLayer(LiveKitVideoQuality Quality, int Width, int Height, int Bitrate);

/// <summary>One codec a track is published in, as the room reports it.</summary>
/// <param name="MimeType">The codec MIME type, such as <c>video/vp8</c>.</param>
/// <param name="Cid">The client track id of that codec's stream.</param>
public sealed record LiveKitTrackCodec(string MimeType, string Cid);

/// <summary>What a participant may do in the room.</summary>
/// <param name="CanSubscribe">Whether it may subscribe.</param>
/// <param name="CanPublish">Whether it may publish.</param>
/// <param name="CanPublishData">Whether it may send data.</param>
/// <param name="CanUpdateMetadata">Whether it may update its own metadata, name and attributes.</param>
/// <param name="Hidden">Whether it is hidden from other participants.</param>
/// <param name="Recorder">Whether it is a recorder.</param>
/// <param name="Agent">Whether it is an agent.</param>
/// <param name="CanPublishSources">The sources it may publish, or empty for any.</param>
public sealed record LiveKitParticipantPermission(
    bool CanSubscribe,
    bool CanPublish,
    bool CanPublishData,
    bool CanUpdateMetadata,
    bool Hidden,
    bool Recorder,
    bool Agent,
    IReadOnlyList<LiveKitTrackSource> CanPublishSources);

/// <summary>
/// A participant as the server last described it. Participants are identified by <see cref="Identity"/>: the
/// <see cref="Sid"/> changes when the participant rejoins after a full reconnect.
/// </summary>
/// <param name="Sid">The participant's server id for this membership (<c>PA_…</c>).</param>
/// <param name="Identity">The participant's identity, stable across its rejoins.</param>
/// <param name="Name">The display name.</param>
/// <param name="Metadata">The participant metadata.</param>
/// <param name="Kind">What kind of client it is.</param>
/// <param name="State">The connection state.</param>
/// <param name="Attributes">The participant attributes (for SIP participants, <c>sip.phoneNumber</c>, <c>sip.callStatus</c>, …).</param>
/// <param name="Tracks">The tracks it publishes.</param>
/// <param name="Version">The info version; the server increases it with every change.</param>
/// <param name="IsPublisher">Whether it publishes.</param>
/// <param name="JoinedAt">When it joined.</param>
/// <param name="DisconnectReason">Why it left, once <see cref="State"/> is <see cref="LiveKitParticipantState.Disconnected"/>.</param>
/// <param name="Permission">What it may do, when the server says.</param>
public sealed record LiveKitParticipantInfo(
    string Sid,
    string Identity,
    string Name,
    string Metadata,
    LiveKitParticipantKind Kind,
    LiveKitParticipantState State,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<LiveKitTrackInfo> Tracks,
    uint Version,
    bool IsPublisher,
    DateTimeOffset JoinedAt,
    LiveKitDisconnectReason DisconnectReason,
    LiveKitParticipantPermission? Permission)
{
    /// <summary>Finds a track by its server id.</summary>
    /// <returns>The track, or null when the participant does not publish it.</returns>
    public LiveKitTrackInfo? FindTrack(string trackSid)
    {
        foreach (LiveKitTrackInfo track in Tracks)
        {
            if (string.Equals(track.Sid, trackSid, StringComparison.Ordinal))
            {
                return track;
            }
        }

        return null;
    }
}

/// <summary>An active speaker as the server reports it.</summary>
/// <param name="ParticipantSid">The speaker's participant id.</param>
/// <param name="Identity">The speaker's identity, or null when the participant is not known.</param>
/// <param name="Level">The audio level, 0 (silent) to 1 (loudest).</param>
/// <param name="Active">Whether the participant is speaking; false removes it from the active speakers.</param>
public sealed record LiveKitSpeaker(string ParticipantSid, string? Identity, float Level, bool Active);

/// <summary>A participant's connection quality.</summary>
/// <param name="ParticipantSid">The participant id.</param>
/// <param name="Identity">The participant's identity, or null when the participant is not known.</param>
/// <param name="Quality">The quality.</param>
/// <param name="Score">The score the quality is derived from (1 to 5).</param>
public sealed record LiveKitParticipantQuality(string ParticipantSid, string? Identity, LiveKitConnectionQuality Quality, float Score);

/// <summary>Converts protocol messages into the public models.</summary>
internal static class LiveKitModelMapping
{
    private static readonly IReadOnlyDictionary<string, string> NoAttributes = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public static LiveKitRoomInfo ToRoomInfo(Room? room)
    {
        if (room is null)
        {
            return new LiveKitRoomInfo("", "", "", 0, 0, false, DateTimeOffset.UnixEpoch, 0, 0, 0);
        }

        DateTimeOffset created = room.CreationTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(room.CreationTimeMs)
            : DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, room.CreationTime));
        return new LiveKitRoomInfo(room.Sid, room.Name, room.Metadata, room.NumParticipants, room.NumPublishers, room.ActiveRecording,
            created, room.EmptyTimeout, room.DepartureTimeout, room.MaxParticipants);
    }

    public static LiveKitParticipantInfo ToParticipantInfo(ParticipantInfo info)
    {
        var tracks = new LiveKitTrackInfo[info.Tracks.Count];
        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i] = ToTrackInfo(info.Tracks[i]);
        }

        DateTimeOffset joined = info.JoinedAtMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(info.JoinedAtMs)
            : DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, info.JoinedAt));
        IReadOnlyDictionary<string, string> attributes = info.Attributes.Count == 0
            ? NoAttributes
            : new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(info.Attributes, StringComparer.Ordinal));
        return new LiveKitParticipantInfo(
            info.Sid,
            info.Identity,
            info.Name,
            info.Metadata,
            ToKind(info.Kind),
            (LiveKitParticipantState)info.State,
            attributes,
            tracks,
            info.Version,
            info.IsPublisher,
            joined,
            (LiveKitDisconnectReason)info.DisconnectReason,
            info.Permission is { } permission ? ToPermission(permission) : null);
    }

    public static LiveKitTrackInfo ToTrackInfo(TrackInfo track) => new(
        track.Sid,
        track.Name,
        (LiveKitTrackType)track.Type,
        (LiveKitTrackSource)track.Source,
        track.Muted,
        track.MimeType,
        track.Mid,
        (LiveKitTrackEncryption)track.Encryption,
        track.Stereo,
        track.DisableDtx,
        track.DisableRed,
        track.Stream,
        ClampToInt(track.Width),
        ClampToInt(track.Height),
        ToLayers(track.Layers),
        ToCodecs(track.Codecs));

    private static int ClampToInt(uint value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private static LiveKitVideoLayer[] ToLayers(List<VideoLayer> layers)
    {
        if (layers.Count == 0)
        {
            return [];
        }

        var result = new LiveKitVideoLayer[layers.Count];
        for (int i = 0; i < result.Length; i++)
        {
            VideoLayer layer = layers[i];
            result[i] = new LiveKitVideoLayer((LiveKitVideoQuality)layer.Quality, ClampToInt(layer.Width), ClampToInt(layer.Height), ClampToInt(layer.Bitrate));
        }

        return result;
    }

    private static LiveKitTrackCodec[] ToCodecs(List<SimulcastCodecInfo> codecs)
    {
        if (codecs.Count == 0)
        {
            return [];
        }

        var result = new LiveKitTrackCodec[codecs.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new LiveKitTrackCodec(codecs[i].MimeType, codecs[i].Cid);
        }

        return result;
    }

    public static LiveKitParticipantKind ToKind(ParticipantInfo.Types.Kind kind) => kind switch
    {
        ParticipantInfo.Types.Kind.Standard => LiveKitParticipantKind.Standard,
        ParticipantInfo.Types.Kind.Ingress => LiveKitParticipantKind.Ingress,
        ParticipantInfo.Types.Kind.Egress => LiveKitParticipantKind.Egress,
        ParticipantInfo.Types.Kind.Sip => LiveKitParticipantKind.Sip,
        ParticipantInfo.Types.Kind.Agent => LiveKitParticipantKind.Agent,
        ParticipantInfo.Types.Kind.Connector => LiveKitParticipantKind.Connector,
        ParticipantInfo.Types.Kind.Bridge => LiveKitParticipantKind.Bridge,
        _ => LiveKitParticipantKind.Unknown
    };

    public static TrackSource ToProto(LiveKitTrackSource source) => (TrackSource)source;

    private static LiveKitParticipantPermission ToPermission(ParticipantPermission permission)
    {
        var sources = new LiveKitTrackSource[permission.CanPublishSources.Count];
        for (int i = 0; i < sources.Length; i++)
        {
            sources[i] = (LiveKitTrackSource)permission.CanPublishSources[i];
        }

        return new LiveKitParticipantPermission(permission.CanSubscribe, permission.CanPublish, permission.CanPublishData,
            permission.CanUpdateMetadata, permission.Hidden, permission.Recorder, permission.Agent, sources);
    }
}
