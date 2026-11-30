#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Media.Sdp;
using HPD.Media.Stun;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.WebRTC;

/// <summary>
/// Identifies a WebRTC session description type.
/// </summary>
public enum WebRtcSessionDescriptionType
{
    Offer = 0,
    Answer = 1,
    Rollback = 2
}

/// <summary>
/// Represents a WebRTC session description.
/// </summary>
public readonly struct WebRtcSessionDescription
{
    /// <summary>Gets the description type.</summary>
    public required WebRtcSessionDescriptionType Type { get; init; }

    /// <summary>Gets the SDP text.</summary>
    public required string Sdp { get; init; }
}

/// <summary>
/// Represents a WebRTC ICE candidate message.
/// </summary>
public readonly struct WebRtcIceCandidate
{
    /// <summary>Gets the candidate attribute value.</summary>
    public required string Candidate { get; init; }

    /// <summary>Gets the SDP media identifier when present.</summary>
    public string? SdpMid { get; init; }

    /// <summary>Gets the SDP m-line index when present.</summary>
    public int? SdpMLineIndex { get; init; }
}

/// <summary>
/// Identifies a WebRTC signaling event kind without requiring subclass allocation.
/// </summary>
public enum WebRtcSignalEventKind
{
    RemoteDescriptionReceived = 0,
    RemoteIceCandidateReceived = 1,
    RemoteEndOfCandidatesReceived = 2,
    SignalingDisconnected = 3,
    SignalingProtocolError = 4
}

/// <summary>
/// Represents a WebRTC signaling event.
/// </summary>
public readonly struct WebRtcSignalEvent
{
    /// <summary>Gets the event kind.</summary>
    public required WebRtcSignalEventKind Kind { get; init; }

    /// <summary>Gets the remote description for description events.</summary>
    public WebRtcSessionDescription Description { get; init; }

    /// <summary>Gets the remote candidate for candidate events.</summary>
    public WebRtcIceCandidate Candidate { get; init; }

    /// <summary>Gets the negotiation identifier when present.</summary>
    public string? NegotiationId { get; init; }

    /// <summary>Gets a reason or protocol error message when present.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// Exchanges WebRTC session descriptions and ICE candidates.
/// </summary>
public interface IWebRtcSignalingChannel
{
    /// <summary>Reads one signaling event, or null when signaling completes.</summary>
    ValueTask<WebRtcSignalEvent?> ReadEventAsync(CancellationToken cancellationToken = default);

    /// <summary>Sends a local session description.</summary>
    ValueTask SendSessionDescriptionAsync(
        WebRtcSessionDescription description,
        string negotiationId,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a local ICE candidate.</summary>
    ValueTask SendIceCandidateAsync(WebRtcIceCandidate candidate, CancellationToken cancellationToken = default);

    /// <summary>Sends an end-of-candidates signal.</summary>
    ValueTask SendEndOfCandidatesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads and writes browser-facing WebRTC signaling payloads without reflection-based serializers.
/// </summary>
public static class WebRtcSignalingJson
{
    /// <summary>
    /// Writes a WebRTC session description JSON object.
    /// </summary>
    public static void WriteSessionDescription(in WebRtcSessionDescription description, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidateSessionDescription(description);
        using var writer = new Utf8JsonWriter(destination);
        WriteSessionDescriptionObject(writer, description);
    }

    private static void WriteSessionDescriptionObject(Utf8JsonWriter writer, in WebRtcSessionDescription description)
    {
        writer.WriteStartObject();
        writer.WriteString("type", FormatDescriptionType(description.Type));
        writer.WriteString("sdp", description.Sdp);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Attempts to parse a WebRTC session description JSON object.
    /// </summary>
    public static bool TryParseSessionDescription(ReadOnlySpan<byte> utf8Json, out WebRtcSessionDescription description)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Json);
            if (!reader.Read())
            {
                description = default;
                return false;
            }

            return TryReadSessionDescriptionObject(ref reader, out description) &&
                HasNoTrailingTokens(ref reader);
        }
        catch (JsonException)
        {
            description = default;
            return false;
        }
    }

    private static bool TryReadSessionDescriptionObject(
        ref Utf8JsonReader reader,
        out WebRtcSessionDescription description)
    {
        description = default;
        string? type = null;
        string? sdp = null;

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            string? propertyName = reader.GetString();
            if (!reader.Read())
            {
                return false;
            }

            switch (propertyName)
            {
                case "type" when reader.TokenType == JsonTokenType.String:
                    type = reader.GetString();
                    break;
                case "sdp" when reader.TokenType == JsonTokenType.String:
                    sdp = reader.GetString();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (type is null ||
            string.IsNullOrWhiteSpace(sdp) ||
            !TryParseDescriptionType(type, out WebRtcSessionDescriptionType descriptionType))
        {
            return false;
        }

        description = new WebRtcSessionDescription
        {
            Type = descriptionType,
            Sdp = sdp
        };
        return true;
    }

    /// <summary>
    /// Writes a WebRTC ICE candidate JSON object.
    /// </summary>
    public static void WriteIceCandidate(in WebRtcIceCandidate candidate, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidateIceCandidate(candidate);
        using var writer = new Utf8JsonWriter(destination);
        WriteIceCandidateObject(writer, candidate);
    }

    private static void WriteIceCandidateObject(Utf8JsonWriter writer, in WebRtcIceCandidate candidate)
    {
        writer.WriteStartObject();
        writer.WriteString("candidate", candidate.Candidate);
        if (candidate.SdpMid is not null)
        {
            writer.WriteString("sdpMid", candidate.SdpMid);
        }

        if (candidate.SdpMLineIndex is not null)
        {
            writer.WriteNumber("sdpMLineIndex", candidate.SdpMLineIndex.Value);
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Attempts to parse a WebRTC ICE candidate JSON object.
    /// </summary>
    public static bool TryParseIceCandidate(ReadOnlySpan<byte> utf8Json, out WebRtcIceCandidate candidate)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Json);
            if (!reader.Read())
            {
                candidate = default;
                return false;
            }

            return TryReadIceCandidateObject(ref reader, out candidate) &&
                HasNoTrailingTokens(ref reader);
        }
        catch (JsonException)
        {
            candidate = default;
            return false;
        }
    }

    private static bool TryReadIceCandidateObject(ref Utf8JsonReader reader, out WebRtcIceCandidate candidate)
    {
        candidate = default;
        string? candidateText = null;
        string? sdpMid = null;
        int? sdpMLineIndex = null;

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            string? propertyName = reader.GetString();
            if (!reader.Read())
            {
                return false;
            }

            switch (propertyName)
            {
                case "candidate" when reader.TokenType == JsonTokenType.String:
                    candidateText = reader.GetString();
                    break;
                case "sdpMid" when reader.TokenType == JsonTokenType.String:
                    sdpMid = reader.GetString();
                    break;
                case "sdpMid" when reader.TokenType == JsonTokenType.Null:
                    sdpMid = null;
                    break;
                case "sdpMLineIndex" when reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int value):
                    sdpMLineIndex = value;
                    break;
                case "sdpMLineIndex" when reader.TokenType == JsonTokenType.Null:
                    sdpMLineIndex = null;
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (candidateText is null ||
            string.IsNullOrWhiteSpace(candidateText) ||
            (sdpMid is not null && string.IsNullOrWhiteSpace(sdpMid)) ||
            sdpMLineIndex is < 0)
        {
            return false;
        }

        candidate = new WebRtcIceCandidate
        {
            Candidate = candidateText,
            SdpMid = sdpMid,
            SdpMLineIndex = sdpMLineIndex
        };
        return true;
    }

    /// <summary>
    /// Writes one WebRTC signaling event envelope.
    /// </summary>
    public static void WriteSignalEvent(in WebRtcSignalEvent signalEvent, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidateSignalEvent(signalEvent);
        using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();
        writer.WriteString("kind", FormatSignalEventKind(signalEvent.Kind));
        if (signalEvent.NegotiationId is not null)
        {
            writer.WriteString("negotiationId", signalEvent.NegotiationId);
        }

        if (signalEvent.Message is not null)
        {
            writer.WriteString("message", signalEvent.Message);
        }

        switch (signalEvent.Kind)
        {
            case WebRtcSignalEventKind.RemoteDescriptionReceived:
                writer.WritePropertyName("description");
                WriteSessionDescriptionObject(writer, signalEvent.Description);
                break;
            case WebRtcSignalEventKind.RemoteIceCandidateReceived:
                writer.WritePropertyName("candidate");
                WriteIceCandidateObject(writer, signalEvent.Candidate);
                break;
        }

        writer.WriteEndObject();
    }

    private static void ValidateSignalEvent(in WebRtcSignalEvent signalEvent)
    {
        _ = FormatSignalEventKind(signalEvent.Kind);
        switch (signalEvent.Kind)
        {
            case WebRtcSignalEventKind.RemoteDescriptionReceived:
                ValidateSessionDescription(signalEvent.Description);
                break;
            case WebRtcSignalEventKind.RemoteIceCandidateReceived:
                ValidateIceCandidate(signalEvent.Candidate);
                break;
        }
    }

    private static void ValidateSessionDescription(in WebRtcSessionDescription description)
    {
        _ = FormatDescriptionType(description.Type);
        if (string.IsNullOrWhiteSpace(description.Sdp))
        {
            throw new ArgumentException("The WebRTC session description SDP must not be empty.", nameof(description));
        }
    }

    private static void ValidateIceCandidate(in WebRtcIceCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.Candidate))
        {
            throw new ArgumentException("The WebRTC ICE candidate value must not be empty.", nameof(candidate));
        }

        if (candidate.SdpMid is not null && string.IsNullOrWhiteSpace(candidate.SdpMid))
        {
            throw new ArgumentException("The WebRTC ICE candidate SDP mid must not be empty when provided.", nameof(candidate));
        }

        if (candidate.SdpMLineIndex is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidate), candidate.SdpMLineIndex, "The WebRTC ICE candidate SDP m-line index must not be negative.");
        }
    }

    /// <summary>
    /// Attempts to parse one WebRTC signaling event envelope.
    /// </summary>
    public static bool TryParseSignalEvent(ReadOnlySpan<byte> utf8Json, out WebRtcSignalEvent signalEvent)
    {
        try
        {
            signalEvent = default;
            var reader = new Utf8JsonReader(utf8Json);
            string? kind = null;
            string? negotiationId = null;
            string? message = null;
            WebRtcSessionDescription description = default;
            WebRtcIceCandidate candidate = default;
            bool hasDescription = false;
            bool hasCandidate = false;

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                string? propertyName = reader.GetString();
                if (!reader.Read())
                {
                    return false;
                }

                switch (propertyName)
                {
                    case "kind" when reader.TokenType == JsonTokenType.String:
                        kind = reader.GetString();
                        break;
                    case "negotiationId" when reader.TokenType == JsonTokenType.String:
                        negotiationId = reader.GetString();
                        break;
                    case "negotiationId" when reader.TokenType == JsonTokenType.Null:
                        negotiationId = null;
                        break;
                    case "message" when reader.TokenType == JsonTokenType.String:
                        message = reader.GetString();
                        break;
                    case "message" when reader.TokenType == JsonTokenType.Null:
                        message = null;
                        break;
                    case "description":
                        if (!TryReadSessionDescriptionObject(ref reader, out description))
                        {
                            return false;
                        }

                        hasDescription = true;
                        break;
                    case "candidate":
                        if (!TryReadIceCandidateObject(ref reader, out candidate))
                        {
                            return false;
                        }

                        hasCandidate = true;
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (kind is null || !TryParseSignalEventKind(kind, out WebRtcSignalEventKind eventKind))
            {
                return false;
            }

            if (eventKind == WebRtcSignalEventKind.RemoteDescriptionReceived && !hasDescription)
            {
                return false;
            }

            if (eventKind == WebRtcSignalEventKind.RemoteIceCandidateReceived && !hasCandidate)
            {
                return false;
            }

            signalEvent = new WebRtcSignalEvent
            {
                Kind = eventKind,
                Description = description,
                Candidate = candidate,
                NegotiationId = negotiationId,
                Message = message
            };
            return HasNoTrailingTokens(ref reader);
        }
        catch (JsonException)
        {
            signalEvent = default;
            return false;
        }
    }

    private static bool HasNoTrailingTokens(ref Utf8JsonReader reader)
    {
        return !reader.Read();
    }

    private static string FormatDescriptionType(WebRtcSessionDescriptionType type)
    {
        return type switch
        {
            WebRtcSessionDescriptionType.Offer => "offer",
            WebRtcSessionDescriptionType.Answer => "answer",
            WebRtcSessionDescriptionType.Rollback => "rollback",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported WebRTC session description type.")
        };
    }

    private static bool TryParseDescriptionType(string value, out WebRtcSessionDescriptionType type)
    {
        type = value.ToLowerInvariant() switch
        {
            "offer" => WebRtcSessionDescriptionType.Offer,
            "answer" => WebRtcSessionDescriptionType.Answer,
            "rollback" => WebRtcSessionDescriptionType.Rollback,
            _ => (WebRtcSessionDescriptionType)(-1)
        };
        return type != (WebRtcSessionDescriptionType)(-1);
    }

    private static string FormatSignalEventKind(WebRtcSignalEventKind kind)
    {
        return kind switch
        {
            WebRtcSignalEventKind.RemoteDescriptionReceived => "remoteDescriptionReceived",
            WebRtcSignalEventKind.RemoteIceCandidateReceived => "remoteIceCandidateReceived",
            WebRtcSignalEventKind.RemoteEndOfCandidatesReceived => "remoteEndOfCandidatesReceived",
            WebRtcSignalEventKind.SignalingDisconnected => "signalingDisconnected",
            WebRtcSignalEventKind.SignalingProtocolError => "signalingProtocolError",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported WebRTC signal event kind.")
        };
    }

    private static bool TryParseSignalEventKind(string value, out WebRtcSignalEventKind kind)
    {
        kind = value switch
        {
            "remoteDescriptionReceived" => WebRtcSignalEventKind.RemoteDescriptionReceived,
            "remoteIceCandidateReceived" => WebRtcSignalEventKind.RemoteIceCandidateReceived,
            "remoteEndOfCandidatesReceived" => WebRtcSignalEventKind.RemoteEndOfCandidatesReceived,
            "signalingDisconnected" => WebRtcSignalEventKind.SignalingDisconnected,
            "signalingProtocolError" => WebRtcSignalEventKind.SignalingProtocolError,
            _ => (WebRtcSignalEventKind)(-1)
        };
        return kind != (WebRtcSignalEventKind)(-1);
    }
}

/// <summary>
/// Identifies the remote DTLS setup role signaled by SDP.
/// </summary>
public enum WebRtcDtlsSetup
{
    Unknown = 0,
    Active = 1,
    Passive = 2,
    ActPass = 3,
    HoldConn = 4
}

/// <summary>
/// Represents one WebRTC media section after SDP has been parsed into typed control-plane values.
/// </summary>
public readonly struct WebRtcMediaDescription
{
    /// <summary>Gets the SDP media section.</summary>
    public required SdpMediaSection SdpMedia { get; init; }

    /// <summary>Gets the media identifier.</summary>
    public string? Mid { get; init; }

    /// <summary>Gets the resolved ICE credentials for this media section.</summary>
    public IceCredentials? IceCredentials { get; init; }

    /// <summary>Gets the expected peer identity from the resolved SDP fingerprint.</summary>
    public ExpectedPeerIdentity? ExpectedPeerIdentity { get; init; }

    /// <summary>Gets the remote DTLS setup role.</summary>
    public WebRtcDtlsSetup Setup { get; init; }

    /// <summary>Gets parsed remote ICE candidates for this media section.</summary>
    public ReadOnlyMemory<IceCandidate> IceCandidates { get; init; }

    /// <summary>
    /// Gets a value indicating whether the m-line is rejected: port 0 without <c>a=bundle-only</c>.
    /// A bundle-only m-line also carries port 0 but is still offered (RFC 8843 section 6).
    /// </summary>
    public bool IsRejected => IsRejectedSection(SdpMedia);

    internal static bool IsRejectedSection(in SdpMediaSection media)
    {
        if (media.Port != 0)
        {
            return false;
        }

        foreach (SdpAttribute attribute in media.Attributes.Span)
        {
            if (attribute.Name.Equals("bundle-only", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Represents a WebRTC session description parsed into typed negotiation data.
/// </summary>
public readonly struct WebRtcParsedSessionDescription
{
    /// <summary>Gets the original browser-facing description.</summary>
    public required WebRtcSessionDescription Description { get; init; }

    /// <summary>Gets the parsed SDP session.</summary>
    public required SdpSessionDescription Sdp { get; init; }

    /// <summary>Gets the parsed WebRTC media descriptions.</summary>
    public required ReadOnlyMemory<WebRtcMediaDescription> MediaDescriptions { get; init; }
}

/// <summary>
/// Parses browser-facing WebRTC SDP into typed negotiation values for WebRTC internals.
/// </summary>
public static class WebRtcSdpNegotiation
{
    /// <summary>
    /// Attempts to parse a WebRTC session description and derive typed media negotiation values.
    /// </summary>
    public static bool TryParse(
        in WebRtcSessionDescription description,
        ISdpParser parser,
        out WebRtcParsedSessionDescription parsedDescription,
        out SdpStatus status)
    {
        ArgumentNullException.ThrowIfNull(parser);
        parsedDescription = default;

        if (!IsValidSessionDescription(description))
        {
            status = SdpStatus.InvalidSyntax;
            return false;
        }

        status = parser.TryParse(description.Sdp, out SdpSessionDescription sdp);
        if (status != SdpStatus.Success)
        {
            return false;
        }

        var mediaDescriptions = new WebRtcMediaDescription[sdp.MediaSections.Length];
        for (int i = 0; i < sdp.MediaSections.Length; i++)
        {
            SdpMediaSection media = sdp.MediaSections.Span[i];
            if (!TryCreateMediaDescription(sdp, media, out mediaDescriptions[i]))
            {
                status = SdpStatus.InvalidSyntax;
                return false;
            }
        }

        parsedDescription = new WebRtcParsedSessionDescription
        {
            Description = description,
            Sdp = sdp,
            MediaDescriptions = mediaDescriptions
        };
        status = SdpStatus.Success;
        return true;
    }

    private static bool IsValidSessionDescription(in WebRtcSessionDescription description)
    {
        return description.Type is WebRtcSessionDescriptionType.Offer or WebRtcSessionDescriptionType.Answer &&
            !string.IsNullOrWhiteSpace(description.Sdp);
    }

    private static bool TryCreateMediaDescription(
        in SdpSessionDescription session,
        in SdpMediaSection media,
        out WebRtcMediaDescription description)
    {
        description = default;

        // A rejected m-line (port 0 without bundle-only) has no transport of its own, so it may
        // omit ICE credentials, fingerprint, and DTLS setup.
        bool rejected = WebRtcMediaDescription.IsRejectedSection(media);
        IceCredentials? credentials = null;
        ExpectedPeerIdentity? identity = null;
        if (TryGetIceCredentials(session, media, out IceCredentials resolvedCredentials))
        {
            credentials = resolvedCredentials;
        }
        else if (!rejected)
        {
            return false;
        }

        if (TryGetExpectedPeerIdentity(session, media, out ExpectedPeerIdentity resolvedIdentity))
        {
            identity = resolvedIdentity;
        }
        else if (!rejected)
        {
            return false;
        }

        var candidates = new IceCandidate[media.IceCandidates.Length];
        for (int i = 0; i < media.IceCandidates.Length; i++)
        {
            string candidateText = media.IceCandidates.Span[i];
            if (!IceCandidateParser.TryParse(
                    candidateText,
                    media.Mid,
                    out candidates[i],
                    out IceCandidateRejectReason rejectReason) ||
                rejectReason != IceCandidateRejectReason.None)
            {
                return false;
            }
        }

        if (!TryParseSetup(media.Setup ?? GetSessionSetup(session), out WebRtcDtlsSetup setup) ||
            (setup == WebRtcDtlsSetup.Unknown && !rejected))
        {
            return false;
        }

        description = new WebRtcMediaDescription
        {
            SdpMedia = media,
            Mid = media.Mid,
            IceCredentials = credentials,
            ExpectedPeerIdentity = identity,
            Setup = setup,
            IceCandidates = candidates
        };
        return true;
    }

    private static string? GetSessionSetup(in SdpSessionDescription session)
    {
        // RFC 4145 section 4 allows a=setup at session level as the default for every m-line.
        foreach (SdpAttribute attribute in session.Attributes.Span)
        {
            if (attribute.Name.Equals("setup", StringComparison.Ordinal))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    private static bool TryGetIceCredentials(
        in SdpSessionDescription session,
        in SdpMediaSection media,
        out IceCredentials credentials)
    {
        string? usernameFragment = media.IceUsernameFragment ?? session.IceUsernameFragment;
        string? password = media.IcePassword ?? session.IcePassword;
        if (string.IsNullOrWhiteSpace(usernameFragment) || string.IsNullOrWhiteSpace(password))
        {
            credentials = default;
            return false;
        }

        credentials = new IceCredentials
        {
            UsernameFragment = usernameFragment,
            Password = password
        };
        return true;
    }

    private static bool TryGetExpectedPeerIdentity(
        in SdpSessionDescription session,
        in SdpMediaSection media,
        out ExpectedPeerIdentity identity)
    {
        ReadOnlyMemory<SdpFingerprint> fingerprints = media.Fingerprints.IsEmpty
            ? session.Fingerprints
            : media.Fingerprints;
        if (fingerprints.IsEmpty)
        {
            identity = default;
            return false;
        }

        SdpFingerprint fingerprint = fingerprints.Span[0];
        CertificateFingerprintAlgorithm algorithm = ParseFingerprintAlgorithm(fingerprint.Algorithm);
        if (algorithm == CertificateFingerprintAlgorithm.Unknown || fingerprint.Fingerprint.IsEmpty)
        {
            identity = default;
            return false;
        }

        identity = new ExpectedPeerIdentity
        {
            FingerprintAlgorithm = algorithm,
            Fingerprint = fingerprint.Fingerprint
        };
        return true;
    }

    private static CertificateFingerprintAlgorithm ParseFingerprintAlgorithm(string algorithm)
    {
        return algorithm.ToLowerInvariant() switch
        {
            "sha-256" or "sha256" => CertificateFingerprintAlgorithm.Sha256,
            "sha-384" or "sha384" => CertificateFingerprintAlgorithm.Sha384,
            "sha-512" or "sha512" => CertificateFingerprintAlgorithm.Sha512,
            _ => CertificateFingerprintAlgorithm.Unknown
        };
    }

    private static bool TryParseSetup(string? setup, out WebRtcDtlsSetup parsedSetup)
    {
        parsedSetup = setup?.ToLowerInvariant() switch
        {
            "active" => WebRtcDtlsSetup.Active,
            "passive" => WebRtcDtlsSetup.Passive,
            "actpass" => WebRtcDtlsSetup.ActPass,
            "holdconn" => WebRtcDtlsSetup.HoldConn,
            _ => WebRtcDtlsSetup.Unknown
        };

        return setup is null || parsedSetup != WebRtcDtlsSetup.Unknown;
    }
}

/// <summary>
/// Configures one local WebRTC audio description: the profile-neutral audio in <see cref="Audio"/>,
/// plus what the WebRTC profile adds (ICE, the DTLS fingerprint and setup, candidates, RTCP mux).
/// </summary>
public sealed class WebRtcDescriptionOptions
{
    /// <summary>Gets the local audio: codecs, direction, and header extensions.</summary>
    public required SdpAudioOfferOptions Audio { get; init; }

    /// <summary>Gets the SDP origin value.</summary>
    public string Origin { get; init; } = "- 0 0 IN IP4 127.0.0.1";

    /// <summary>Gets the SDP session name.</summary>
    public string SessionName { get; init; } = "-";

    /// <summary>Gets the RTP transport profile.</summary>
    public string Protocol { get; init; } = "UDP/TLS/RTP/SAVPF";

    /// <summary>Gets the local ICE credentials.</summary>
    public required IceCredentials LocalIceCredentials { get; init; }

    /// <summary>Gets the local DTLS certificate used to publish the SDP fingerprint.</summary>
    public required LocalCertificate LocalCertificate { get; init; }

    /// <summary>Gets the certificate fingerprint algorithm to publish.</summary>
    public CertificateFingerprintAlgorithm FingerprintAlgorithm { get; init; } = CertificateFingerprintAlgorithm.Sha256;

    /// <summary>Gets the local DTLS setup attribute.</summary>
    public WebRtcDtlsSetup Setup { get; init; } = WebRtcDtlsSetup.ActPass;

    /// <summary>Gets local ICE candidates.</summary>
    public ReadOnlyMemory<IceCandidate> LocalCandidates { get; init; }

    /// <summary>Gets a value indicating whether end-of-candidates should be written.</summary>
    public bool EndOfCandidates { get; init; }

    /// <summary>Gets a value indicating whether RTP and RTCP are multiplexed.</summary>
    public bool RtcpMux { get; init; } = true;

    /// <summary>Gets a value indicating whether reduced-size RTCP is requested.</summary>
    public bool RtcpReducedSize { get; init; } = true;

    /// <summary>Gets local MSID declarations.</summary>
    public ReadOnlyMemory<SdpMsid> Msids { get; init; }
}

/// <summary>
/// Writes local WebRTC SDP offers and answers: the WebRTC profile over <see cref="SdpAudioNegotiation"/>.
/// </summary>
public static class WebRtcSessionDescriptionBuilder
{
    private static readonly SdpConnectionData DummyConnection = new()
    {
        AddressType = SdpAddressType.IP4,
        Address = "0.0.0.0"
    };

    /// <summary>Attempts to create a local WebRTC offer.</summary>
    public static bool TryCreateOffer(
        WebRtcDescriptionOptions options,
        ISdpWriter writer,
        out WebRtcSessionDescription description,
        out SdpStatus status)
    {
        description = default;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Audio);
        ArgumentNullException.ThrowIfNull(writer);

        // WebRTC bundles by mid (RFC 8829 section 5.2.1), so the offered audio must carry one.
        if (options.Audio.Mid is not { } mid)
        {
            status = SdpStatus.MissingRequiredAttribute;
            return false;
        }

        SdpMediaSection offered = SdpAudioNegotiation.CreateOffer(options.Audio, options.Protocol);
        if (!TryAddProfile(options, offered, options.Setup, out SdpMediaSection audio))
        {
            status = SdpStatus.InvalidSyntax;
            return false;
        }

        return TryWriteDescription(
            WebRtcSessionDescriptionType.Offer,
            options,
            writer,
            new[] { mid },
            new[] { audio },
            out description,
            out status);
    }

    /// <summary>
    /// Attempts to create a local WebRTC answer for a parsed remote offer.
    /// </summary>
    /// <remarks>
    /// The answer accepts the first live audio m-line whose DTLS setup and codecs can be negotiated,
    /// and answers every other m-line as rejected (port 0, inactive) in the offer's order, as
    /// RFC 3264 section 6 requires. Accepted codecs and RTP header extensions use the identifiers
    /// the remote offer assigned, so packets the browser sends map back to the negotiated formats.
    /// </remarks>
    public static bool TryCreateAnswer(
        in WebRtcParsedSessionDescription remoteOffer,
        WebRtcDescriptionOptions options,
        ISdpWriter writer,
        out WebRtcSessionDescription description,
        out SdpStatus status)
    {
        description = default;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Audio);
        ArgumentNullException.ThrowIfNull(writer);

        if (remoteOffer.Description.Type != WebRtcSessionDescriptionType.Offer ||
            remoteOffer.MediaDescriptions.IsEmpty)
        {
            status = SdpStatus.InvalidSyntax;
            return false;
        }

        ReadOnlySpan<WebRtcMediaDescription> remoteMedia = remoteOffer.MediaDescriptions.Span;
        int audioIndex = -1;
        WebRtcDtlsSetup answerSetup = WebRtcDtlsSetup.Unknown;
        SdpMediaSection answered = default;
        for (int i = 0; i < remoteMedia.Length; i++)
        {
            ref readonly WebRtcMediaDescription candidate = ref remoteMedia[i];
            if (audioIndex >= 0 ||
                candidate.SdpMedia.Kind != SdpMediaKind.Audio ||
                candidate.IsRejected ||
                !TryResolveAnswerSetup(candidate.Setup, options.Setup, out WebRtcDtlsSetup setup) ||
                !SdpAudioNegotiation.TryAnswer(candidate.SdpMedia, options.Audio, options.Protocol, out SdpMediaSection section))
            {
                continue;
            }

            audioIndex = i;
            answerSetup = setup;
            answered = section;
        }

        if (audioIndex < 0)
        {
            status = SdpStatus.UnsupportedMediaProfile;
            return false;
        }

        if (!TryAddProfile(options, answered, answerSetup, out SdpMediaSection audio))
        {
            status = SdpStatus.InvalidSyntax;
            return false;
        }

        var sections = new SdpMediaSection[remoteMedia.Length];
        for (int i = 0; i < remoteMedia.Length; i++)
        {
            sections[i] = i == audioIndex
                ? audio
                : SdpAudioNegotiation.CreateRejected(remoteMedia[i].SdpMedia);
        }

        string[] bundleMids = audio.Mid is { } mid && ContainsMid(remoteOffer.Sdp.BundleMids.Span, mid)
            ? new[] { mid }
            : [];

        return TryWriteDescription(
            WebRtcSessionDescriptionType.Answer,
            options,
            writer,
            bundleMids,
            sections,
            out description,
            out status);
    }

    /// <summary>Adds the WebRTC profile's media attributes to a negotiated audio section.</summary>
    private static bool TryAddProfile(
        WebRtcDescriptionOptions options,
        in SdpMediaSection audio,
        WebRtcDtlsSetup setup,
        out SdpMediaSection section)
    {
        section = default;
        if (!TryFormatSetup(setup, out string setupText) ||
            !TryFormatLocalCandidates(options.LocalCandidates.Span, out string[] candidates))
        {
            return false;
        }

        section = audio with
        {
            Setup = setupText,
            RtcpMux = options.RtcpMux,
            RtcpReducedSize = options.RtcpReducedSize,
            IceCandidates = candidates,
            EndOfCandidates = options.EndOfCandidates,
            Msids = options.Msids
        };
        return true;
    }

    private static bool ContainsMid(ReadOnlySpan<string> mids, string mid)
    {
        foreach (string candidate in mids)
        {
            if (candidate.Equals(mid, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryWriteDescription(
        WebRtcSessionDescriptionType type,
        WebRtcDescriptionOptions options,
        ISdpWriter writer,
        ReadOnlyMemory<string> bundleMids,
        ReadOnlyMemory<SdpMediaSection> sections,
        out WebRtcSessionDescription description,
        out SdpStatus status)
    {
        description = default;
        if (!TryCreateFingerprint(options.LocalCertificate, options.FingerprintAlgorithm, out SdpFingerprint fingerprint))
        {
            status = SdpStatus.InvalidSyntax;
            return false;
        }

        // JSEP (RFC 8829 sections 5.2.1 and 5.3.1) gives every m= section the dummy connection
        // address IN IP4 0.0.0.0; ICE candidates carry the real addresses.
        var connected = new SdpMediaSection[sections.Length];
        for (int i = 0; i < connected.Length; i++)
        {
            connected[i] = sections.Span[i] with { Connection = DummyConnection };
        }

        var session = new SdpSessionDescription
        {
            Origin = options.Origin,
            SessionName = options.SessionName,
            BundleMids = bundleMids,
            Fingerprints = new[] { fingerprint },
            IceUsernameFragment = options.LocalIceCredentials.UsernameFragment,
            IcePassword = options.LocalIceCredentials.Password,
            MediaSections = connected
        };

        var buffer = new ArrayBufferWriter<char>();
        status = writer.TryWrite(session, buffer);
        if (status != SdpStatus.Success)
        {
            return false;
        }

        description = new WebRtcSessionDescription
        {
            Type = type,
            Sdp = new string(buffer.WrittenSpan)
        };
        return true;
    }

    private static bool TryCreateFingerprint(
        LocalCertificate certificate,
        CertificateFingerprintAlgorithm algorithm,
        out SdpFingerprint fingerprint)
    {
        fingerprint = default;
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(certificate.Certificate);
        byte[] rawData = certificate.Certificate.RawData;
        byte[] hash = algorithm switch
        {
            CertificateFingerprintAlgorithm.Sha256 => SHA256.HashData(rawData),
            CertificateFingerprintAlgorithm.Sha384 => SHA384.HashData(rawData),
            CertificateFingerprintAlgorithm.Sha512 => SHA512.HashData(rawData),
            _ => []
        };

        if (hash.Length == 0)
        {
            return false;
        }

        fingerprint = new SdpFingerprint
        {
            Algorithm = FormatFingerprintAlgorithm(algorithm),
            Fingerprint = hash
        };
        return true;
    }

    private static string FormatFingerprintAlgorithm(CertificateFingerprintAlgorithm algorithm)
    {
        return algorithm switch
        {
            CertificateFingerprintAlgorithm.Sha256 => "sha-256",
            CertificateFingerprintAlgorithm.Sha384 => "sha-384",
            CertificateFingerprintAlgorithm.Sha512 => "sha-512",
            _ => string.Empty
        };
    }

    private static bool TryFormatSetup(WebRtcDtlsSetup setup, out string value)
    {
        value = setup switch
        {
            WebRtcDtlsSetup.Active => "active",
            WebRtcDtlsSetup.Passive => "passive",
            WebRtcDtlsSetup.ActPass => "actpass",
            WebRtcDtlsSetup.HoldConn => "holdconn",
            _ => string.Empty
        };
        return value.Length != 0;
    }

    private static bool TryResolveAnswerSetup(
        WebRtcDtlsSetup remoteSetup,
        WebRtcDtlsSetup preferredLocalSetup,
        out WebRtcDtlsSetup answerSetup)
    {
        answerSetup = remoteSetup switch
        {
            WebRtcDtlsSetup.Active => WebRtcDtlsSetup.Passive,
            WebRtcDtlsSetup.Passive => WebRtcDtlsSetup.Active,
            WebRtcDtlsSetup.ActPass => preferredLocalSetup is WebRtcDtlsSetup.Passive
                ? WebRtcDtlsSetup.Passive
                : WebRtcDtlsSetup.Active,
            _ => WebRtcDtlsSetup.Unknown
        };
        return answerSetup != WebRtcDtlsSetup.Unknown;
    }

    private static bool TryFormatLocalCandidates(ReadOnlySpan<IceCandidate> candidates, out string[] formattedCandidates)
    {
        formattedCandidates = new string[candidates.Length];
        for (int i = 0; i < candidates.Length; i++)
        {
            var writer = new ArrayBufferWriter<char>();
            if (!IceCandidateParser.TryWrite(candidates[i], writer))
            {
                formattedCandidates = [];
                return false;
            }

            ReadOnlySpan<char> candidate = writer.WrittenSpan;
            const string Prefix = "candidate:";
            formattedCandidates[i] = candidate.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                ? candidate[Prefix.Length..].ToString()
                : candidate.ToString();
        }

        return true;
    }
}

/// <summary>
/// Registers WebRTC providers explicitly without reflection, assembly scanning, or convention discovery.
/// </summary>
public interface IWebRtcProviderRegistry
{
    /// <summary>Registers the SDP parser used by WebRTC offer/answer processing.</summary>
    void UseSdpParser(ISdpParser parser);

    /// <summary>Registers the SDP writer used by WebRTC offer/answer generation.</summary>
    void UseSdpWriter(ISdpWriter writer);

    /// <summary>Registers the DTLS-SRTP handshake provider.</summary>
    void UseSecureHandshake(ISecureHandshake handshake);

    /// <summary>Registers the peer identity verifier.</summary>
    void UsePeerIdentityVerifier(IPeerIdentityVerifier verifier);

    /// <summary>Registers the DTLS-SRTP key schedule.</summary>
    void UseSrtpKeySchedule(ISrtpKeySchedule keySchedule);

    /// <summary>Registers the packet protector factory for role-resolved SRTP material.</summary>
    void UsePacketProtectorFactory(IWebRtcPacketProtectorFactoryProvider packetProtectorFactoryProvider);
}

/// <summary>
/// Stores explicitly registered WebRTC providers without reflection or assembly scanning.
/// </summary>
public sealed class WebRtcProviderRegistry : IWebRtcProviderRegistry
{
    /// <summary>Gets the registered SDP parser.</summary>
    public ISdpParser? SdpParser { get; private set; }

    /// <summary>Gets the registered SDP writer.</summary>
    public ISdpWriter? SdpWriter { get; private set; }

    /// <summary>Gets the registered secure handshake provider.</summary>
    public ISecureHandshake? SecureHandshake { get; private set; }

    /// <summary>Gets the registered peer identity verifier.</summary>
    public IPeerIdentityVerifier? PeerIdentityVerifier { get; private set; }

    /// <summary>Gets the registered SRTP key schedule.</summary>
    public ISrtpKeySchedule? SrtpKeySchedule { get; private set; }

    /// <summary>Gets the registered packet protector factory provider.</summary>
    public IWebRtcPacketProtectorFactoryProvider? PacketProtectorFactoryProvider { get; private set; }

    /// <inheritdoc />
    public void UseSdpParser(ISdpParser parser)
    {
        ArgumentNullException.ThrowIfNull(parser);
        SdpParser = parser;
    }

    /// <inheritdoc />
    public void UseSdpWriter(ISdpWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        SdpWriter = writer;
    }

    /// <inheritdoc />
    public void UseSecureHandshake(ISecureHandshake handshake)
    {
        ArgumentNullException.ThrowIfNull(handshake);
        SecureHandshake = handshake;
    }

    /// <inheritdoc />
    public void UsePeerIdentityVerifier(IPeerIdentityVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        PeerIdentityVerifier = verifier;
    }

    /// <inheritdoc />
    public void UseSrtpKeySchedule(ISrtpKeySchedule keySchedule)
    {
        ArgumentNullException.ThrowIfNull(keySchedule);
        SrtpKeySchedule = keySchedule;
    }

    /// <inheritdoc />
    public void UsePacketProtectorFactory(IWebRtcPacketProtectorFactoryProvider packetProtectorFactoryProvider)
    {
        ArgumentNullException.ThrowIfNull(packetProtectorFactoryProvider);
        PacketProtectorFactoryProvider = packetProtectorFactoryProvider;
    }
}

/// <summary>
/// Creates packet protector factories for role-resolved WebRTC SRTP material.
/// </summary>
public interface IWebRtcPacketProtectorFactoryProvider
{
    /// <summary>Creates a packet protector factory for one negotiated SRTP material set.</summary>
    IPacketProtectorFactory Create(SrtpProtectionMaterial material);
}

/// <summary>
/// Verifies SDP-signaled certificate fingerprints against DTLS peer proof material.
/// </summary>
public sealed class CertificateFingerprintPeerIdentityVerifier : IPeerIdentityVerifier
{
    /// <inheritdoc />
    public PeerIdentityVerificationResult Verify(PeerProofMaterial proof, ExpectedPeerIdentity expected)
    {
        if (proof.CertificateDer.IsEmpty)
        {
            return Failure("Peer certificate proof is empty.");
        }

        int expectedLength = GetHashLength(expected.FingerprintAlgorithm);
        if (expectedLength == 0)
        {
            return Failure("Unsupported certificate fingerprint algorithm.");
        }

        if (expected.Fingerprint.Length != expectedLength)
        {
            return Failure("Certificate fingerprint length does not match the selected algorithm.");
        }

        Span<byte> actual = stackalloc byte[64];
        if (!TryHash(expected.FingerprintAlgorithm, proof.CertificateDer.Span, actual, out int bytesWritten) ||
            bytesWritten != expectedLength)
        {
            return Failure("Unable to hash peer certificate proof.");
        }

        bool verified = CryptographicOperations.FixedTimeEquals(
            actual[..expectedLength],
            expected.Fingerprint.Span);

        return verified
            ? new PeerIdentityVerificationResult { IsVerified = true }
            : Failure("Certificate fingerprint did not match.");
    }

    private static int GetHashLength(CertificateFingerprintAlgorithm algorithm)
    {
        return algorithm switch
        {
            CertificateFingerprintAlgorithm.Sha256 => SHA256.HashSizeInBytes,
            CertificateFingerprintAlgorithm.Sha384 => SHA384.HashSizeInBytes,
            CertificateFingerprintAlgorithm.Sha512 => SHA512.HashSizeInBytes,
            _ => 0
        };
    }

    private static bool TryHash(
        CertificateFingerprintAlgorithm algorithm,
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesWritten)
    {
        return algorithm switch
        {
            CertificateFingerprintAlgorithm.Sha256 => SHA256.TryHashData(source, destination, out bytesWritten),
            CertificateFingerprintAlgorithm.Sha384 => SHA384.TryHashData(source, destination, out bytesWritten),
            CertificateFingerprintAlgorithm.Sha512 => SHA512.TryHashData(source, destination, out bytesWritten),
            _ => Unsupported(out bytesWritten)
        };
    }

    private static bool Unsupported(out int bytesWritten)
    {
        bytesWritten = 0;
        return false;
    }

    private static PeerIdentityVerificationResult Failure(string reason)
    {
        return new PeerIdentityVerificationResult
        {
            IsVerified = false,
            FailureReason = reason
        };
    }
}

/// <summary>
/// Derives WebRTC DTLS-SRTP packet protection material from RFC 5764 exporter output.
/// </summary>
public sealed class WebRtcSrtpKeySchedule : ISrtpKeySchedule
{
    private const string ExporterLabel = "EXTRACTOR-dtls_srtp";

    /// <inheritdoc />
    public SrtpProtectionMaterial Derive(SecureHandshakeResult handshake)
    {
        GetProfileLengths(handshake.NegotiatedSrtpProfile, out int keyLength, out int saltLength);
        int exportLength = (keyLength * 2) + (saltLength * 2);
        Span<byte> keyBlock = stackalloc byte[exportLength];

        if (!handshake.KeyExporter.TryExport(ExporterLabel, ReadOnlySpan<byte>.Empty, keyBlock))
        {
            throw new InvalidOperationException("DTLS key exporter did not produce SRTP keying material.");
        }

        ReadOnlySpan<byte> clientKey = keyBlock[..keyLength];
        ReadOnlySpan<byte> serverKey = keyBlock[keyLength..(keyLength * 2)];
        ReadOnlySpan<byte> clientSalt = keyBlock[(keyLength * 2)..((keyLength * 2) + saltLength)];
        ReadOnlySpan<byte> serverSalt = keyBlock[((keyLength * 2) + saltLength)..exportLength];

        bool localIsClient = handshake.LocalRole == DtlsRole.Client;
        return new SrtpProtectionMaterial
        {
            Profile = handshake.NegotiatedSrtpProfile,
            OutboundMasterKey = Copy(localIsClient ? clientKey : serverKey),
            OutboundMasterSalt = Copy(localIsClient ? clientSalt : serverSalt),
            InboundMasterKey = Copy(localIsClient ? serverKey : clientKey),
            InboundMasterSalt = Copy(localIsClient ? serverSalt : clientSalt)
        };
    }

    private static void GetProfileLengths(SrtpProtectionProfile profile, out int keyLength, out int saltLength)
    {
        switch (profile)
        {
            case SrtpProtectionProfile.Aes128CmHmacSha1_80:
            case SrtpProtectionProfile.Aes128CmHmacSha1_32:
                keyLength = 16;
                saltLength = 14;
                break;
            case SrtpProtectionProfile.AeadAes128Gcm:
                keyLength = 16;
                saltLength = 12;
                break;
            default:
                throw new NotSupportedException($"Unsupported SRTP protection profile: {profile}.");
        }
    }

    private static byte[] Copy(ReadOnlySpan<byte> source)
    {
        byte[] copy = new byte[source.Length];
        source.CopyTo(copy);
        return copy;
    }
}

/// <summary>
/// Selects the ICE behavior used to create a datagram path.
/// </summary>
public enum IceMode
{
    IceLite = 0,
    PublicHostFull = 1,
    Full = 2
}

/// <summary>
/// Selects which local ICE candidate types may be gathered.
/// </summary>
public enum IceGatheringPolicy
{
    All = 0,
    HostOnly = 1,
    RelayOnly = 2
}

/// <summary>
/// Identifies an ICE candidate type.
/// </summary>
public enum IceCandidateType
{
    Host = 0,
    ServerReflexive = 1,
    PeerReflexive = 2,
    Relay = 3
}

/// <summary>
/// Classifies ICE candidate rejection without requiring string matching.
/// </summary>
public enum IceCandidateRejectReason
{
    None = 0,
    InvalidSyntax = 1,
    UnsupportedTransport = 2,
    PolicyRejected = 3,
    Duplicate = 4,
    WrongGeneration = 5,
    MdnsResolutionFailed = 6,
    MissingCredentials = 7
}

/// <summary>
/// Carries ICE username fragment and password values.
/// </summary>
public readonly struct IceCredentials
{
    /// <summary>Gets the ICE username fragment.</summary>
    public required string UsernameFragment { get; init; }

    /// <summary>Gets the ICE password.</summary>
    public required string Password { get; init; }
}

/// <summary>
/// Describes an ICE server used for STUN srflx gathering or TURN relay allocation.
/// </summary>
public sealed class IceServerOptions
{
    /// <summary>Gets the ICE server URI.</summary>
    public required Uri Uri { get; init; }

    /// <summary>Gets the username when the server requires credentials.</summary>
    public string? Username { get; init; }

    /// <summary>Gets the credential when the server requires credentials.</summary>
    public string? Credential { get; init; }

    /// <summary>Gets the TURN long-term credential realm when already known.</summary>
    public string? Realm { get; init; }

    /// <summary>Gets the TURN long-term credential nonce when already known.</summary>
    public string? Nonce { get; init; }
}

/// <summary>
/// Resolves mDNS ICE host candidates through an explicit provider.
/// </summary>
public interface IIceMdnsResolver
{
    /// <summary>Resolves an mDNS host name to an IP address.</summary>
    ValueTask<IPAddress?> ResolveAsync(string hostName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents an active TURN relay allocation with its control-plane lifecycle.
/// </summary>
public interface ITurnRelayAllocation : IAsyncDisposable
{
    /// <summary>Gets the local relay ICE candidate.</summary>
    IceCandidate Candidate { get; }

    /// <summary>Gets the relayed endpoint assigned by the TURN server.</summary>
    IPEndPoint RelayedEndPoint { get; }

    /// <summary>Gets the most recently confirmed allocation lifetime.</summary>
    TimeSpan Lifetime { get; }

    /// <summary>Creates or refreshes permission for one peer endpoint.</summary>
    ValueTask<bool> CreatePermissionAsync(IPEndPoint peerEndPoint, CancellationToken cancellationToken = default);

    /// <summary>Binds a ChannelData channel number to one peer endpoint.</summary>
    ValueTask<bool> BindChannelAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates permission, binds a ChannelData channel, and returns a media path through the relay.
    /// </summary>
    ValueTask<IDatagramPath?> OpenChannelDataPathAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default);

    /// <summary>Refreshes the allocation lifetime.</summary>
    ValueTask<bool> RefreshAsync(TimeSpan lifetime, CancellationToken cancellationToken = default);

    /// <summary>Gets a value indicating whether the allocation expired because refreshes kept failing.</summary>
    bool IsExpired { get; }

    /// <summary>Reads the next refresh lifecycle event, or null when the allocation is disposed.</summary>
    ValueTask<TurnAllocationEvent?> ReadEventAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Identifies a TURN allocation refresh lifecycle event.
/// </summary>
public enum TurnAllocationEventKind
{
    /// <summary>The allocation lifetime was refreshed.</summary>
    AllocationRefreshed = 0,

    /// <summary>Every tracked permission and channel binding was refreshed.</summary>
    BindingsRefreshed = 1,

    /// <summary>A scheduled refresh failed and will be retried.</summary>
    RefreshFailed = 2,

    /// <summary>The allocation lifetime passed without a successful refresh. The relay is gone.</summary>
    Expired = 3
}

/// <summary>
/// Represents one TURN allocation refresh lifecycle event.
/// </summary>
public readonly struct TurnAllocationEvent
{
    /// <summary>Gets the event kind.</summary>
    public required TurnAllocationEventKind Kind { get; init; }

    /// <summary>Gets a diagnostic message.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// Configures when a TURN allocation refreshes itself, its permissions, and its channel bindings
/// (RFC 8656 sections 7, 9, and 12).
/// </summary>
public sealed class TurnRefreshPolicy
{
    /// <summary>Gets a value indicating whether the allocation refreshes itself in the background.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Gets how long before expiry the allocation is refreshed. Refreshes never happen earlier than
    /// half the lifetime.
    /// </summary>
    public TimeSpan AllocationRefreshMargin { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets the interval for refreshing permissions (300-second lifetime) and channel bindings
    /// (600-second lifetime). Re-binding a channel also refreshes its peer's permission.
    /// </summary>
    public TimeSpan BindingRefreshInterval { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>Gets the delay before retrying a failed refresh.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(5);
}

internal delegate void TurnControlDatagramHandler(ReadOnlySpan<byte> datagram);

/// <summary>
/// Classifies TURN ChannelData parse and write results without exceptions for normal packet flow.
/// </summary>
public enum TurnChannelDataStatus
{
    Success = 0,
    InvalidPacket = 1,
    DestinationTooSmall = 2,
    InvalidChannelNumber = 3,
    PayloadTooLarge = 4
}

/// <summary>
/// Represents a parsed TURN ChannelData message over caller-owned bytes.
/// </summary>
public readonly ref struct TurnChannelDataView
{
    /// <summary>Initializes a new instance of the <see cref="TurnChannelDataView"/> struct.</summary>
    public TurnChannelDataView(ushort channelNumber, ReadOnlySpan<byte> payload, int encodedLength)
    {
        ChannelNumber = channelNumber;
        Payload = payload;
        EncodedLength = encodedLength;
    }

    /// <summary>Gets the TURN channel number.</summary>
    public ushort ChannelNumber { get; }

    /// <summary>Gets the ChannelData payload bytes.</summary>
    public ReadOnlySpan<byte> Payload { get; }

    /// <summary>Gets the encoded message length, including padding.</summary>
    public int EncodedLength { get; }
}

/// <summary>
/// Reads and writes TURN ChannelData messages used to carry relayed media packets.
/// </summary>
public static class TurnChannelDataMessage
{
    /// <summary>Gets the ChannelData header length in bytes.</summary>
    public const int HeaderLength = 4;

    /// <summary>Gets the minimum channel number allowed by TURN.</summary>
    public const ushort MinimumChannelNumber = 0x4000;

    /// <summary>Gets the maximum channel number allowed by TURN.</summary>
    public const ushort MaximumChannelNumber = 0x7FFF;

    /// <summary>Attempts to parse one TURN ChannelData message from caller-owned bytes.</summary>
    public static TurnChannelDataStatus TryParse(ReadOnlySpan<byte> packet, out TurnChannelDataView view)
    {
        view = default;
        if (packet.Length < HeaderLength)
        {
            return TurnChannelDataStatus.InvalidPacket;
        }

        ushort channelNumber = BinaryPrimitives.ReadUInt16BigEndian(packet);
        if (!IsValidChannelNumber(channelNumber))
        {
            return TurnChannelDataStatus.InvalidChannelNumber;
        }

        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (packet.Length < HeaderLength + payloadLength)
        {
            return TurnChannelDataStatus.InvalidPacket;
        }

        // RFC 8656 section 12.5: over UDP the padding to a 4-byte boundary may be omitted, and
        // coturn omits it, so a message ends with its payload or with its padding.
        int encodedLength = Math.Min(GetEncodedLength(payloadLength), packet.Length);
        view = new TurnChannelDataView(
            channelNumber,
            packet.Slice(HeaderLength, payloadLength),
            encodedLength);
        return TurnChannelDataStatus.Success;
    }

    /// <summary>Attempts to write one TURN ChannelData message into caller-provided storage.</summary>
    public static TurnChannelDataStatus TryWrite(
        ushort channelNumber,
        ReadOnlySpan<byte> payload,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (!IsValidChannelNumber(channelNumber))
        {
            return TurnChannelDataStatus.InvalidChannelNumber;
        }

        if (payload.Length > ushort.MaxValue)
        {
            return TurnChannelDataStatus.PayloadTooLarge;
        }

        int encodedLength = GetEncodedLength(payload.Length);
        if (destination.Length < encodedLength)
        {
            return TurnChannelDataStatus.DestinationTooSmall;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, channelNumber);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)payload.Length);
        payload.CopyTo(destination[HeaderLength..]);
        destination.Slice(HeaderLength + payload.Length, encodedLength - HeaderLength - payload.Length).Clear();
        bytesWritten = encodedLength;
        return TurnChannelDataStatus.Success;
    }

    /// <summary>Gets the encoded length for a ChannelData payload length, including padding.</summary>
    public static int GetEncodedLength(int payloadLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(payloadLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadLength, ushort.MaxValue);
        return HeaderLength + payloadLength + GetPaddingLength(payloadLength);
    }

    /// <summary>Gets a value indicating whether the channel number is in the TURN ChannelData range.</summary>
    public static bool IsValidChannelNumber(ushort channelNumber)
    {
        return channelNumber is >= MinimumChannelNumber and <= MaximumChannelNumber;
    }

    private static int GetPaddingLength(int payloadLength)
    {
        return (4 - (payloadLength & 3)) & 3;
    }
}

/// <summary>
/// Adapts a TURN allocation datagram path by wrapping outbound media in ChannelData and unwrapping inbound ChannelData.
/// </summary>
public sealed class TurnChannelDataDatagramPath : IDatagramPath
{
    private readonly IDatagramPath inner;
    private readonly ushort channelNumber;
    private readonly TurnControlDatagramHandler? controlDatagramHandler;
    private readonly Action? onDisposed;
    private readonly byte[] receiveScratch;
    private readonly byte[] sendScratch;

    /// <summary>
    /// Initializes a new instance of the <see cref="TurnChannelDataDatagramPath"/> class.
    /// </summary>
    public TurnChannelDataDatagramPath(IDatagramPath inner, ushort channelNumber, int maximumPayloadLength = 1500)
        : this(inner, channelNumber, maximumPayloadLength, controlDatagramHandler: null, onDisposed: null)
    {
    }

    /// <summary>
    /// Initializes a path that hands non-ChannelData datagrams (TURN control responses from the
    /// server) to the owning allocation, so its refreshes keep working while the path is read.
    /// </summary>
    internal TurnChannelDataDatagramPath(
        IDatagramPath inner,
        ushort channelNumber,
        int maximumPayloadLength,
        TurnControlDatagramHandler? controlDatagramHandler,
        Action? onDisposed)
    {
        this.controlDatagramHandler = controlDatagramHandler;
        this.onDisposed = onDisposed;
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumPayloadLength, ushort.MaxValue);
        if (!TurnChannelDataMessage.IsValidChannelNumber(channelNumber))
        {
            throw new ArgumentOutOfRangeException(nameof(channelNumber), "TURN channel number must be in the ChannelData range.");
        }

        this.inner = inner;
        this.channelNumber = channelNumber;
        int encodedLength = TurnChannelDataMessage.GetEncodedLength(maximumPayloadLength);
        receiveScratch = new byte[encodedLength];
        sendScratch = new byte[encodedLength];
    }

    /// <inheritdoc />
    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    /// <inheritdoc />
    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    /// <inheritdoc />
    public PathState State => inner.State;

    /// <inheritdoc />
    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadStateChangeAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        if (destination.IsEmpty)
        {
            throw new ArgumentException("The datagram receive destination must not be empty.", nameof(destination));
        }

        while (true)
        {
            DatagramReceiveResult result = await inner.ReceiveAsync(receiveScratch, cancellationToken).ConfigureAwait(false);
            if (!result.HasDatagram)
            {
                return result;
            }

            if (TurnChannelDataMessage.TryParse(receiveScratch.AsSpan(0, result.BytesWritten), out TurnChannelDataView view) !=
                    TurnChannelDataStatus.Success ||
                view.ChannelNumber != channelNumber)
            {
                controlDatagramHandler?.Invoke(receiveScratch.AsSpan(0, result.BytesWritten));
                continue;
            }

            if (view.Payload.Length > destination.Length)
            {
                throw new ArgumentException("The datagram receive destination is too small for the TURN ChannelData payload.", nameof(destination));
            }

            view.Payload.CopyTo(destination.Span);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = view.Payload.Length,
                LocalEndPoint = result.LocalEndPoint,
                RemoteEndPoint = result.RemoteEndPoint,
                ReceivedAt = result.ReceivedAt,
                Hint = ClassifyPayload(view.Payload)
            };
        }
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        TurnChannelDataStatus status = TurnChannelDataMessage.TryWrite(
            channelNumber,
            payload.Span,
            sendScratch,
            out int bytesWritten);
        return status == TurnChannelDataStatus.Success
            ? inner.SendAsync(sendScratch.AsMemory(0, bytesWritten), cancellationToken)
            : throw new ArgumentException($"TURN ChannelData send failed with status {status}.", nameof(payload));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        onDisposed?.Invoke();
        return inner.DisposeAsync();
    }

    private static DatagramProtocolHint ClassifyPayload(ReadOnlySpan<byte> payload)
    {
        if (IsStunDatagram(payload))
        {
            return DatagramProtocolHint.Stun;
        }

        if (!payload.IsEmpty && payload[0] is >= 20 and <= 63)
        {
            return DatagramProtocolHint.Dtls;
        }

        if (!payload.IsEmpty && payload[0] is >= 128 and <= 191)
        {
            return DatagramProtocolHint.SrtpOrSrtcp;
        }

        return DatagramProtocolHint.Unknown;
    }

    private static bool IsStunDatagram(ReadOnlySpan<byte> payload) => StunMessage.IsStunMessage(payload);
}

/// <summary>
/// Classifies TURN allocation parse and write results without exceptions for normal control flow.
/// </summary>
public enum TurnAllocationStatus
{
    Success = 0,
    InvalidPacket = 1,
    DestinationTooSmall = 2,
    UnsupportedTransport = 3,
    UnsupportedAddressFamily = 4,
    Unauthorized = 5,
    StaleNonce = 6
}

/// <summary>
/// Identifies a TURN request method.
/// </summary>
public enum TurnRequestKind
{
    Allocate = 0,
    Refresh = 1,
    CreatePermission = 2,
    ChannelBind = 3
}

/// <summary>
/// Represents a TURN long-term-credential challenge: a 401 or 438 error carrying REALM and NONCE.
/// </summary>
public readonly struct TurnAllocationChallenge
{
    /// <summary>Gets the STUN error code.</summary>
    public required int ErrorCode { get; init; }

    /// <summary>Gets the long-term credential realm supplied by the TURN server.</summary>
    public required string Realm { get; init; }

    /// <summary>Gets the long-term credential nonce supplied by the TURN server.</summary>
    public required string Nonce { get; init; }
}

/// <summary>
/// Reads and writes the TURN Allocate request and success response fields needed for relay candidate gathering.
/// </summary>
public static class TurnAllocationMessage
{
    private const ushort AllocateRequest = 0x0003;
    private const ushort RefreshRequest = 0x0004;
    private const ushort CreatePermissionRequest = 0x0008;
    private const ushort ChannelBindRequest = 0x0009;
    private const ushort AllocateSuccessResponse = 0x0103;
    private const ushort RefreshSuccessResponse = 0x0104;
    private const ushort CreatePermissionSuccessResponse = 0x0108;
    private const ushort ChannelBindSuccessResponse = 0x0109;
    private const ushort ErrorResponseClass = 0x0110;
    private const ushort Username = StunAttributeType.Username;
    private const ushort MessageIntegrity = StunAttributeType.MessageIntegrity;
    private const ushort ErrorCode = StunAttributeType.ErrorCode;
    private const ushort ChannelNumber = 0x000C;
    private const ushort Realm = StunAttributeType.Realm;
    private const ushort Nonce = StunAttributeType.Nonce;
    private const ushort RequestedTransport = 0x0019;
    private const ushort XorPeerAddress = 0x0012;
    private const ushort XorRelayedAddress = 0x0016;
    private const ushort Lifetime = 0x000D;
    private const byte UdpProtocolNumber = 17;
    private const uint MagicCookie = StunMessage.MagicCookie;
    private const int MessageIntegrityValueLength = StunMessage.MessageIntegrityLength;
    private const ushort MinimumChannelNumber = 0x4000;
    private const ushort MaximumChannelNumber = 0x7FFF;

    /// <summary>Attempts to write a TURN Allocate request for a UDP relay transport.</summary>
    public static TurnAllocationStatus TryWriteUdpAllocateRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.Length < StunMessage.HeaderLength + 8)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, AllocateRequest);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 8);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);

        Span<byte> attribute = destination.Slice(StunMessage.HeaderLength, 8);
        BinaryPrimitives.WriteUInt16BigEndian(attribute, RequestedTransport);
        BinaryPrimitives.WriteUInt16BigEndian(attribute[2..], 4);
        attribute[4] = UdpProtocolNumber;
        attribute.Slice(5, 3).Clear();
        bytesWritten = StunMessage.HeaderLength + 8;
        return TurnAllocationStatus.Success;
    }

    /// <summary>
    /// Appends MESSAGE-INTEGRITY, keyed with a long-term credential, to a STUN or TURN message already
    /// written to <paramref name="destination"/>. For servers and tests that sign their responses.
    /// </summary>
    public static TurnAllocationStatus TryAppendMessageIntegrity(
        Span<byte> destination,
        ref int length,
        ReadOnlySpan<byte> longTermCredentialKey)
    {
        if (length < StunMessage.HeaderLength || (length & 3) != 0 || longTermCredentialKey.Length == 0)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (length > destination.Length)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        int offset = length;
        if (!TryWriteMessageIntegrityAttribute(destination, ref offset, longTermCredentialKey))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        length = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to write an authenticated TURN Allocate request for a UDP relay transport.</summary>
    public static TurnAllocationStatus TryWriteAuthenticatedUdpAllocateRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey,
        out int bytesWritten)
    {
        bytesWritten = 0;
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(nonce);
        if (transactionId.Length < StunMessage.TransactionIdLength ||
            longTermCredentialKey.Length == 0)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (destination.Length < StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, AllocateRequest);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);

        int offset = StunMessage.HeaderLength;
        if (!TryWriteRequestedTransportAttribute(destination, ref offset) ||
            !TryWriteUtf8Attribute(destination, ref offset, Username, username) ||
            !TryWriteUtf8Attribute(destination, ref offset, Realm, realm) ||
            !TryWriteUtf8Attribute(destination, ref offset, Nonce, nonce) ||
            !TryWriteMessageIntegrityAttribute(destination, ref offset, longTermCredentialKey))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to parse a TURN Allocate request and verify that it asks for UDP relay transport.</summary>
    public static TurnAllocationStatus TryParseUdpAllocateRequest(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId)
    {
        if (packet.Length < StunMessage.HeaderLength ||
            transactionId.Length < StunMessage.TransactionIdLength ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != AllocateRequest ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        bool requestedUdp = false;
        ReadOnlySpan<byte> attributes = packet.Slice(StunMessage.HeaderLength, messageLength);
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == RequestedTransport)
            {
                if (value.Length != 4)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                requestedUdp = value[0] == UdpProtocolNumber;
            }
        }

        if (!requestedUdp)
        {
            return TurnAllocationStatus.UnsupportedTransport;
        }

        packet.Slice(8, StunMessage.TransactionIdLength).CopyTo(transactionId);
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to verify a STUN MESSAGE-INTEGRITY attribute using a precomputed key.</summary>
    public static bool TryVerifyMessageIntegrity(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> longTermCredentialKey)
    {
        // RFC 5389 section 15.4: the HMAC covers the message up to, not including, MESSAGE-INTEGRITY,
        // with the header length counting through the end of MESSAGE-INTEGRITY.
        return longTermCredentialKey.Length != 0 &&
            StunMessage.TryFindMessageIntegrity(packet, out int integrityOffset) &&
            StunMessage.VerifyMessageIntegrity(packet, integrityOffset, longTermCredentialKey);
    }

    /// <summary>Attempts to write a 401 or 438 challenge error response to a TURN request, for servers and tests.</summary>
    public static TurnAllocationStatus TryWriteChallengeResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        TurnRequestKind request,
        int errorCode,
        string realm,
        string nonce,
        out int bytesWritten)
    {
        bytesWritten = 0;
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(nonce);
        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (errorCode is not (401 or 438))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (destination.Length < StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(GetRequestType(request) | ErrorResponseClass));
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);

        int offset = StunMessage.HeaderLength;
        if (!TryWriteErrorCodeAttribute(destination, ref offset, errorCode) ||
            !TryWriteUtf8Attribute(destination, ref offset, Realm, realm) ||
            !TryWriteUtf8Attribute(destination, ref offset, Nonce, nonce))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>
    /// Attempts to parse a 401 (Unauthorized) or 438 (Stale Nonce) error response to any TURN request,
    /// returning the realm and nonce to retry with (RFC 8489 section 9.2).
    /// </summary>
    public static TurnAllocationStatus TryParseChallengeResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId,
        out TurnAllocationChallenge challenge)
    {
        challenge = default;
        if (packet.Length < StunMessage.HeaderLength ||
            transactionId.Length < StunMessage.TransactionIdLength ||
            (BinaryPrimitives.ReadUInt16BigEndian(packet) & ErrorResponseClass) != ErrorResponseClass ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie ||
            !packet.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId[..StunMessage.TransactionIdLength]))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int parsedErrorCode = 0;
        string? realm = null;
        string? nonce = null;
        ReadOnlySpan<byte> attributes = packet.Slice(StunMessage.HeaderLength, messageLength);
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == ErrorCode)
            {
                if (!TryParseErrorCode(value, out parsedErrorCode))
                {
                    return TurnAllocationStatus.InvalidPacket;
                }
            }
            else if (type == Realm)
            {
                realm = Encoding.UTF8.GetString(value);
            }
            else if (type == Nonce)
            {
                nonce = Encoding.UTF8.GetString(value);
            }
        }

        if (parsedErrorCode is not (401 or 438) ||
            string.IsNullOrEmpty(realm) ||
            string.IsNullOrEmpty(nonce))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        challenge = new TurnAllocationChallenge
        {
            ErrorCode = parsedErrorCode,
            Realm = realm,
            Nonce = nonce
        };

        return parsedErrorCode == 438
            ? TurnAllocationStatus.StaleNonce
            : TurnAllocationStatus.Unauthorized;
    }

    /// <summary>Attempts to write a TURN Allocate success response with XOR-RELAYED-ADDRESS and LIFETIME attributes.</summary>
    public static TurnAllocationStatus TryWriteAllocateSuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint relayedEndPoint,
        TimeSpan lifetime,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (relayedEndPoint.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            return TurnAllocationStatus.UnsupportedAddressFamily;
        }

        if (lifetime < TimeSpan.Zero || lifetime.TotalSeconds > uint.MaxValue)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int addressValueLength = relayedEndPoint.AddressFamily == AddressFamily.InterNetwork ? 8 : 20;
        int messageLength = 4 + addressValueLength + 8;
        if (destination.Length < StunMessage.HeaderLength + messageLength)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, AllocateSuccessResponse);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)messageLength);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);

        Span<byte> relayedAddress = destination.Slice(StunMessage.HeaderLength, 4 + addressValueLength);
        BinaryPrimitives.WriteUInt16BigEndian(relayedAddress, XorRelayedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(relayedAddress[2..], (ushort)addressValueLength);
        WriteXorAddress(relayedAddress[4..], transactionId, relayedEndPoint);

        Span<byte> lifetimeAttribute = destination.Slice(StunMessage.HeaderLength + 4 + addressValueLength, 8);
        BinaryPrimitives.WriteUInt16BigEndian(lifetimeAttribute, Lifetime);
        BinaryPrimitives.WriteUInt16BigEndian(lifetimeAttribute[2..], 4);
        BinaryPrimitives.WriteUInt32BigEndian(lifetimeAttribute[4..], (uint)lifetime.TotalSeconds);

        bytesWritten = StunMessage.HeaderLength + messageLength;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to parse a TURN Allocate success response.</summary>
    public static TurnAllocationStatus TryParseAllocateSuccessResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint relayedEndPoint,
        out TimeSpan lifetime)
    {
        relayedEndPoint = new IPEndPoint(IPAddress.None, 0);
        lifetime = TimeSpan.Zero;
        if (packet.Length < StunMessage.HeaderLength ||
            transactionId.Length < StunMessage.TransactionIdLength ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != AllocateSuccessResponse ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie ||
            !packet.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId[..StunMessage.TransactionIdLength]))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        bool hasRelayedAddress = false;
        ReadOnlySpan<byte> attributes = packet.Slice(StunMessage.HeaderLength, messageLength);
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == XorRelayedAddress)
            {
                if (!TryParseXorAddress(value, packet.Slice(8, StunMessage.TransactionIdLength), out relayedEndPoint))
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                hasRelayedAddress = true;
            }
            else if (type == Lifetime)
            {
                if (value.Length != 4)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                lifetime = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(value));
            }
        }

        return hasRelayedAddress ? TurnAllocationStatus.Success : TurnAllocationStatus.InvalidPacket;
    }

    /// <summary>Attempts to write an authenticated TURN CreatePermission request for one peer endpoint.</summary>
    public static TurnAllocationStatus TryWriteAuthenticatedCreatePermissionRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint peerEndPoint,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey,
        out int bytesWritten)
    {
        bytesWritten = 0;
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        if (!TryWriteAuthenticatedRequestHeader(
            destination,
            transactionId,
            CreatePermissionRequest,
            username,
            realm,
            nonce,
            longTermCredentialKey,
            out int offset))
        {
            return destination.Length < StunMessage.HeaderLength
                ? TurnAllocationStatus.DestinationTooSmall
                : TurnAllocationStatus.InvalidPacket;
        }

        if (!TryWriteXorAddressAttribute(destination, ref offset, XorPeerAddress, transactionId, peerEndPoint) ||
            !TryWriteLongTermCredentialAttributes(destination, ref offset, username, realm, nonce, longTermCredentialKey))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to parse a TURN CreatePermission request and extract the peer endpoint.</summary>
    public static TurnAllocationStatus TryParseCreatePermissionRequest(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId,
        out IPEndPoint peerEndPoint)
    {
        peerEndPoint = new IPEndPoint(IPAddress.None, 0);
        if (!TryValidateRequestHeader(packet, transactionId, CreatePermissionRequest, out ReadOnlySpan<byte> attributes))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        bool hasPeer = false;
        ReadOnlySpan<byte> parsedTransactionId = packet.Slice(8, StunMessage.TransactionIdLength);
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == XorPeerAddress)
            {
                if (!TryParseXorAddress(value, parsedTransactionId, out peerEndPoint))
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                hasPeer = true;
            }
        }

        return hasPeer ? TurnAllocationStatus.Success : TurnAllocationStatus.InvalidPacket;
    }

    /// <summary>Attempts to write an authenticated TURN Refresh request.</summary>
    public static TurnAllocationStatus TryWriteAuthenticatedRefreshRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        TimeSpan lifetime,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (lifetime < TimeSpan.Zero || lifetime.TotalSeconds > uint.MaxValue)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (!TryWriteAuthenticatedRequestHeader(
            destination,
            transactionId,
            RefreshRequest,
            username,
            realm,
            nonce,
            longTermCredentialKey,
            out int offset))
        {
            return destination.Length < StunMessage.HeaderLength
                ? TurnAllocationStatus.DestinationTooSmall
                : TurnAllocationStatus.InvalidPacket;
        }

        if (!TryWriteLifetimeAttribute(destination, ref offset, lifetime) ||
            !TryWriteLongTermCredentialAttributes(destination, ref offset, username, realm, nonce, longTermCredentialKey))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to parse a TURN Refresh request and extract the requested lifetime.</summary>
    public static TurnAllocationStatus TryParseRefreshRequest(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId,
        out TimeSpan lifetime)
    {
        lifetime = TimeSpan.Zero;
        if (!TryValidateRequestHeader(packet, transactionId, RefreshRequest, out ReadOnlySpan<byte> attributes))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        bool hasLifetime = false;
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == Lifetime)
            {
                if (value.Length != 4)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                lifetime = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(value));
                hasLifetime = true;
            }
        }

        return hasLifetime ? TurnAllocationStatus.Success : TurnAllocationStatus.InvalidPacket;
    }

    /// <summary>Attempts to write an authenticated TURN ChannelBind request.</summary>
    public static TurnAllocationStatus TryWriteAuthenticatedChannelBindRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey,
        out int bytesWritten)
    {
        bytesWritten = 0;
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        if (channelNumber is < MinimumChannelNumber or > MaximumChannelNumber)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (!TryWriteAuthenticatedRequestHeader(
            destination,
            transactionId,
            ChannelBindRequest,
            username,
            realm,
            nonce,
            longTermCredentialKey,
            out int offset))
        {
            return destination.Length < StunMessage.HeaderLength
                ? TurnAllocationStatus.DestinationTooSmall
                : TurnAllocationStatus.InvalidPacket;
        }

        if (!TryWriteChannelNumberAttribute(destination, ref offset, channelNumber) ||
            !TryWriteXorAddressAttribute(destination, ref offset, XorPeerAddress, transactionId, peerEndPoint) ||
            !TryWriteLongTermCredentialAttributes(destination, ref offset, username, realm, nonce, longTermCredentialKey))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to parse a TURN ChannelBind request.</summary>
    public static TurnAllocationStatus TryParseChannelBindRequest(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId,
        out ushort channelNumber,
        out IPEndPoint peerEndPoint)
    {
        channelNumber = 0;
        peerEndPoint = new IPEndPoint(IPAddress.None, 0);
        if (!TryValidateRequestHeader(packet, transactionId, ChannelBindRequest, out ReadOnlySpan<byte> attributes))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        bool hasChannelNumber = false;
        bool hasPeer = false;
        ReadOnlySpan<byte> parsedTransactionId = packet.Slice(8, StunMessage.TransactionIdLength);
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == ChannelNumber)
            {
                if (value.Length != 4)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                channelNumber = BinaryPrimitives.ReadUInt16BigEndian(value);
                if (channelNumber is < MinimumChannelNumber or > MaximumChannelNumber)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                hasChannelNumber = true;
            }
            else if (type == XorPeerAddress)
            {
                if (!TryParseXorAddress(value, parsedTransactionId, out peerEndPoint))
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                hasPeer = true;
            }
        }

        return hasChannelNumber && hasPeer ? TurnAllocationStatus.Success : TurnAllocationStatus.InvalidPacket;
    }

    /// <summary>Attempts to write an empty TURN CreatePermission success response.</summary>
    public static TurnAllocationStatus TryWriteCreatePermissionSuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        out int bytesWritten) =>
        TryWriteEmptySuccessResponse(destination, transactionId, CreatePermissionSuccessResponse, out bytesWritten);

    /// <summary>Attempts to parse an empty TURN CreatePermission success response.</summary>
    public static TurnAllocationStatus TryParseCreatePermissionSuccessResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId) =>
        TryParseSuccessHeader(packet, transactionId, CreatePermissionSuccessResponse);

    /// <summary>Attempts to write a TURN Refresh success response granting a lifetime (RFC 8656 section 7.3).</summary>
    public static TurnAllocationStatus TryWriteRefreshSuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        TimeSpan grantedLifetime,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (grantedLifetime < TimeSpan.Zero || grantedLifetime.TotalSeconds > uint.MaxValue)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        TurnAllocationStatus status = TryWriteEmptySuccessResponse(destination, transactionId, RefreshSuccessResponse, out int offset);
        if (status != TurnAllocationStatus.Success)
        {
            return status;
        }

        if (!TryWriteLifetimeAttribute(destination, ref offset, grantedLifetime))
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        bytesWritten = offset;
        return TurnAllocationStatus.Success;
    }

    /// <summary>
    /// Attempts to parse a TURN Refresh success response. <paramref name="grantedLifetime"/> is the
    /// LIFETIME the server granted, or null when the response omits it.
    /// </summary>
    public static TurnAllocationStatus TryParseRefreshSuccessResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId,
        out TimeSpan? grantedLifetime)
    {
        grantedLifetime = null;
        TurnAllocationStatus status = TryParseSuccessHeader(packet, transactionId, RefreshSuccessResponse);
        if (status != TurnAllocationStatus.Success)
        {
            return status;
        }

        ReadOnlySpan<byte> attributes = packet[StunMessage.HeaderLength..];
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return TurnAllocationStatus.InvalidPacket;
            }

            if (type == Lifetime)
            {
                if (value.Length != 4)
                {
                    return TurnAllocationStatus.InvalidPacket;
                }

                grantedLifetime = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(value));
            }
        }

        return TurnAllocationStatus.Success;
    }

    /// <summary>Attempts to write an empty TURN ChannelBind success response.</summary>
    public static TurnAllocationStatus TryWriteChannelBindSuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        out int bytesWritten) =>
        TryWriteEmptySuccessResponse(destination, transactionId, ChannelBindSuccessResponse, out bytesWritten);

    /// <summary>Attempts to parse an empty TURN ChannelBind success response.</summary>
    public static TurnAllocationStatus TryParseChannelBindSuccessResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId) =>
        TryParseSuccessHeader(packet, transactionId, ChannelBindSuccessResponse);

    private static ushort GetRequestType(TurnRequestKind request)
    {
        return request switch
        {
            TurnRequestKind.Allocate => AllocateRequest,
            TurnRequestKind.Refresh => RefreshRequest,
            TurnRequestKind.CreatePermission => CreatePermissionRequest,
            TurnRequestKind.ChannelBind => ChannelBindRequest,
            _ => throw new ArgumentOutOfRangeException(nameof(request), request, "Unsupported TURN request kind.")
        };
    }

    private static bool TryReadAttribute(
        ref ReadOnlySpan<byte> attributes,
        out ushort type,
        out ReadOnlySpan<byte> value) =>
        StunMessage.TryReadAttribute(ref attributes, out type, out value);

    private static bool TryValidateRequestHeader(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId,
        ushort expectedMessageType,
        out ReadOnlySpan<byte> attributes)
    {
        attributes = default;
        if (packet.Length < StunMessage.HeaderLength ||
            transactionId.Length < StunMessage.TransactionIdLength ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != expectedMessageType ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie)
        {
            return false;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - StunMessage.HeaderLength)
        {
            return false;
        }

        packet.Slice(8, StunMessage.TransactionIdLength).CopyTo(transactionId);
        attributes = packet.Slice(StunMessage.HeaderLength, messageLength);
        return true;
    }

    private static bool TryWriteAuthenticatedRequestHeader(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        ushort messageType,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey,
        out int offset)
    {
        offset = 0;
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(nonce);
        if (transactionId.Length < StunMessage.TransactionIdLength ||
            longTermCredentialKey.Length == 0)
        {
            return false;
        }

        if (destination.Length < StunMessage.HeaderLength)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, messageType);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);
        offset = StunMessage.HeaderLength;
        return true;
    }

    private static bool TryWriteLongTermCredentialAttributes(
        Span<byte> destination,
        ref int offset,
        string username,
        string realm,
        string nonce,
        ReadOnlySpan<byte> longTermCredentialKey) =>
        TryWriteUtf8Attribute(destination, ref offset, Username, username) &&
        TryWriteUtf8Attribute(destination, ref offset, Realm, realm) &&
        TryWriteUtf8Attribute(destination, ref offset, Nonce, nonce) &&
        TryWriteMessageIntegrityAttribute(destination, ref offset, longTermCredentialKey);

    private static bool TryWriteRequestedTransportAttribute(Span<byte> destination, ref int offset)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryReserveAttribute(RequestedTransport, 4, out Span<byte> value))
        {
            return false;
        }

        value[0] = UdpProtocolNumber;
        offset = writer.Length;
        return true;
    }

    private static bool TryWriteLifetimeAttribute(Span<byte> destination, ref int offset, TimeSpan lifetime)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryWriteUInt32Attribute(Lifetime, (uint)lifetime.TotalSeconds))
        {
            return false;
        }

        offset = writer.Length;
        return true;
    }

    private static bool TryWriteChannelNumberAttribute(Span<byte> destination, ref int offset, ushort channelNumber)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryReserveAttribute(ChannelNumber, 4, out Span<byte> value))
        {
            return false;
        }

        // RFC 8656 section 18.1: the channel number, then two reserved zero bytes.
        BinaryPrimitives.WriteUInt16BigEndian(value, channelNumber);
        offset = writer.Length;
        return true;
    }

    private static bool TryWriteXorAddressAttribute(
        Span<byte> destination,
        ref int offset,
        ushort type,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint endPoint)
    {
        // The writer XORs with the transaction identifier already in the header.
        _ = transactionId;
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryWriteAddressAttribute(type, endPoint, xor: true))
        {
            return false;
        }

        offset = writer.Length;
        return true;
    }

    private static bool TryWriteUtf8Attribute(Span<byte> destination, ref int offset, ushort type, string value)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryWriteUtf8Attribute(type, value))
        {
            return false;
        }

        offset = writer.Length;
        return true;
    }

    private static bool TryWriteErrorCodeAttribute(Span<byte> destination, ref int offset, int errorCode)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryWriteErrorCodeAttribute(errorCode, string.Empty))
        {
            return false;
        }

        offset = writer.Length;
        return true;
    }

    private static bool TryParseErrorCode(ReadOnlySpan<byte> value, out int errorCode)
    {
        // TURN challenges are read strictly: the reserved bits must be zero.
        errorCode = 0;
        return value.Length >= 4 &&
            value[0] == 0 &&
            value[1] == 0 &&
            (value[2] & 0xF8) == 0 &&
            StunMessage.TryReadErrorCode(value, out errorCode, out _);
    }

    private static bool TryWriteMessageIntegrityAttribute(
        Span<byte> destination,
        ref int offset,
        ReadOnlySpan<byte> longTermCredentialKey)
    {
        var writer = new StunMessageWriter(destination, offset);
        if (!writer.TryWriteMessageIntegrity(longTermCredentialKey))
        {
            return false;
        }

        offset = writer.Length;
        return true;
    }

    private static bool TryParseXorAddress(
        ReadOnlySpan<byte> value,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint endPoint)
    {
        endPoint = new IPEndPoint(IPAddress.None, 0);
        if (value.Length < 4 ||
            value[0] != 0 ||
            !StunMessage.TryReadAddress(value, transactionId, xor: true, out IPEndPoint? parsed))
        {
            return false;
        }

        endPoint = parsed;
        return true;
    }

    private static void WriteXorAddress(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint endPoint)
    {
        _ = StunMessage.TryWriteAddress(destination, transactionId, endPoint, xor: true, out _);
    }

    private static TurnAllocationStatus TryWriteEmptySuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        ushort messageType,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        if (destination.Length < StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.DestinationTooSmall;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, messageType);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
        transactionId[..StunMessage.TransactionIdLength].CopyTo(destination[8..]);
        bytesWritten = StunMessage.HeaderLength;
        return TurnAllocationStatus.Success;
    }

    /// <summary>
    /// Parses a success response that needs no attributes. Real servers still add some, such as
    /// MESSAGE-INTEGRITY, SOFTWARE, LIFETIME, and FINGERPRINT (RFC 8656), so any well-formed
    /// attributes are accepted; integrity is checked by the caller that holds the key.
    /// </summary>
    private static TurnAllocationStatus TryParseSuccessHeader(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId,
        ushort messageType)
    {
        if (packet.Length < StunMessage.HeaderLength ||
            transactionId.Length < StunMessage.TransactionIdLength ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != messageType ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie ||
            !packet.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId[..StunMessage.TransactionIdLength]))
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - StunMessage.HeaderLength)
        {
            return TurnAllocationStatus.InvalidPacket;
        }

        ReadOnlySpan<byte> attributes = packet[StunMessage.HeaderLength..];
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out _, out _))
            {
                return TurnAllocationStatus.InvalidPacket;
            }
        }

        return TurnAllocationStatus.Success;
    }
}

/// <summary>
/// Maintains a UDP TURN relay allocation and its authenticated control-plane operations.
/// </summary>
public sealed class UdpTurnRelayAllocation : ITurnRelayAllocation
{
    private static readonly TimeSpan InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(250);

    private readonly Socket socket;
    private readonly IPEndPoint serverEndPoint;
    private readonly string username;
    private readonly string password;
    private readonly TimeSpan timeout;
    private readonly TurnRefreshPolicy refreshPolicy;
    private readonly object gate = new();
    private readonly SemaphoreSlim controlGate = new(1, 1);
    private readonly Dictionary<IPAddress, IPEndPoint> permissions = new();
    private readonly Dictionary<ushort, IPEndPoint> channels = new();
    private readonly WebRtcAsyncEventQueue<TurnAllocationEvent> events = new();
    private readonly CancellationTokenSource disposal = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Task refreshLoop;
    private string realm;
    private string nonce;
    private byte[] longTermCredentialKey;
    private readonly bool sharedSocket;
    private readonly Dictionary<IPEndPoint, ushort> assignedChannels = new();
    private ushort nextChannel = TurnChannelDataMessage.MinimumChannelNumber;
    private int openChannelPaths;
    private PendingControl? pendingControl;
    private TimeSpan expiresAt;
    private bool disposed;

    private UdpTurnRelayAllocation(
        Socket socket,
        IPEndPoint serverEndPoint,
        IceCandidate candidate,
        TimeSpan lifetime,
        string username,
        string password,
        string realm,
        string nonce,
        byte[] longTermCredentialKey,
        TimeSpan timeout,
        TurnRefreshPolicy refreshPolicy,
        bool sharedSocket = false)
    {
        this.socket = socket;
        this.sharedSocket = sharedSocket;
        this.serverEndPoint = serverEndPoint;
        Candidate = candidate;
        RelayedEndPoint = candidate.EndPoint ?? new IPEndPoint(IPAddress.None, 0);
        Lifetime = lifetime;
        this.username = username;
        this.password = password;
        this.realm = realm;
        this.nonce = nonce;
        this.longTermCredentialKey = longTermCredentialKey;
        this.timeout = timeout;
        this.refreshPolicy = refreshPolicy;
        expiresAt = clock.Elapsed + lifetime;
        refreshLoop = refreshPolicy.Enabled ? RunRefreshLoopAsync(disposal.Token) : Task.CompletedTask;
    }

    /// <inheritdoc />
    public IceCandidate Candidate { get; }

    /// <inheritdoc />
    public IPEndPoint RelayedEndPoint { get; }

    /// <inheritdoc />
    public TimeSpan Lifetime { get; private set; }

    /// <inheritdoc />
    public bool IsExpired { get; private set; }

    /// <inheritdoc />
    public ValueTask<TurnAllocationEvent?> ReadEventAsync(CancellationToken cancellationToken = default)
    {
        return events.ReadAsync(cancellationToken);
    }

    /// <summary>Allocates a UDP TURN relay and keeps the allocation socket open for lifecycle operations.</summary>
    /// <param name="server">The TURN server and long-term credentials.</param>
    /// <param name="localEndPoint">The local address to bind; port 0 picks one.</param>
    /// <param name="timeout">The per-request timeout, 3 seconds by default.</param>
    /// <param name="refreshPolicy">When the allocation refreshes itself; <see cref="TurnRefreshPolicy"/> defaults when null.</param>
    /// <param name="cancellationToken">A token that cancels the allocation.</param>
    public static async ValueTask<UdpTurnRelayAllocation?> AllocateAsync(
        IceServerOptions server,
        IPEndPoint localEndPoint,
        TimeSpan? timeout = null,
        TurnRefreshPolicy? refreshPolicy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
        if (string.IsNullOrEmpty(server.Username) ||
            string.IsNullOrEmpty(server.Credential) ||
            !StunSaslPrep.TryPrepare(server.Credential, out _) ||
            !TryGetUdpTurnServerEndPoint(server.Uri, out string host, out int port))
        {
            return null;
        }

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        IPAddress? address = SelectCompatibleAddress(addresses, localEndPoint.AddressFamily);
        if (address is null)
        {
            return null;
        }

        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(NormalizeBindAddress(localEndPoint.Address, address.AddressFamily), 0));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return await AllocateOnSocketAsync(server, socket, ownsSocket: true, new IPEndPoint(address, port), effectiveTimeout, refreshPolicy, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Allocates on a socket the caller owns, such as an ICE agent's. With <paramref name="ownsSocket"/>
    /// false the allocation never reads the socket after the Allocate exchange: whoever reads it hands
    /// TURN control responses to <see cref="DeliverControl"/>, and disposal leaves the socket open.
    /// With <paramref name="exchange"/>, each Allocate request goes through it instead of a send and receive on the socket
    /// (an ICE factory's gathering, which runs several server transactions on one socket at once).
    /// </summary>
    internal static async ValueTask<UdpTurnRelayAllocation?> AllocateOnSocketAsync(
        IceServerOptions server,
        Socket socket,
        bool ownsSocket,
        IPEndPoint serverEndPoint,
        TimeSpan effectiveTimeout,
        TurnRefreshPolicy? refreshPolicy,
        CancellationToken cancellationToken,
        TurnAllocateExchange? exchange = null)
    {
        if (string.IsNullOrEmpty(server.Username) ||
            string.IsNullOrEmpty(server.Credential) ||
            !StunSaslPrep.TryPrepare(server.Credential, out _))
        {
            if (ownsSocket)
            {
                socket.Dispose();
            }

            return null;
        }

        Socket? owned = ownsSocket ? socket : null;
        try
        {
            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
            byte[] request = new byte[576];
            byte[] response = new byte[576];
            string? realm = server.Realm;
            string? nonce = server.Nonce;
            byte[]? key = !string.IsNullOrEmpty(realm) && !string.IsNullOrEmpty(nonce)
                ? StunMessage.CreateLongTermCredentialKey(server.Username, realm, server.Credential)
                : null;

            StunBindingMessage.CreateTransactionId(transactionId);
            TurnAllocationStatus writeStatus = key is null
                ? TurnAllocationMessage.TryWriteUdpAllocateRequest(request, transactionId, out int requestLength)
                : TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
                    request,
                    transactionId,
                    server.Username,
                    realm!,
                    nonce!,
                    key,
                    out requestLength);
            if (writeStatus != TurnAllocationStatus.Success)
            {
                return null;
            }

            int receivedBytes = (exchange is null
                ? await SendReceiveAsync(socket, serverEndPoint, request.AsMemory(0, requestLength), response, effectiveTimeout, cancellationToken).ConfigureAwait(false)
                : await exchange(serverEndPoint, request.AsMemory(0, requestLength), response, cancellationToken).ConfigureAwait(false));
            if (receivedBytes <= 0)
            {
                return null;
            }

            TurnAllocationStatus successStatus = TurnAllocationMessage.TryParseAllocateSuccessResponse(
                response.AsSpan(0, receivedBytes),
                transactionId,
                out IPEndPoint relayedEndPoint,
                out TimeSpan lifetime);
            if (successStatus == TurnAllocationStatus.Success &&
                key is not null &&
                !TurnAllocationMessage.TryVerifyMessageIntegrity(response.AsSpan(0, receivedBytes), key))
            {
                // RFC 8489 section 9.2.4: an authenticated request's success must verify with the same key.
                return null;
            }

            if (successStatus != TurnAllocationStatus.Success)
            {
                TurnAllocationStatus challengeStatus = TurnAllocationMessage.TryParseChallengeResponse(
                    response.AsSpan(0, receivedBytes),
                    transactionId,
                    out TurnAllocationChallenge challenge);
                if (challengeStatus is not (TurnAllocationStatus.Unauthorized or TurnAllocationStatus.StaleNonce))
                {
                    return null;
                }

                realm = challenge.Realm;
                nonce = challenge.Nonce;
                key = StunMessage.CreateLongTermCredentialKey(server.Username, realm, server.Credential);
                StunBindingMessage.CreateTransactionId(transactionId);
                writeStatus = TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
                    request,
                    transactionId,
                    server.Username,
                    realm,
                    nonce,
                    key,
                    out requestLength);
                if (writeStatus != TurnAllocationStatus.Success)
                {
                    return null;
                }

                receivedBytes = (exchange is null
                    ? await SendReceiveAsync(socket, serverEndPoint, request.AsMemory(0, requestLength), response, effectiveTimeout, cancellationToken).ConfigureAwait(false)
                    : await exchange(serverEndPoint, request.AsMemory(0, requestLength), response, cancellationToken).ConfigureAwait(false));
                if (receivedBytes <= 0 ||
                    TurnAllocationMessage.TryParseAllocateSuccessResponse(
                        response.AsSpan(0, receivedBytes),
                        transactionId,
                        out relayedEndPoint,
                        out lifetime) != TurnAllocationStatus.Success ||
                    !TurnAllocationMessage.TryVerifyMessageIntegrity(response.AsSpan(0, receivedBytes), key))
                {
                    return null;
                }
            }

            if (string.IsNullOrEmpty(realm) || string.IsNullOrEmpty(nonce) || key is null)
            {
                return null;
            }

            // The related address would reveal the host behind the relay, which relay-only exists to
            // hide; browsers advertise 0.0.0.0 0 for relay candidates in that mode, and so does HPD.
            var candidate = new IceCandidate
            {
                Foundation = "relay",
                ComponentId = 1,
                Transport = "UDP",
                Priority = 16_777_215,
                EndPoint = relayedEndPoint,
                CandidateType = IceCandidateType.Relay,
                ExtensionAttributes = new[]
                {
                    new IceCandidateAttribute { Name = "raddr", Value = "0.0.0.0" },
                    new IceCandidateAttribute { Name = "rport", Value = "0" },
                    new IceCandidateAttribute { Name = "turn-lifetime", Value = ((uint)lifetime.TotalSeconds).ToString(CultureInfo.InvariantCulture) }
                }
            };

            var allocation = new UdpTurnRelayAllocation(
                socket,
                serverEndPoint,
                candidate,
                lifetime,
                server.Username,
                server.Credential,
                realm,
                nonce,
                key,
                effectiveTimeout,
                refreshPolicy ?? new TurnRefreshPolicy(),
                sharedSocket: !ownsSocket);
            owned = null;
            return allocation;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> CreatePermissionAsync(IPEndPoint peerEndPoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        bool created = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedCreatePermissionRequest(
                    destination,
                    transactionId,
                    peerEndPoint,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            TurnAllocationMessage.TryParseCreatePermissionSuccessResponse,
            cancellationToken).ConfigureAwait(false);
        if (created)
        {
            lock (gate)
            {
                permissions[peerEndPoint.Address] = peerEndPoint;
            }
        }

        return created;
    }

    /// <inheritdoc />
    public async ValueTask<bool> BindChannelAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        bool bound = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedChannelBindRequest(
                    destination,
                    transactionId,
                    channelNumber,
                    peerEndPoint,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            TurnAllocationMessage.TryParseChannelBindSuccessResponse,
            cancellationToken).ConfigureAwait(false);
        if (bound)
        {
            lock (gate)
            {
                channels[channelNumber] = peerEndPoint;
            }
        }

        return bound;
    }

    /// <inheritdoc />
    /// <remarks>
    /// While the returned path is open, TURN control responses arrive through it, so the path must
    /// keep being read for background refreshes to succeed.
    /// </remarks>
    public async ValueTask<IDatagramPath?> OpenChannelDataPathAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        if (disposed ||
            !await CreatePermissionAsync(peerEndPoint, cancellationToken).ConfigureAwait(false) ||
            !await BindChannelAsync(channelNumber, peerEndPoint, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Interlocked.Increment(ref openChannelPaths);
        return new TurnChannelDataDatagramPath(
            new UdpDatagramPath(socket, serverEndPoint, new UdpDatagramPathOptions(), ownsSocket: false),
            channelNumber,
            maximumPayloadLength: 1500,
            DispatchControlResponse,
            () => Interlocked.Decrement(ref openChannelPaths));
    }

    /// <inheritdoc />
    public async ValueTask<bool> RefreshAsync(TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        TimeSpan? granted = null;
        bool refreshed = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedRefreshRequest(
                    destination,
                    transactionId,
                    lifetime,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            (ReadOnlySpan<byte> packet, ReadOnlySpan<byte> transactionId) =>
                TurnAllocationMessage.TryParseRefreshSuccessResponse(packet, transactionId, out granted),
            cancellationToken).ConfigureAwait(false);
        if (refreshed)
        {
            // RFC 8656 section 7.3: the server decides the lifetime; the requested one is only a hint.
            TimeSpan effective = granted ?? lifetime;
            Lifetime = effective;
            lock (gate)
            {
                expiresAt = clock.Elapsed + effective;
            }
        }

        return refreshed;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        await disposal.CancelAsync().ConfigureAwait(false);
        try
        {
            await refreshLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            if (!IsExpired)
            {
                // On a shared socket the reader may already be gone, so the delete is sent but not
                // waited on for long; the server expires the allocation anyway.
                using var source = new CancellationTokenSource(sharedSocket ? TimeSpan.FromMilliseconds(250) : timeout);
                _ = await RefreshAsync(TimeSpan.Zero, source.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            disposed = true;
            events.Complete();
            if (!sharedSocket)
            {
                socket.Dispose();
            }

            disposal.Dispose();
        }
    }

    private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
    {
        TimeSpan nextAllocationRefresh = ScheduleAllocationRefresh(clock.Elapsed);
        TimeSpan nextBindingRefresh = clock.Elapsed + refreshPolicy.BindingRefreshInterval;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan next = nextAllocationRefresh < nextBindingRefresh ? nextAllocationRefresh : nextBindingRefresh;
                TimeSpan delay = next - clock.Elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                if (clock.Elapsed >= nextAllocationRefresh)
                {
                    TimeSpan requested = Lifetime > TimeSpan.Zero ? Lifetime : TimeSpan.FromMinutes(10);
                    if (await RefreshAsync(requested, cancellationToken).ConfigureAwait(false))
                    {
                        events.Enqueue(new TurnAllocationEvent { Kind = TurnAllocationEventKind.AllocationRefreshed });
                        nextAllocationRefresh = ScheduleAllocationRefresh(clock.Elapsed);
                    }
                    else if (HasExpired())
                    {
                        IsExpired = true;
                        events.Enqueue(new TurnAllocationEvent
                        {
                            Kind = TurnAllocationEventKind.Expired,
                            Message = "The TURN allocation lifetime passed without a successful refresh."
                        });
                        return;
                    }
                    else
                    {
                        events.Enqueue(new TurnAllocationEvent
                        {
                            Kind = TurnAllocationEventKind.RefreshFailed,
                            Message = "The TURN allocation refresh failed and will be retried."
                        });
                        nextAllocationRefresh = clock.Elapsed + refreshPolicy.RetryInterval;
                    }
                }

                if (clock.Elapsed >= nextBindingRefresh)
                {
                    if (await RefreshBindingsAsync(cancellationToken).ConfigureAwait(false))
                    {
                        events.Enqueue(new TurnAllocationEvent { Kind = TurnAllocationEventKind.BindingsRefreshed });
                        nextBindingRefresh = clock.Elapsed + refreshPolicy.BindingRefreshInterval;
                    }
                    else
                    {
                        events.Enqueue(new TurnAllocationEvent
                        {
                            Kind = TurnAllocationEventKind.RefreshFailed,
                            Message = "A TURN permission or channel binding refresh failed and will be retried."
                        });
                        nextBindingRefresh = clock.Elapsed + refreshPolicy.RetryInterval;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan ScheduleAllocationRefresh(TimeSpan now)
    {
        TimeSpan beforeExpiry = Lifetime - refreshPolicy.AllocationRefreshMargin;
        TimeSpan half = Lifetime / 2;
        return now + (beforeExpiry > half ? beforeExpiry : half);
    }

    private bool HasExpired()
    {
        lock (gate)
        {
            return clock.Elapsed >= expiresAt;
        }
    }

    private async ValueTask<bool> RefreshBindingsAsync(CancellationToken cancellationToken)
    {
        KeyValuePair<ushort, IPEndPoint>[] channelSnapshot;
        List<IPEndPoint> permissionSnapshot = [];
        lock (gate)
        {
            channelSnapshot = [.. channels];
            HashSet<IPAddress> covered = [];
            foreach (KeyValuePair<ushort, IPEndPoint> channel in channelSnapshot)
            {
                covered.Add(channel.Value.Address);
            }

            foreach (KeyValuePair<IPAddress, IPEndPoint> permission in permissions)
            {
                if (!covered.Contains(permission.Key))
                {
                    permissionSnapshot.Add(permission.Value);
                }
            }
        }

        bool succeeded = true;

        // RFC 8656 section 12: re-binding a channel refreshes the binding and its peer's permission.
        foreach (KeyValuePair<ushort, IPEndPoint> channel in channelSnapshot)
        {
            succeeded &= await BindChannelAsync(channel.Key, channel.Value, cancellationToken).ConfigureAwait(false);
        }

        foreach (IPEndPoint peer in permissionSnapshot)
        {
            succeeded &= await CreatePermissionAsync(peer, cancellationToken).ConfigureAwait(false);
        }

        return succeeded;
    }

    private readonly struct Credentials
    {
        public required string Username { get; init; }

        public required string Realm { get; init; }

        public required string Nonce { get; init; }

        public required byte[] Key { get; init; }
    }

    private delegate TurnAllocationStatus TryWriteTurnRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        in Credentials credentials,
        out int bytesWritten);

    private delegate TurnAllocationStatus TryParseTurnSuccess(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId);

    private async ValueTask<bool> SendControlRequestAsync(
        TryWriteTurnRequest writeRequest,
        TryParseTurnSuccess parseSuccess,
        CancellationToken cancellationToken)
    {
        if (disposed)
        {
            return false;
        }

        await controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
            byte[] request = new byte[576];
            byte[] response = new byte[576];

            // One retry: a 401 or 438 carries the realm and nonce the server wants (RFC 8489 9.2.4).
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Credentials credentials;
                lock (gate)
                {
                    credentials = new Credentials
                    {
                        Username = username,
                        Realm = realm,
                        Nonce = nonce,
                        Key = longTermCredentialKey
                    };
                }

                StunBindingMessage.CreateTransactionId(transactionId);
                if (writeRequest(request, transactionId, credentials, out int requestLength) != TurnAllocationStatus.Success)
                {
                    return false;
                }

                int receivedBytes = await ExchangeAsync(
                    request.AsMemory(0, requestLength),
                    transactionId,
                    response,
                    cancellationToken).ConfigureAwait(false);
                if (receivedBytes <= 0)
                {
                    return false;
                }

                ReadOnlySpan<byte> packet = response.AsSpan(0, receivedBytes);
                if (parseSuccess(packet, transactionId) == TurnAllocationStatus.Success)
                {
                    // RFC 8489 section 9.2.4: a success response to an authenticated request must carry a
                    // MESSAGE-INTEGRITY made with the same key, or it is discarded.
                    return TurnAllocationMessage.TryVerifyMessageIntegrity(packet, credentials.Key);
                }

                if (TurnAllocationMessage.TryParseChallengeResponse(packet, transactionId, out TurnAllocationChallenge challenge) is
                    not (TurnAllocationStatus.Unauthorized or TurnAllocationStatus.StaleNonce))
                {
                    return false;
                }

                lock (gate)
                {
                    if (!string.Equals(realm, challenge.Realm, StringComparison.Ordinal))
                    {
                        realm = challenge.Realm;
                        longTermCredentialKey = StunMessage.CreateLongTermCredentialKey(username, realm, password);
                    }

                    nonce = challenge.Nonce;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            controlGate.Release();
        }
    }

    /// <summary>
    /// Sends a control request with retransmission until a response with the same transaction id
    /// arrives or the timeout passes. While a ChannelData path is open, responses arrive through
    /// that path; otherwise the allocation reads the socket itself.
    /// </summary>
    private async ValueTask<int> ExchangeAsync(
        ReadOnlyMemory<byte> request,
        byte[] transactionId,
        byte[] response,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var pending = new PendingControl(transactionId, response);
        lock (gate)
        {
            pendingControl = pending;
        }

        try
        {
            Task<int> received = sharedSocket || Volatile.Read(ref openChannelPaths) > 0
                ? pending.Completion.Task
                : ReceiveDirectAsync(pending, timeoutSource.Token);
            TimeSpan retransmission = InitialRetransmissionTimeout;
            while (true)
            {
                _ = await socket.SendToAsync(request, SocketFlags.None, serverEndPoint, timeoutSource.Token).ConfigureAwait(false);
                Task finished = await Task.WhenAny(received, Task.Delay(retransmission, timeoutSource.Token)).ConfigureAwait(false);
                if (finished == received)
                {
                    return await received.ConfigureAwait(false);
                }

                timeoutSource.Token.ThrowIfCancellationRequested();
                retransmission *= 2;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(pendingControl, pending))
                {
                    pendingControl = null;
                }
            }
        }
    }

    private async Task<int> ReceiveDirectAsync(PendingControl pending, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[576];
        EndPoint any = new IPEndPoint(
            serverEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);
        while (true)
        {
            SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, cancellationToken)
                .ConfigureAwait(false);
            if (result.RemoteEndPoint is IPEndPoint source &&
                source.Address.Equals(serverEndPoint.Address) &&
                source.Port == serverEndPoint.Port &&
                pending.TryComplete(buffer.AsSpan(0, result.ReceivedBytes)))
            {
                return await pending.Completion.Task.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Gets the TURN server endpoint the allocation talks to.</summary>
    internal IPEndPoint ServerEndPoint => serverEndPoint;

    /// <summary>
    /// Gets the channel number for a peer, stable for the allocation's life, so a reconnect binds the
    /// same channel to the same peer (a refresh) rather than a second one.
    /// </summary>
    internal bool TryGetChannelFor(IPEndPoint peer, out ushort channel)
    {
        lock (gate)
        {
            if (assignedChannels.TryGetValue(peer, out channel))
            {
                return true;
            }

            if (nextChannel > TurnChannelDataMessage.MaximumChannelNumber)
            {
                return false;
            }

            channel = nextChannel++;
            assignedChannels[peer] = channel;
            return true;
        }
    }

    /// <summary>Hands the allocation a TURN control response read from the shared socket.</summary>
    internal void DeliverControl(ReadOnlySpan<byte> datagram) => DispatchControlResponse(datagram);

    /// <summary>Wraps a path to the server in ChannelData for one bound channel, routing control responses back here.</summary>
    internal IDatagramPath CreateSharedChannelPath(IDatagramPath serverPath, ushort channel) =>
        new TurnChannelDataDatagramPath(serverPath, channel, maximumPayloadLength: 1500, DispatchControlResponse, onDisposed: null);

    private void DispatchControlResponse(ReadOnlySpan<byte> datagram)
    {
        PendingControl? pending;
        lock (gate)
        {
            pending = pendingControl;
        }

        pending?.TryComplete(datagram);
    }

    private sealed class PendingControl(byte[] transactionId, byte[] response)
    {
        public TaskCompletionSource<int> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryComplete(ReadOnlySpan<byte> datagram)
        {
            if (datagram.Length < StunMessage.HeaderLength ||
                datagram.Length > response.Length ||
                !datagram.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId) ||
                Completion.Task.IsCompleted)
            {
                return false;
            }

            datagram.CopyTo(response);
            return Completion.TrySetResult(datagram.Length);
        }
    }

    private static async ValueTask<int> SendReceiveAsync(
        Socket socket,
        IPEndPoint serverEndPoint,
        ReadOnlyMemory<byte> request,
        byte[] response,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        _ = await socket.SendToAsync(request, SocketFlags.None, serverEndPoint, timeoutSource.Token)
            .ConfigureAwait(false);

        // On a shared ICE socket other datagrams can arrive first, such as a late answer to a STUN
        // Binding request from server-reflexive gathering; only the answer to this request counts.
        ReadOnlyMemory<byte> transactionId = request.Slice(8, StunMessage.TransactionIdLength);
        EndPoint remote = new IPEndPoint(
            serverEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);
        while (true)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(
                    response,
                    SocketFlags.None,
                    remote,
                    timeoutSource.Token).ConfigureAwait(false);
            }
            catch (SocketException) when (!timeoutSource.IsCancellationRequested)
            {
                // ICMP port-unreachable from an earlier send surfaces as a reset on some platforms.
                continue;
            }

            if (result.RemoteEndPoint is IPEndPoint responseEndPoint &&
                responseEndPoint.Address.Equals(serverEndPoint.Address) &&
                responseEndPoint.Port == serverEndPoint.Port &&
                result.ReceivedBytes >= StunMessage.HeaderLength &&
                response.AsSpan(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId.Span))
            {
                return result.ReceivedBytes;
            }
        }
    }

    internal static bool TryGetUdpTurnServerEndPoint(Uri uri, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!uri.Scheme.Equals("turn", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string server = uri.IsAbsoluteUri && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host
            : uri.OriginalString[(uri.Scheme.Length + 1)..];
        int colon = server.LastIndexOf(':');
        if (colon >= 0 && int.TryParse(server[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort))
        {
            host = server[..colon];
            port = parsedPort;
        }
        else
        {
            host = server;
            port = 3478;
        }

        return !string.IsNullOrWhiteSpace(host) && port is >= IPEndPoint.MinPort and <= IPEndPoint.MaxPort;
    }

    private static IPAddress? SelectCompatibleAddress(IPAddress[] addresses, AddressFamily addressFamily)
    {
        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == addressFamily)
            {
                return addresses[i];
            }
        }

        return addresses.Length == 0 ? null : addresses[0];
    }

    private static IPAddress NormalizeBindAddress(IPAddress address, AddressFamily addressFamily)
    {
        if (addressFamily == AddressFamily.InterNetworkV6)
        {
            return address.AddressFamily == AddressFamily.InterNetworkV6 && !address.Equals(IPAddress.IPv6Loopback)
                ? address
                : IPAddress.IPv6Any;
        }

        return address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Loopback)
            ? address
            : IPAddress.Any;
    }
}

/// <summary>
/// Resolves host names through <see cref="Dns"/> for deployments that provide mDNS through the platform resolver.
/// </summary>
public sealed class SystemNetIceMdnsResolver : IIceMdnsResolver
{
    /// <inheritdoc />
    public async ValueTask<IPAddress?> ResolveAsync(string hostName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(hostName, cancellationToken).ConfigureAwait(false);
        return addresses.Length == 0 ? null : addresses[0];
    }
}

/// <summary>
/// Configures an ICE datagram path factory.
/// </summary>
public sealed class IceDatagramPathOptions
{
    /// <summary>Gets the ICE mode.</summary>
    public required IceMode Mode { get; init; }

    /// <summary>
    /// Gets the local UDP bind endpoint. Its port must be 0 when <see cref="Ports"/> is set; the
    /// address is used either way.
    /// </summary>
    public required IPEndPoint BindEndPoint { get; init; }

    /// <summary>
    /// Gets the UDP ports the ICE socket may use, or null for the port in <see cref="BindEndPoint"/>
    /// (0 lets the operating system pick one). The factory binds the first free port in the range and
    /// throws <see cref="System.IO.IOException"/>, naming the range, when every port is in use.
    /// </summary>
    public UdpPortRange? Ports { get; init; }

    /// <summary>Gets an advertised public address override for host candidates.</summary>
    public IPAddress? AdvertisedAddress { get; init; }

    /// <summary>
    /// Gets configured STUN and TURN servers. For each <c>stun:</c> server a full ICE factory sends a
    /// Binding request from the ICE socket itself and gathers the server-reflexive candidate it learns;
    /// a TURN relay is allocated on the same socket.
    /// </summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>Gets the local candidate gathering policy.</summary>
    public IceGatheringPolicy GatheringPolicy { get; init; } = IceGatheringPolicy.All;

    /// <summary>Gets a value indicating whether remote mDNS candidates may be resolved.</summary>
    public bool EnableMdnsCandidateResolution { get; init; } = true;

    /// <summary>Gets the explicit mDNS resolver used for remote mDNS candidates.</summary>
    public IIceMdnsResolver? MdnsResolver { get; init; }

    /// <summary>Gets the timeout for one remote mDNS candidate resolution attempt.</summary>
    public TimeSpan MdnsResolutionTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the number of additional mDNS resolution attempts after the first failure.</summary>
    public int MdnsResolutionRetryCount { get; init; }

    /// <summary>
    /// Gets the ICE role. The offerer is normally controlling and the answerer controlled, so an
    /// HPD server answering a browser offer is controlled. ICE-lite agents are always controlled.
    /// </summary>
    public IceRole Role { get; init; } = IceRole.Controlled;

    /// <summary>Gets a value indicating whether ICE restart operations are allowed.</summary>
    public bool EnableIceRestart { get; init; } = true;

    /// <summary>Gets the connectivity-check pacing interval.</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Gets the selected-pair keepalive interval.</summary>
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets the liveness timeout before degraded state.</summary>
    public TimeSpan DegradedTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets how long connecting may take before it fails, and the liveness timeout before failed state.
    /// Connecting fails sooner once the remote side has ended its candidates and every candidate pair has failed.
    /// </summary>
    public TimeSpan FailedTimeout { get; init; } = TimeSpan.FromSeconds(16);

    /// <summary>
    /// Gets how long a full ICE factory may spend gathering server-reflexive and relay candidates. Every STUN and TURN
    /// server is queried at once, each within what is left of this time, so gathering ends by it however many servers
    /// there are; host candidates are available at once and never wait for it. When it runs out, gathering completes with
    /// the candidates found so far, and the servers that did not answer are logged as a warning. Five seconds by default.
    /// </summary>
    public TimeSpan GatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the factory of the logger that reports candidate gathering (category
    /// <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>, event ids 5150-5199): STUN and TURN servers that cannot be
    /// resolved, do not answer, or refuse an allocation. Null for <see cref="NullLoggerFactory"/> (no logging).
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

internal static class IceDatagramPathOptionsValidator
{
    public static void Validate(IceDatagramPathOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.BindEndPoint);

        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ICE mode must be a defined value.");
        }

        if (!Enum.IsDefined(options.GatheringPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ICE gathering policy must be a defined value.");
        }

        if (options.Ports is not null && options.BindEndPoint.Port != 0)
        {
            throw new ArgumentException("ICE bind endpoint port must be 0 when a port range is set.", nameof(options));
        }

        if (options.AdvertisedAddress is not null &&
            options.AdvertisedAddress.AddressFamily != options.BindEndPoint.AddressFamily)
        {
            throw new ArgumentException("Advertised ICE address family must match the bind endpoint address family.", nameof(options));
        }

        if (options.CheckInterval <= TimeSpan.Zero ||
            options.KeepAliveInterval <= TimeSpan.Zero ||
            options.DegradedTimeout <= TimeSpan.Zero ||
            options.FailedTimeout <= TimeSpan.Zero ||
            options.MdnsResolutionTimeout <= TimeSpan.Zero ||
            options.GatheringTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ICE pacing and timeout values must be positive.");
        }

        if (options.MdnsResolutionRetryCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ICE mDNS retry count must not be negative.");
        }

        if (options.FailedTimeout <= options.DegradedTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ICE failed timeout must be greater than degraded timeout.");
        }

        ReadOnlySpan<IceServerOptions> iceServers = options.IceServers.Span;
        for (int i = 0; i < iceServers.Length; i++)
        {
            ValidateIceServer(iceServers[i]);
        }
    }

    private static void ValidateIceServer(IceServerOptions? server)
    {
        if (server is null)
        {
            throw new ArgumentException("ICE server entries must not be null.");
        }

        if (server.Uri is null)
        {
            throw new ArgumentException("ICE server URI is required.");
        }

        string scheme = server.Uri.Scheme;
        if (!scheme.Equals("stun", StringComparison.OrdinalIgnoreCase) &&
            !scheme.Equals("stuns", StringComparison.OrdinalIgnoreCase) &&
            !scheme.Equals("turn", StringComparison.OrdinalIgnoreCase) &&
            !scheme.Equals("turns", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ICE server URI scheme must be stun, stuns, turn, or turns.");
        }
    }
}

/// <summary>
/// Represents a parsed ICE candidate accepted by the ICE layer.
/// </summary>
public readonly struct IceCandidate
{
    /// <summary>Gets the candidate foundation.</summary>
    public required string Foundation { get; init; }

    /// <summary>Gets the component identifier.</summary>
    public required int ComponentId { get; init; }

    /// <summary>Gets the transport, usually UDP.</summary>
    public required string Transport { get; init; }

    /// <summary>Gets the candidate priority.</summary>
    public required uint Priority { get; init; }

    /// <summary>Gets the candidate endpoint when directly addressable.</summary>
    public IPEndPoint? EndPoint { get; init; }

    /// <summary>Gets the candidate port when the endpoint address is unresolved.</summary>
    public int? Port { get; init; }

    /// <summary>Gets the unresolved mDNS host name when present.</summary>
    public string? MdnsHostName { get; init; }

    /// <summary>Gets the candidate type.</summary>
    public required IceCandidateType CandidateType { get; init; }

    /// <summary>Gets the SDP media identifier when present.</summary>
    public string? SdpMid { get; init; }

    /// <summary>Gets optional unknown candidate extension attributes parsed outside media hot paths.</summary>
    public ReadOnlyMemory<IceCandidateAttribute> ExtensionAttributes { get; init; }
}

/// <summary>
/// Represents one parsed ICE candidate extension attribute.
/// </summary>
public readonly struct IceCandidateAttribute
{
    /// <summary>Gets the attribute name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the attribute value, or null for valueless attributes.</summary>
    public string? Value { get; init; }
}

/// <summary>
/// Parses and writes ICE candidate attributes through manual AOT-safe logic.
/// </summary>
public static class IceCandidateParser
{
    /// <summary>
    /// Attempts to parse one ICE candidate attribute value.
    /// </summary>
    public static bool TryParse(
        ReadOnlySpan<char> candidate,
        string? sdpMid,
        out IceCandidate parsedCandidate,
        out IceCandidateRejectReason rejectReason)
    {
        parsedCandidate = default;
        rejectReason = IceCandidateRejectReason.None;

        ReadOnlySpan<char> value = candidate.Trim();
        if (sdpMid is not null && string.IsNullOrWhiteSpace(sdpMid))
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        if (value.IsEmpty || ContainsDisallowedCandidateWhitespace(value))
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        const string Prefix = "candidate:";
        if (value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[Prefix.Length..];
        }

        string[] parts = value.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8 || !parts[6].Equals("typ", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int componentId) ||
            !IsValidComponentId(componentId) ||
            !uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out uint priority) ||
            !int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        string transport = parts[2];
        if (!transport.Equals("udp", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = IceCandidateRejectReason.UnsupportedTransport;
            return false;
        }

        if (!TryParseCandidateType(parts[7], out IceCandidateType candidateType))
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        IPEndPoint? endPoint = null;
        string? mdnsHostName = null;
        if (IPAddress.TryParse(parts[4], out IPAddress? address))
        {
            endPoint = new IPEndPoint(address, port);
        }
        else if (parts[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            if (candidateType != IceCandidateType.Host)
            {
                rejectReason = IceCandidateRejectReason.InvalidSyntax;
                return false;
            }

            mdnsHostName = parts[4];
        }
        else
        {
            rejectReason = IceCandidateRejectReason.InvalidSyntax;
            return false;
        }

        var attributes = new List<IceCandidateAttribute>();
        for (int i = 8; i < parts.Length; i++)
        {
            string name = parts[i];
            string? attributeValue = null;
            bool requiresValue = CandidateAttributeRequiresValue(name);
            if (i + 1 < parts.Length && !CandidateAttributeRequiresValue(parts[i + 1]))
            {
                attributeValue = parts[++i];
            }
            else if (requiresValue)
            {
                rejectReason = IceCandidateRejectReason.InvalidSyntax;
                return false;
            }

            attributes.Add(new IceCandidateAttribute { Name = name, Value = attributeValue });
        }

        parsedCandidate = new IceCandidate
        {
            Foundation = parts[0],
            ComponentId = componentId,
            Transport = transport.ToUpperInvariant(),
            Priority = priority,
            EndPoint = endPoint,
            Port = port,
            MdnsHostName = mdnsHostName,
            CandidateType = candidateType,
            SdpMid = sdpMid,
            ExtensionAttributes = attributes.ToArray()
        };
        return true;
    }

    /// <summary>
    /// Writes one ICE candidate attribute value including the candidate prefix.
    /// </summary>
    public static bool TryWrite(in IceCandidate candidate, IBufferWriter<char> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        string? address = candidate.EndPoint?.Address.ToString() ?? candidate.MdnsHostName;
        int? port = candidate.EndPoint?.Port ?? candidate.Port;
        bool isMdnsCandidate = candidate.EndPoint is null && candidate.MdnsHostName is not null;
        if (!TryValidateWriteCandidate(candidate, address, port, isMdnsCandidate, out string candidateType))
        {
            return false;
        }

        Write(destination, "candidate:");
        Write(destination, candidate.Foundation);
        Write(destination, " ");
        Write(destination, candidate.ComponentId.ToString(CultureInfo.InvariantCulture));
        Write(destination, " ");
        Write(destination, candidate.Transport.ToLowerInvariant());
        Write(destination, " ");
        Write(destination, candidate.Priority.ToString(CultureInfo.InvariantCulture));
        Write(destination, " ");
        Write(destination, address);
        Write(destination, " ");
        Write(destination, port.Value.ToString(CultureInfo.InvariantCulture));
        Write(destination, " typ ");
        Write(destination, candidateType);

        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            Write(destination, " ");
            Write(destination, attribute.Name);
            if (attribute.Value is not null)
            {
                Write(destination, " ");
                Write(destination, attribute.Value);
            }
        }

        return true;
    }

    private static bool TryValidateWriteCandidate(
        in IceCandidate candidate,
        [NotNullWhen(true)] string? address,
        [NotNullWhen(true)] int? port,
        bool isMdnsCandidate,
        out string candidateType)
    {
        candidateType = string.Empty;
        if (!IsValidCandidateToken(candidate.Foundation) ||
            string.IsNullOrWhiteSpace(candidate.Transport) ||
            ContainsAsciiWhitespace(candidate.Transport.AsSpan()) ||
            !candidate.Transport.Equals("udp", StringComparison.OrdinalIgnoreCase) ||
            !IsValidComponentId(candidate.ComponentId) ||
            (candidate.EndPoint is not null && candidate.MdnsHostName is not null) ||
            !IsValidCandidateToken(address) ||
            port is null ||
            port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort ||
            (isMdnsCandidate && candidate.CandidateType != IceCandidateType.Host) ||
            !TryFormatCandidateType(candidate.CandidateType, out candidateType))
        {
            return false;
        }

        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            if (!IsValidCandidateToken(attribute.Name) ||
                (attribute.Value is null && CandidateAttributeRequiresValue(attribute.Name)) ||
                (attribute.Value is not null && !IsValidCandidateToken(attribute.Value)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidComponentId(int componentId)
    {
        return componentId is 1 or 2;
    }

    private static bool TryParseCandidateType(string value, out IceCandidateType candidateType)
    {
        candidateType = value.ToLowerInvariant() switch
        {
            "host" => IceCandidateType.Host,
            "srflx" => IceCandidateType.ServerReflexive,
            "prflx" => IceCandidateType.PeerReflexive,
            "relay" => IceCandidateType.Relay,
            _ => (IceCandidateType)(-1)
        };
        return candidateType != (IceCandidateType)(-1);
    }

    private static bool TryFormatCandidateType(IceCandidateType candidateType, out string value)
    {
        value = candidateType switch
        {
            IceCandidateType.Host => "host",
            IceCandidateType.ServerReflexive => "srflx",
            IceCandidateType.PeerReflexive => "prflx",
            IceCandidateType.Relay => "relay",
            _ => string.Empty
        };
        return value.Length != 0;
    }

    private static bool CandidateAttributeRequiresValue(string value)
    {
        return value.Equals("raddr", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("rport", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("tcptype", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("generation", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("network-id", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("network-cost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAsciiWhitespace(ReadOnlySpan<char> value)
    {
        foreach (char ch in value)
        {
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsDisallowedCandidateWhitespace(ReadOnlySpan<char> value)
    {
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) && ch != ' ')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidCandidateToken(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && !ContainsAsciiWhitespace(value.AsSpan());
    }

    private static void Write(IBufferWriter<char> destination, string value)
    {
        Span<char> span = destination.GetSpan(value.Length);
        value.AsSpan().CopyTo(span);
        destination.Advance(value.Length);
    }
}

/// <summary>
/// Represents an ICE restart request.
/// </summary>
public readonly struct IceRestartRequest
{
    /// <summary>Gets the new remote credentials.</summary>
    public required IceCredentials RemoteCredentials { get; init; }

    /// <summary>Gets the generation identifier associated with the restart.</summary>
    public required string RestartId { get; init; }
}

/// <summary>
/// Identifies an ICE candidate event kind.
/// </summary>
public enum IceCandidateEventKind
{
    LocalCandidateDiscovered = 0,
    LocalCandidateGatheringComplete = 1,
    RemoteCandidateAccepted = 2,
    RemoteEndOfCandidatesAccepted = 3,
    CandidateRejected = 4
}

/// <summary>
/// Represents an ICE candidate event.
/// </summary>
public readonly struct IceCandidateEvent
{
    /// <summary>Gets the event kind.</summary>
    public required IceCandidateEventKind Kind { get; init; }

    /// <summary>Gets the ICE candidate when present.</summary>
    public IceCandidate Candidate { get; init; }

    /// <summary>Gets the local candidate for WebRTC signaling when present.</summary>
    public WebRtcIceCandidate SignalingCandidate { get; init; }

    /// <summary>Gets the typed rejection reason for rejected candidates.</summary>
    public IceCandidateRejectReason RejectReason { get; init; }

    /// <summary>Gets an optional human-readable rejection message.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// Identifies an ICE path event kind.
/// </summary>
public enum IcePathEventKind
{
    CheckingStarted = 0,
    CandidatePairSucceeded = 1,
    CandidatePairNominated = 2,
    SelectedPairChanged = 3,
    Ready = 4,
    Degraded = 5,
    Failed = 6,
    Closed = 7,
    RestartStarted = 8,
    RestartCompleted = 9
}

/// <summary>
/// Represents an ICE path event.
/// </summary>
public readonly struct IcePathEvent
{
    /// <summary>Gets the event kind.</summary>
    public required IcePathEventKind Kind { get; init; }

    /// <summary>Gets the event timestamp.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Gets the local endpoint for pair events.</summary>
    public IPEndPoint? LocalEndPoint { get; init; }

    /// <summary>Gets the remote endpoint for pair events.</summary>
    public IPEndPoint? RemoteEndPoint { get; init; }

    /// <summary>Gets an optional reason.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets an optional restart identifier.</summary>
    public string? RestartId { get; init; }
}

/// <summary>
/// Produces a validated datagram path using ICE.
/// </summary>
public interface IIceDatagramPathFactory : IAsyncDisposable
{
    /// <summary>Gets the ICE mode.</summary>
    IceMode Mode { get; }

    /// <summary>Gets local ICE credentials.</summary>
    IceCredentials LocalCredentials { get; }

    /// <summary>Reads one local or remote candidate event, or null when candidate events complete.</summary>
    ValueTask<IceCandidateEvent?> ReadCandidateEventAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads one ICE path event, or null when path events complete.</summary>
    ValueTask<IcePathEvent?> ReadPathEventAsync(CancellationToken cancellationToken = default);

    /// <summary>Installs remote ICE credentials.</summary>
    ValueTask SetRemoteCredentialsAsync(IceCredentials credentials, CancellationToken cancellationToken = default);

    /// <summary>Adds a remote ICE candidate.</summary>
    ValueTask AddRemoteCandidateAsync(IceCandidate candidate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signals that no more remote candidates are expected in the current ICE generation (RFC 8838);
    /// connecting then fails as soon as every candidate pair has failed.
    /// </summary>
    ValueTask EndRemoteCandidatesAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts or resumes ICE and returns the selected datagram path.</summary>
    ValueTask<IDatagramPath> ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Performs an ICE restart while preserving the factory contract.</summary>
    ValueTask<IDatagramPath> RestartAsync(IceRestartRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates an ICE-lite datagram path using directly reachable UDP host candidates.
/// </summary>
public sealed class IceLiteDatagramPathFactory : IIceDatagramPathFactory
{
    private readonly PublicHostFullIceDatagramPathFactory inner;

    /// <summary>
    /// Initializes a new instance of the <see cref="IceLiteDatagramPathFactory"/> class.
    /// </summary>
    public IceLiteDatagramPathFactory(IceDatagramPathOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        inner = new PublicHostFullIceDatagramPathFactory(options);
    }

    /// <inheritdoc />
    public IceMode Mode => IceMode.IceLite;

    /// <inheritdoc />
    public IceCredentials LocalCredentials => inner.LocalCredentials;

    /// <inheritdoc />
    public ValueTask<IceCandidateEvent?> ReadCandidateEventAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadCandidateEventAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IcePathEvent?> ReadPathEventAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadPathEventAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask SetRemoteCredentialsAsync(IceCredentials credentials, CancellationToken cancellationToken = default)
    {
        return inner.SetRemoteCredentialsAsync(credentials, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask AddRemoteCandidateAsync(IceCandidate candidate, CancellationToken cancellationToken = default)
    {
        return inner.AddRemoteCandidateAsync(candidate, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask EndRemoteCandidatesAsync(CancellationToken cancellationToken = default)
    {
        return inner.EndRemoteCandidatesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IDatagramPath> ConnectAsync(CancellationToken cancellationToken = default)
    {
        return inner.ConnectAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IDatagramPath> RestartAsync(IceRestartRequest request, CancellationToken cancellationToken = default)
    {
        return inner.RestartAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return inner.DisposeAsync();
    }
}

/// <summary>
/// Creates a public-host ICE datagram path using directly reachable UDP candidates.
/// </summary>
public sealed class PublicHostFullIceDatagramPathFactory : IIceDatagramPathFactory
{
    private readonly WebRtcAsyncEventQueue<IceCandidateEvent> candidateEvents = new();
    private readonly WebRtcAsyncEventQueue<IcePathEvent> pathEvents = new();
    private readonly Socket socket;
    private readonly IPEndPoint localEndPoint;
    private readonly object gate = new();
    private readonly IceDatagramPathOptions options;
    private readonly IceCandidate? localCandidate;
    private readonly ulong tieBreaker = CreateTieBreaker();
    private IceCandidate? selectedRemoteCandidate;
    private IceSocketPath? currentSocketPath;
    private UdpTurnRelayAllocation? relayAllocation;
    private IceCredentials? remoteCredentials;
    private IceConnectivityAgent? activeAgent;
    private bool disposed;
    private bool remoteCandidatesEnded;
    private readonly List<IceCandidate> acceptedRemoteCandidates = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="PublicHostFullIceDatagramPathFactory"/> class.
    /// </summary>
    /// <exception cref="System.IO.IOException">Every port in <see cref="IceDatagramPathOptions.Ports"/> is in use.</exception>
    public PublicHostFullIceDatagramPathFactory(IceDatagramPathOptions options)
    {
        IceDatagramPathOptionsValidator.Validate(options);
        this.options = options;
        socket = BindSocket(options);
        localEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        LocalCredentials = CreateCredentials();
        Mode = IceMode.PublicHostFull;

        if (options.GatheringPolicy != IceGatheringPolicy.RelayOnly)
        {
            localCandidate = CreateHostCandidate();
            EnqueueCandidateEvent(new IceCandidateEvent
            {
                Kind = IceCandidateEventKind.LocalCandidateDiscovered,
                Candidate = localCandidate.Value,
                SignalingCandidate = new WebRtcIceCandidate
                {
                    Candidate = FormatCandidate(localCandidate.Value),
                    SdpMid = localCandidate.Value.SdpMid
                }
            });
        }

        EnqueueCandidateEvent(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.LocalCandidateGatheringComplete
        });
    }

    /// <inheritdoc />
    public IceMode Mode { get; }

    /// <inheritdoc />
    public IceCredentials LocalCredentials { get; private set; }

    /// <inheritdoc />
    public ValueTask<IceCandidateEvent?> ReadCandidateEventAsync(CancellationToken cancellationToken = default)
    {
        return candidateEvents.ReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IcePathEvent?> ReadPathEventAsync(CancellationToken cancellationToken = default)
    {
        return pathEvents.ReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask SetRemoteCredentialsAsync(IceCredentials credentials, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateRemoteCredentials(credentials, nameof(credentials));

        lock (gate)
        {
            remoteCredentials = credentials;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask AddRemoteCandidateAsync(IceCandidate candidate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        IceCandidateRejectReason rejectReason = ValidateRemoteCandidate(candidate);
        if (rejectReason != IceCandidateRejectReason.None)
        {
            EnqueueCandidateEvent(new IceCandidateEvent
            {
                Kind = IceCandidateEventKind.CandidateRejected,
                Candidate = candidate,
                RejectReason = rejectReason,
                Message = FormatRejectReason(rejectReason)
            });
            return;
        }

        IceCandidate acceptedCandidate = candidate;
        if (acceptedCandidate.EndPoint is null &&
            acceptedCandidate.MdnsHostName is not null &&
            options.EnableMdnsCandidateResolution)
        {
            if (acceptedCandidate.Port is null || options.MdnsResolver is null)
            {
                EnqueueRejectedCandidate(candidate, IceCandidateRejectReason.MdnsResolutionFailed);
                return;
            }

            IPAddress? resolvedAddress = await ResolveMdnsCandidateAsync(acceptedCandidate.MdnsHostName, cancellationToken)
                .ConfigureAwait(false);

            if (resolvedAddress is null)
            {
                EnqueueRejectedCandidate(candidate, IceCandidateRejectReason.MdnsResolutionFailed);
                return;
            }

            if (resolvedAddress.AddressFamily != localEndPoint.AddressFamily)
            {
                EnqueueRejectedCandidate(candidate, IceCandidateRejectReason.InvalidSyntax);
                return;
            }

            acceptedCandidate = WithResolvedEndPoint(
                acceptedCandidate,
                new IPEndPoint(resolvedAddress, acceptedCandidate.Port.Value));
        }

        lock (gate)
        {
            foreach (IceCandidate existing in acceptedRemoteCandidates)
            {
                if (AreSameCandidate(existing, acceptedCandidate))
                {
                    EnqueueRejectedCandidate(candidate, IceCandidateRejectReason.Duplicate);
                    return;
                }
            }

            acceptedRemoteCandidates.Add(acceptedCandidate);
            activeAgent?.AddRemoteCandidate(acceptedCandidate);
        }

        EnqueueCandidateEvent(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.RemoteCandidateAccepted,
            Candidate = acceptedCandidate
        });
    }

    /// <summary>
    /// Signals that the remote side sent all its candidates for the current ICE generation (RFC 8838
    /// end-of-candidates). Once every candidate pair has then failed, connecting fails at once instead
    /// of waiting for <see cref="IceDatagramPathOptions.FailedTimeout"/>. An ICE restart starts a new
    /// generation whose candidates are open again.
    /// </summary>
    public ValueTask EndRemoteCandidatesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        lock (gate)
        {
            remoteCandidatesEnded = true;
            activeAgent?.EndRemoteCandidates();
        }

        EnqueueCandidateEvent(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.RemoteEndOfCandidatesAccepted
        });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<IDatagramPath> ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        IceAgentState agentState;
        IceConnectivityAgent agent;
        IceSocketPath? previous;
        lock (gate)
        {
            if (remoteCredentials is null)
            {
                EnqueuePathEvent(IcePathEventKind.Failed, "Remote ICE credentials are missing.");
                throw new InvalidOperationException("Remote ICE credentials must be installed before connecting.");
            }

            if (activeAgent is not null)
            {
                throw new InvalidOperationException("An ICE connect is already in progress.");
            }

            // A restart or reconnect while a path is in use: the agent reads the shared socket and hands
            // that path its datagrams, so media keeps flowing on the old pair (RFC 8445 section 9).
            previous = currentSocketPath;
            previous?.BeginHandOver();

            // ICE-lite answers checks and waits for nomination; it never sends checks (RFC 8445 section 2.5).
            bool lite = options.Mode == IceMode.IceLite;
            agentState = new IceAgentState(
                LocalCredentials,
                remoteCredentials.Value,
                lite ? IceRole.Controlled : options.Role,
                tieBreaker);
            agent = new IceConnectivityAgent(
                socket,
                agentState,
                new IceConnectivityAgentOptions
                {
                    SendChecks = !lite,
                    CheckInterval = options.CheckInterval,
                    PairTimeout = options.DegradedTimeout,
                    ConnectTimeout = options.FailedTimeout,
                    Previous = previous,
                    Relay = relayAllocation is null
                        ? null
                        : new IceRelayTransport
                        {
                            Allocation = relayAllocation,
                            RelayOnly = options.GatheringPolicy == IceGatheringPolicy.RelayOnly
                        }
                },
                CreatePriorityOrderedRemoteCandidateSnapshot(),
                (kind, reason, endPoint) => EnqueuePathEvent(kind, reason, endPoint),
                OnPeerReflexiveCandidate);
            if (remoteCandidatesEnded)
            {
                agent.EndRemoteCandidates();
            }

            activeAgent = agent;
        }

        IceAgentResult? result;
        try
        {
            result = await agent.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            previous?.ResumeSocket();
            throw;
        }
        finally
        {
            lock (gate)
            {
                activeAgent = null;
            }
        }

        if (result is null)
        {
            previous?.ResumeSocket();
            EnqueuePathEvent(IcePathEventKind.Failed, "ICE connectivity checks did not select a candidate pair.");
            throw new InvalidOperationException(agent.FailedAfterEndOfCandidates
                ? "Every ICE candidate pair failed after the remote side ended its candidates."
                : "ICE connectivity checks did not select a candidate pair before the failed timeout.");
        }

        IceCandidate selected = result.Selected;
        lock (gate)
        {
            selectedRemoteCandidate = selected;
        }

        EnqueuePathEvent(IcePathEventKind.SelectedPairChanged, "Selected ICE candidate pair changed.", selected.EndPoint);
        EnqueuePathEvent(IcePathEventKind.Ready, "ICE path ready.", selected.EndPoint);

        // A relayed pair talks to the TURN server in ChannelData on its bound channel; the server
        // relays to the peer, which only ever sees the relayed address.
        IPEndPoint pathRemote = result.Relayed ? relayAllocation!.ServerEndPoint : selected.EndPoint!;
        var socketPath = new IceSocketPath(socket, pathRemote, previous);
        previous?.Retire();
        lock (gate)
        {
            currentSocketPath = socketPath;
        }

        IDatagramPath transport = result.Relayed
            ? relayAllocation!.CreateSharedChannelPath(socketPath, result.Channel)
            : socketPath;

        IPEndPoint selectedEndPoint = selected.EndPoint!;
        return new IceControlledDatagramPath(
            transport,
            agentState,
            result.EarlyDatagrams,
            new IceConsentOptions
            {
                SendChecks = options.Mode != IceMode.IceLite,
                KeepAliveInterval = options.KeepAliveInterval,
                DegradedTimeout = options.DegradedTimeout,
                FailedTimeout = options.FailedTimeout
            },
            (pathState, reason) => EnqueuePathEvent(
                pathState switch
                {
                    PathState.Degraded => IcePathEventKind.Degraded,
                    PathState.Failed => IcePathEventKind.Failed,
                    PathState.Closed => IcePathEventKind.Closed,
                    _ => IcePathEventKind.Ready
                },
                reason,
                selectedEndPoint));
    }

    private void OnPeerReflexiveCandidate(IceCandidate candidate)
    {
        lock (gate)
        {
            acceptedRemoteCandidates.Add(candidate);
        }

        EnqueueCandidateEvent(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.RemoteCandidateAccepted,
            Candidate = candidate
        });
    }

    private static ulong CreateTieBreaker()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }

    /// <inheritdoc />
    public ValueTask<IDatagramPath> RestartAsync(IceRestartRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (!options.EnableIceRestart)
        {
            EnqueuePathEvent(IcePathEventKind.Failed, "ICE restart is disabled.", restartId: request.RestartId);
            throw new InvalidOperationException("ICE restart is disabled for this factory.");
        }

        ValidateRestartRequest(request);
        EnqueuePathEvent(IcePathEventKind.RestartStarted, "ICE restart started.", restartId: request.RestartId);
        lock (gate)
        {
            remoteCredentials = request.RemoteCredentials;
            LocalCredentials = CreateCredentials();

            // A restart is a new ICE generation; its candidates have not ended yet (RFC 8838 section 4).
            remoteCandidatesEnded = false;
        }

        EnqueuePathEvent(IcePathEventKind.RestartCompleted, "ICE restart completed.", restartId: request.RestartId);
        return ConnectAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        UdpTurnRelayAllocation? relay;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            relay = relayAllocation;
        }

        EnqueuePathEvent(IcePathEventKind.Closed, "ICE factory disposed.");
        candidateEvents.Complete();
        pathEvents.Complete();
        if (relay is not null)
        {
            // Releases the allocation on the server before the shared socket closes.
            await relay.DisposeAsync().ConfigureAwait(false);
        }

        socket.Dispose();
    }

    /// <summary>
    /// Starts the STUN transactions of candidate gathering on this factory's socket. Call it before connecting, while
    /// nothing else reads the socket, and dispose it before the ICE agent starts reading.
    /// </summary>
    internal IceServerTransactions StartServerTransactions()
    {
        ThrowIfDisposed();
        return new IceServerTransactions(socket);
    }

    /// <summary>
    /// Learns a server-reflexive candidate from one <c>stun:</c> server: a Binding request (RFC 8489) sent from this
    /// factory's own socket, so the mapping learned is the ICE socket's, retransmitted from 250 ms, doubling, until
    /// <paramref name="deadline"/>. A mapped address equal to the host candidate is not a new candidate
    /// (RFC 8445 section 5.1.3), and nothing is gathered without a host candidate.
    /// </summary>
    internal async ValueTask<IceServerAttempt> QueryServerReflexiveAsync(
        IceServerOptions server,
        int serverIndex,
        IceServerTransactions transactions,
        long deadline,
        CancellationToken cancellationToken)
    {
        if (!TryGetUdpStunServer(server.Uri, out string serverHost, out int serverPort))
        {
            return new IceServerAttempt(server.Uri.Scheme, IceServerOutcome.NotApplicable, null);
        }

        string label = $"stun:{serverHost}:{serverPort}";
        if (localCandidate is not { EndPoint: { } host })
        {
            return new IceServerAttempt(label, IceServerOutcome.NotApplicable, null);
        }

        try
        {
            (IPAddress? address, IceServerOutcome failure) = await ResolveServerAsync(serverHost, deadline, cancellationToken).ConfigureAwait(false);
            if (address is null)
            {
                return new IceServerAttempt(label, failure, null);
            }

            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
            StunBindingMessage.CreateTransactionId(transactionId);
            byte[] request = new byte[StunMessage.HeaderLength];
            _ = StunBindingMessage.TryWriteBindingRequest(request, transactionId, out _);
            byte[]? response = await transactions.ExchangeAsync(new IPEndPoint(address, serverPort), request, deadline, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                return new IceServerAttempt(label, IceServerOutcome.NoAnswer, null);
            }

            if (!StunBindingMessage.TryParseBindingSuccessResponse(response, transactionId, out IPEndPoint mapped))
            {
                return new IceServerAttempt(label, IceServerOutcome.Refused, null);
            }

            return mapped.Equals(host) || mapped.Equals(localEndPoint)
                ? new IceServerAttempt(label, IceServerOutcome.Answered, null)
                : new IceServerAttempt(label, IceServerOutcome.Answered, CreateServerReflexiveCandidate(mapped, host, serverIndex));
        }
        catch (Exception exception) when (IsStopped(exception, cancellationToken))
        {
            return new IceServerAttempt(label, IceServerOutcome.Stopped, null);
        }
    }

    /// <summary>
    /// Allocates a TURN relay on one <c>turn:</c> server, on this factory's own socket, until <paramref name="deadline"/>.
    /// The first allocation to succeed becomes the factory's relay; a later one is released, so a factory keeps one relay.
    /// Afterwards the ICE agent and the selected path read the socket and hand TURN control responses to the allocation.
    /// </summary>
    internal async ValueTask<IceServerAttempt> AllocateRelayAsync(
        IceServerOptions server,
        IceServerTransactions transactions,
        long deadline,
        CancellationToken cancellationToken)
    {
        if (!UdpTurnRelayAllocation.TryGetUdpTurnServerEndPoint(server.Uri, out string serverHost, out int serverPort))
        {
            return new IceServerAttempt(server.Uri.Scheme, IceServerOutcome.NotApplicable, null);
        }

        // The server's host and port only: TURN credentials live in other members and are never part of the label.
        string label = $"turn:{serverHost}:{serverPort}";
        if (string.IsNullOrEmpty(server.Username) || string.IsNullOrEmpty(server.Credential))
        {
            return new IceServerAttempt(label, IceServerOutcome.MissingCredentials, null);
        }

        try
        {
            (IPAddress? address, IceServerOutcome failure) = await ResolveServerAsync(serverHost, deadline, cancellationToken).ConfigureAwait(false);
            if (address is null)
            {
                return new IceServerAttempt(label, failure, null);
            }

            int answered = 0;
            UdpTurnRelayAllocation? allocation = await UdpTurnRelayAllocation.AllocateOnSocketAsync(
                server,
                socket,
                ownsSocket: false,
                new IPEndPoint(address, serverPort),
                TimeSpan.FromSeconds(3),
                refreshPolicy: null,
                cancellationToken,
                async (endPoint, request, response, token) =>
                {
                    byte[]? received = await transactions.ExchangeAsync(endPoint, request, deadline, token).ConfigureAwait(false);
                    if (received is null)
                    {
                        return 0;
                    }

                    Volatile.Write(ref answered, 1);
                    int length = Math.Min(received.Length, response.Length);
                    received.AsSpan(0, length).CopyTo(response);
                    return length;
                }).ConfigureAwait(false);
            if (allocation is null)
            {
                return new IceServerAttempt(label, Volatile.Read(ref answered) == 0 ? IceServerOutcome.NoAnswer : IceServerOutcome.Refused, null);
            }

            bool kept;
            lock (gate)
            {
                kept = !disposed && relayAllocation is null;
                if (kept)
                {
                    relayAllocation = allocation;
                }
            }

            if (!kept)
            {
                // Another server's relay came first (or the factory closed): release this one on the server.
                _ = allocation.DisposeAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
                return new IceServerAttempt(label, IceServerOutcome.Answered, null);
            }

            return new IceServerAttempt(label, IceServerOutcome.Answered, allocation.Candidate);
        }
        catch (Exception exception) when (IsStopped(exception, cancellationToken))
        {
            return new IceServerAttempt(label, IceServerOutcome.Stopped, null);
        }
    }

    private static bool IsStopped(Exception exception, CancellationToken cancellationToken) =>
        (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) ||
        exception is ObjectDisposedException;

    /// <summary>Resolves a server's host to an address of the socket's family before <paramref name="deadline"/>.</summary>
    private async ValueTask<(IPAddress? Address, IceServerOutcome Failure)> ResolveServerAsync(string host, long deadline, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return literal.AddressFamily == socket.AddressFamily ? (literal, IceServerOutcome.Answered) : (null, IceServerOutcome.WrongFamily);
        }

        using var resolving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resolving.CancelAfter(IceServerTransactions.Remaining(deadline));
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, resolving.Token).ConfigureAwait(false);
            IPAddress? address = Array.Find(addresses, candidate => candidate.AddressFamily == socket.AddressFamily);
            return address is null ? (null, IceServerOutcome.WrongFamily) : (address, IceServerOutcome.Answered);
        }
        catch (SocketException)
        {
            return (null, IceServerOutcome.Unresolved);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The name did not resolve within the gathering time.
            return (null, IceServerOutcome.NoAnswer);
        }
    }

    private static IceCandidate CreateServerReflexiveCandidate(IPEndPoint mapped, IPEndPoint host, int serverIndex)
    {
        // RFC 8445 section 5.1.2.1: type preference 100 for server-reflexive, one local preference per server.
        uint priority = (100u << 24) | ((uint)(65535 - Math.Min(serverIndex, 65535)) << 8) | 255u;
        return new IceCandidate
        {
            Foundation = "srflx" + (serverIndex + 1).ToString(CultureInfo.InvariantCulture),
            ComponentId = 1,
            Transport = "UDP",
            Priority = priority,
            EndPoint = mapped,
            CandidateType = IceCandidateType.ServerReflexive,
            ExtensionAttributes = new[]
            {
                new IceCandidateAttribute { Name = "raddr", Value = host.Address.ToString() },
                new IceCandidateAttribute { Name = "rport", Value = host.Port.ToString(CultureInfo.InvariantCulture) }
            }
        };
    }

    /// <summary>Reads the host and port of a <c>stun:</c> URI (RFC 7064); <c>stuns:</c> needs TLS or DTLS and is skipped.</summary>
    private static bool TryGetUdpStunServer(Uri uri, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!uri.Scheme.Equals("stun", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string server = uri.IsAbsoluteUri && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host
            : uri.OriginalString[(uri.Scheme.Length + 1)..];
        int colon = server.LastIndexOf(':');
        int bracket = server.LastIndexOf(']');
        if (colon > bracket && int.TryParse(server[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort))
        {
            host = server[..colon];
            port = parsedPort;
        }
        else
        {
            host = server;
            port = 3478;
        }

        host = host.TrimStart('[').TrimEnd(']');
        return !string.IsNullOrWhiteSpace(host) && port is > IPEndPoint.MinPort and <= IPEndPoint.MaxPort;
    }

    private static Socket BindSocket(IceDatagramPathOptions options)
    {
        if (options.Ports is { } ports)
        {
            return ports.BindUdpSocket(options.BindEndPoint.Address);
        }

        var bound = new Socket(options.BindEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            bound.Bind(options.BindEndPoint);
            return bound;
        }
        catch
        {
            bound.Dispose();
            throw;
        }
    }

    private IceCandidateRejectReason ValidateRemoteCandidate(in IceCandidate candidate)
    {
        if (!IsValidCandidateToken(candidate.Foundation) ||
            !IsValidComponentId(candidate.ComponentId) ||
            !TryFormatCandidateType(candidate.CandidateType, out _) ||
            (candidate.EndPoint is not null && candidate.MdnsHostName is not null) ||
            (candidate.EndPoint is not null && candidate.EndPoint.AddressFamily != localEndPoint.AddressFamily) ||
            (candidate.EndPoint is null && candidate.MdnsHostName is null) ||
            (candidate.MdnsHostName is not null &&
             (!IsValidCandidateToken(candidate.MdnsHostName) ||
              !candidate.MdnsHostName.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
              candidate.Port is null or < IPEndPoint.MinPort or > IPEndPoint.MaxPort ||
              candidate.CandidateType != IceCandidateType.Host)))
        {
            return IceCandidateRejectReason.InvalidSyntax;
        }

        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            if (!IsValidCandidateToken(attribute.Name) ||
                (attribute.Value is null && CandidateAttributeRequiresValue(attribute.Name)) ||
                (attribute.Value is not null && !IsValidCandidateToken(attribute.Value)))
            {
                return IceCandidateRejectReason.InvalidSyntax;
            }
        }

        if (string.IsNullOrWhiteSpace(candidate.Transport) ||
            ContainsAsciiWhitespace(candidate.Transport.AsSpan()))
        {
            return IceCandidateRejectReason.UnsupportedTransport;
        }

        if (!candidate.Transport.Equals("UDP", StringComparison.OrdinalIgnoreCase))
        {
            return IceCandidateRejectReason.UnsupportedTransport;
        }

        if (candidate.EndPoint is null && !options.EnableMdnsCandidateResolution)
        {
            return IceCandidateRejectReason.MdnsResolutionFailed;
        }

        // Relay-only limits local candidates; a remote candidate of any type is reached through the relay.
        return IceCandidateRejectReason.None;
    }

    private static bool IsValidComponentId(int componentId)
    {
        return componentId is 1 or 2;
    }

    private static bool TryFormatCandidateType(IceCandidateType candidateType, out string value)
    {
        value = candidateType switch
        {
            IceCandidateType.Host => "host",
            IceCandidateType.ServerReflexive => "srflx",
            IceCandidateType.PeerReflexive => "prflx",
            IceCandidateType.Relay => "relay",
            _ => string.Empty
        };
        return value.Length != 0;
    }

    private static bool CandidateAttributeRequiresValue(string value)
    {
        return value.Equals("raddr", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("rport", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("tcptype", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("generation", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("network-id", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("network-cost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAsciiWhitespace(ReadOnlySpan<char> value)
    {
        foreach (char ch in value)
        {
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidCandidateToken(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && !ContainsAsciiWhitespace(value.AsSpan());
    }

    private void EnqueueRejectedCandidate(in IceCandidate candidate, IceCandidateRejectReason rejectReason)
    {
        EnqueueCandidateEvent(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.CandidateRejected,
            Candidate = candidate,
            RejectReason = rejectReason,
            Message = FormatRejectReason(rejectReason)
        });
    }

    private static IceCandidate WithResolvedEndPoint(in IceCandidate candidate, IPEndPoint endPoint)
    {
        return new IceCandidate
        {
            Foundation = candidate.Foundation,
            ComponentId = candidate.ComponentId,
            Transport = candidate.Transport,
            Priority = candidate.Priority,
            EndPoint = endPoint,
            Port = candidate.Port,
            MdnsHostName = candidate.MdnsHostName,
            CandidateType = candidate.CandidateType,
            SdpMid = candidate.SdpMid,
            ExtensionAttributes = candidate.ExtensionAttributes
        };
    }

    private async ValueTask<IPAddress?> ResolveMdnsCandidateAsync(
        string hostName,
        CancellationToken cancellationToken)
    {
        IIceMdnsResolver resolver = options.MdnsResolver!;
        int attemptCount = options.MdnsResolutionRetryCount + 1;
        for (int attempt = 0; attempt < attemptCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(options.MdnsResolutionTimeout);

            try
            {
                IPAddress? address = await resolver.ResolveAsync(hostName, attemptCts.Token).ConfigureAwait(false);
                if (address is not null)
                {
                    return address;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (SocketException)
            {
            }
        }

        return null;
    }

    private IceCandidate CreateHostCandidate()
    {
        IPAddress address = options.AdvertisedAddress ?? localEndPoint.Address;
        if (address.Equals(IPAddress.Any))
        {
            address = IPAddress.Loopback;
        }
        else if (address.Equals(IPAddress.IPv6Any))
        {
            address = IPAddress.IPv6Loopback;
        }

        return new IceCandidate
        {
            Foundation = "1",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 2_126_430_207,
            EndPoint = new IPEndPoint(address, localEndPoint.Port),
            CandidateType = IceCandidateType.Host
        };
    }

    private static IceCredentials CreateCredentials()
    {
        return new IceCredentials
        {
            UsernameFragment = CreateToken(8),
            Password = CreateToken(24)
        };
    }

    private static string CreateToken(int byteCount)
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes[..byteCount]);
        return Convert.ToBase64String(bytes[..byteCount])
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string FormatCandidate(in IceCandidate candidate)
    {
        var writer = new ArrayBufferWriter<char>();
        _ = IceCandidateParser.TryWrite(candidate, writer);
        return new string(writer.WrittenSpan);
    }

    private static string FormatRejectReason(IceCandidateRejectReason reason)
    {
        return reason switch
        {
            IceCandidateRejectReason.UnsupportedTransport => "Only UDP ICE candidates are supported by this factory.",
            IceCandidateRejectReason.PolicyRejected => "The ICE candidate was rejected by gathering policy.",
            IceCandidateRejectReason.Duplicate => "The ICE candidate was already accepted.",
            IceCandidateRejectReason.MdnsResolutionFailed => "The ICE candidate requires mDNS resolution that is not available.",
            IceCandidateRejectReason.MissingCredentials => "Remote ICE credentials are missing.",
            _ => "The ICE candidate was rejected."
        };
    }

    private static bool AreSameCandidate(in IceCandidate left, in IceCandidate right)
    {
        if (!left.Foundation.Equals(right.Foundation, StringComparison.Ordinal) ||
            left.ComponentId != right.ComponentId ||
            !left.Transport.Equals(right.Transport, StringComparison.OrdinalIgnoreCase) ||
            left.CandidateType != right.CandidateType)
        {
            return false;
        }

        if (left.EndPoint is not null || right.EndPoint is not null)
        {
            return EqualityComparer<IPEndPoint>.Default.Equals(left.EndPoint, right.EndPoint);
        }

        return string.Equals(left.MdnsHostName, right.MdnsHostName, StringComparison.OrdinalIgnoreCase) &&
            left.Port == right.Port;
    }

    private List<IceCandidate> CreatePriorityOrderedRemoteCandidateSnapshot()
    {
        List<IceCandidate> candidates = new(acceptedRemoteCandidates.Count);
        foreach (IceCandidate candidate in acceptedRemoteCandidates)
        {
            if (candidate.EndPoint is not null)
            {
                candidates.Add(candidate);
            }
        }

        candidates.Sort(static (left, right) => right.Priority.CompareTo(left.Priority));
        return candidates;
    }

    private void EnqueueCandidateEvent(IceCandidateEvent candidateEvent)
    {
        candidateEvents.Enqueue(candidateEvent);
    }

    /// <summary>Attempts to read an already-available ICE candidate event without awaiting future events.</summary>
    public bool TryReadCandidateEvent(out IceCandidateEvent candidateEvent)
    {
        return candidateEvents.TryRead(out candidateEvent);
    }

    private void EnqueuePathEvent(
        IcePathEventKind kind,
        string reason,
        IPEndPoint? remoteEndPoint = null,
        string? restartId = null)
    {
        pathEvents.Enqueue(new IcePathEvent
        {
            Kind = kind,
            At = DateTimeOffset.UtcNow,
            LocalEndPoint = localEndPoint,
            RemoteEndPoint = remoteEndPoint,
            Reason = reason,
            RestartId = restartId
        });
    }

    private void ThrowIfDisposed()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
        }
    }

    private static void ValidateRemoteCredentials(in IceCredentials credentials, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(credentials.UsernameFragment) || string.IsNullOrWhiteSpace(credentials.Password))
        {
            throw new ArgumentException("Remote ICE credentials must include username fragment and password.", parameterName);
        }
    }

    private static void ValidateRestartRequest(in IceRestartRequest request)
    {
        ValidateRemoteCredentials(request.RemoteCredentials, nameof(request));
        if (string.IsNullOrWhiteSpace(request.RestartId))
        {
            throw new ArgumentException("ICE restart requests must include a restart generation identifier.", nameof(request));
        }
    }
}

/// <summary>
/// Creates a full ICE datagram path and gathers host, STUN server-reflexive, and TURN relay
/// candidates, all on one ICE socket: Binding requests to <c>stun:</c> servers and the TURN
/// allocation are sent from the socket that checks and media use.
/// </summary>
public sealed class FullIceDatagramPathFactory : IIceDatagramPathFactory
{
    private readonly PublicHostFullIceDatagramPathFactory inner;
    private readonly IceDatagramPathOptions options;
    private readonly ILogger logger;
    private readonly WebRtcAsyncEventQueue<IceCandidateEvent> gatheredEvents = new();
    private readonly CancellationTokenSource gatheringStop = new();
    private readonly HashSet<IPEndPoint> gatheredEndPoints = [];
    private readonly object gate = new();
    private Task? gathering;
    private bool gatheringCompleteRead;
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="FullIceDatagramPathFactory"/> class.
    /// </summary>
    public FullIceDatagramPathFactory(IceDatagramPathOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(IceGatheringLog.Category);
        inner = new PublicHostFullIceDatagramPathFactory(options);
    }

    /// <inheritdoc />
    public IceMode Mode => IceMode.Full;

    /// <inheritdoc />
    public IceCredentials LocalCredentials => inner.LocalCredentials;

    /// <inheritdoc />
    /// <remarks>
    /// The first read starts gathering. Host candidates come at once; server-reflexive and relay candidates follow as
    /// their servers answer, all servers being queried at once; gathering completes once every server has answered or
    /// <see cref="IceDatagramPathOptions.GatheringTimeout"/> has run out, whichever is first.
    /// </remarks>
    public async ValueTask<IceCandidateEvent?> ReadCandidateEventAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StartGathering();
        if (!Volatile.Read(ref gatheringCompleteRead))
        {
            IceCandidateEvent? next = await gatheredEvents.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (next is null || next.Value.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
            {
                return next;
            }

            Volatile.Write(ref gatheringCompleteRead, true);
            return next;
        }

        return await inner.ReadCandidateEventAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IcePathEvent?> ReadPathEventAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadPathEventAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask SetRemoteCredentialsAsync(IceCredentials credentials, CancellationToken cancellationToken = default)
    {
        return inner.SetRemoteCredentialsAsync(credentials, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask AddRemoteCandidateAsync(IceCandidate candidate, CancellationToken cancellationToken = default)
    {
        return inner.AddRemoteCandidateAsync(candidate, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask EndRemoteCandidatesAsync(CancellationToken cancellationToken = default)
    {
        return inner.EndRemoteCandidatesAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Gathering still running stops first: connectivity checks own the socket from here on.</remarks>
    public async ValueTask<IDatagramPath> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await StopGatheringAsync().ConfigureAwait(false);
        return await inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IDatagramPath> RestartAsync(IceRestartRequest request, CancellationToken cancellationToken = default)
    {
        await StopGatheringAsync().ConfigureAwait(false);
        return await inner.RestartAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        await StopGatheringAsync().ConfigureAwait(false);
        gatheredEvents.Complete();
        gatheringStop.Dispose();
        await inner.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Hands out the host candidates and starts querying the servers, once.</summary>
    private void StartGathering()
    {
        lock (gate)
        {
            if (gathering is not null || disposed)
            {
                return;
            }

            // Host candidates exist from construction: they are available at once and never wait for a server.
            while (inner.TryReadCandidateEvent(out IceCandidateEvent hostEvent))
            {
                if (hostEvent.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
                {
                    gatheredEvents.Enqueue(hostEvent);
                }
            }

            // The budget starts now, not when the gathering task gets a thread, so a busy thread pool cannot stretch it.
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            CancellationToken stop = gatheringStop.Token;
            gathering = Task.Run(() => GatherFromServersAsync(started, stop), CancellationToken.None);
        }
    }

    private async ValueTask StopGatheringAsync()
    {
        Task? running;
        lock (gate)
        {
            running = gathering;
        }

        if (running is null || running.IsCompleted)
        {
            return;
        }

        try
        {
            gatheringStop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await running.ConfigureAwait(false);
    }

    /// <summary>
    /// Queries every STUN and TURN server at once, each within what is left of the gathering time, hands out each
    /// candidate as it arrives, and completes gathering.
    /// </summary>
    private async Task GatherFromServersAsync(long started, CancellationToken stop)
    {
        long deadline = started + (long)(options.GatheringTimeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        var attempts = new List<Task<IceServerAttempt>>();
        IceServerTransactions? transactions = null;
        try
        {
            IceServerOptions[] servers = options.IceServers.ToArray();
            for (int i = 0; i < servers.Length; i++)
            {
                IceServerOptions server = servers[i];
                int index = i;
                bool stun = options.GatheringPolicy == IceGatheringPolicy.All && IsStunServer(server.Uri);
                bool turn = options.GatheringPolicy != IceGatheringPolicy.HostOnly && IsTurnServer(server.Uri);
                if (!stun && !turn)
                {
                    continue;
                }

                transactions ??= inner.StartServerTransactions();
                IceServerTransactions shared = transactions;
                string label = server.Uri.Scheme + " server " + (index + 1).ToString(CultureInfo.InvariantCulture);
                attempts.Add(stun
                    ? AttemptAsync(() => inner.QueryServerReflexiveAsync(server, index, shared, deadline, stop), label)
                    : AttemptAsync(() => inner.AllocateRelayAsync(server, shared, deadline, stop), label));
            }

            if (attempts.Count != 0)
            {
                await Task.WhenAll(attempts).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // The factory closed while gathering started.
        }
        finally
        {
            try
            {
                if (transactions is not null)
                {
                    await transactions.DisposeAsync().ConfigureAwait(false);
                }

                ReportOutcomes(attempts, System.Diagnostics.Stopwatch.GetElapsedTime(started), stop.IsCancellationRequested);
            }
            finally
            {
                // Whatever happened above, readers learn that gathering is over: a lost completion would leave the caller
                // waiting for candidates that never come.
                gatheredEvents.Enqueue(new IceCandidateEvent { Kind = IceCandidateEventKind.LocalCandidateGatheringComplete });
            }
        }
    }

    private async Task<IceServerAttempt> AttemptAsync(Func<ValueTask<IceServerAttempt>> attempt, string server)
    {
        IceServerAttempt result;
        try
        {
            result = await attempt().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A fault in one server's exchange costs that server only; the others and the completion go on.
            IceGatheringLog.ServerFailed(logger, server, exception);
            return new IceServerAttempt(server, IceServerOutcome.Failed, null);
        }

        if (result.Candidate is { EndPoint: { } endPoint } candidate)
        {
            bool added;
            lock (gate)
            {
                // Two STUN servers behind the same NAT map to the same address: one candidate.
                added = gatheredEndPoints.Add(endPoint);
            }

            if (added)
            {
                EnqueueLocalCandidate(candidate);
            }
        }

        return result;
    }

    private void ReportOutcomes(List<Task<IceServerAttempt>> attempts, TimeSpan elapsed, bool stopped)
    {
        var unanswered = new List<string>();
        foreach (Task<IceServerAttempt> attempt in attempts)
        {
            if (!attempt.IsCompletedSuccessfully)
            {
                continue;
            }

            IceServerAttempt result = attempt.Result;
            switch (result.Outcome)
            {
                case IceServerOutcome.Answered when result.Candidate is { } candidate:
                    if (candidate.CandidateType == IceCandidateType.Relay)
                    {
                        IceGatheringLog.TurnAllocated(logger, result.Server, candidate.EndPoint);
                    }
                    else
                    {
                        IceGatheringLog.ServerReflexiveGathered(logger, result.Server, candidate.EndPoint);
                    }

                    break;
                case IceServerOutcome.NoAnswer:
                    unanswered.Add(result.Server);
                    break;
                case IceServerOutcome.Unresolved:
                    IceGatheringLog.ServerUnresolved(logger, result.Server);
                    break;
                case IceServerOutcome.WrongFamily:
                    IceGatheringLog.ServerWrongFamily(logger, result.Server, options.BindEndPoint.AddressFamily);
                    break;
                case IceServerOutcome.Refused:
                    IceGatheringLog.ServerRefused(logger, result.Server);
                    break;
                case IceServerOutcome.MissingCredentials:
                    IceGatheringLog.TurnServerWithoutCredentials(logger, result.Server);
                    break;
            }
        }

        if (unanswered.Count != 0 && !stopped)
        {
            int candidates;
            lock (gate)
            {
                candidates = gatheredEndPoints.Count;
            }

            IceGatheringLog.ServersUnanswered(logger, string.Join(", ", unanswered), elapsed.TotalMilliseconds, candidates);
        }
    }

    private void EnqueueLocalCandidate(in IceCandidate candidate)
    {
        gatheredEvents.Enqueue(new IceCandidateEvent
        {
            Kind = IceCandidateEventKind.LocalCandidateDiscovered,
            Candidate = candidate,
            SignalingCandidate = new WebRtcIceCandidate
            {
                Candidate = FormatCandidate(candidate),
                SdpMid = candidate.SdpMid
            }
        });
    }

    private static bool IsStunServer(Uri uri)
    {
        return uri.Scheme.Equals("stun", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTurnServer(Uri uri)
    {
        return uri.Scheme.Equals("turn", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("turns", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCandidate(in IceCandidate candidate)
    {
        var writer = new ArrayBufferWriter<char>();
        _ = IceCandidateParser.TryWrite(candidate, writer);
        return new string(writer.WrittenSpan);
    }
}

/// <summary>How one STUN or TURN server answered during candidate gathering.</summary>
internal enum IceServerOutcome
{
    /// <summary>The server answered; a candidate came with it unless it adds nothing new.</summary>
    Answered,

    /// <summary>The server is not one this factory queries over UDP, such as <c>stuns:</c>.</summary>
    NotApplicable,

    /// <summary>The server did not answer, or its name did not resolve, within the gathering time.</summary>
    NoAnswer,

    /// <summary>The server's name does not resolve.</summary>
    Unresolved,

    /// <summary>The server has no address of the ICE socket's family.</summary>
    WrongFamily,

    /// <summary>The server answered with an error, such as a refused TURN allocation.</summary>
    Refused,

    /// <summary>A TURN server has no username or credential.</summary>
    MissingCredentials,

    /// <summary>Gathering stopped (the factory connected or closed) before the server answered.</summary>
    Stopped,

    /// <summary>Querying the server failed unexpectedly; the failure is logged and gathering goes on.</summary>
    Failed
}

/// <summary>One server's part in candidate gathering: its label (scheme, host, and port only), how it went, and its candidate.</summary>
internal readonly record struct IceServerAttempt(string Server, IceServerOutcome Outcome, IceCandidate? Candidate);

/// <summary>Sends one TURN Allocate request and returns the response's length in <c>response</c>, or 0 when none came.</summary>
internal delegate ValueTask<int> TurnAllocateExchange(IPEndPoint server, ReadOnlyMemory<byte> request, byte[] response, CancellationToken cancellationToken);

/// <summary>
/// The STUN transactions of candidate gathering on one shared socket: a single receive loop hands each response to the
/// request it answers (same source, same transaction id), so Binding and Allocate requests to several servers run at
/// once. Requests are retransmitted from 250 ms, doubling, until their deadline (RFC 8489 section 6.2.1).
/// </summary>
internal sealed class IceServerTransactions : IAsyncDisposable
{
    private static readonly TimeSpan InitialRetransmission = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxRetransmission = TimeSpan.FromSeconds(4);

    // Task.WaitAsync counts in whole milliseconds: a shorter wait is no wait at all, so less time than this is no time.
    private static readonly TimeSpan MinWait = TimeSpan.FromMilliseconds(1);
    private readonly Socket socket;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<byte[]>> pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private readonly Task receiving;

    public IceServerTransactions(Socket socket)
    {
        this.socket = socket;
        receiving = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>Gets the time left until a <see cref="System.Diagnostics.Stopwatch"/> timestamp, never negative.</summary>
    public static TimeSpan Remaining(long deadline)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        return now >= deadline ? TimeSpan.Zero : System.Diagnostics.Stopwatch.GetElapsedTime(now, deadline);
    }

    /// <summary>
    /// Sends <paramref name="request"/> to <paramref name="server"/> and returns its response, or null when none came before
    /// the deadline. Requests are resent after 250 ms, doubling up to 4 s; less than a millisecond left counts as none.
    /// </summary>
    public async ValueTask<byte[]?> ExchangeAsync(IPEndPoint server, ReadOnlyMemory<byte> request, long deadline, CancellationToken cancellationToken)
    {
        string key = Key(server, request.Span.Slice(8, StunMessage.TransactionIdLength));
        var response = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(key, response))
        {
            throw new InvalidOperationException("A STUN transaction with this id is already running.");
        }

        try
        {
            TimeSpan retransmission = InitialRetransmission;
            while (true)
            {
                TimeSpan remaining = Remaining(deadline);
                if (remaining < MinWait)
                {
                    return null;
                }

                try
                {
                    _ = await socket.SendToAsync(request, SocketFlags.None, server, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // An unreachable server is retried until the deadline, like a lost request.
                }

                try
                {
                    return await response.Task.WaitAsync(retransmission < remaining ? retransmission : remaining, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }

                retransmission = retransmission < MaxRetransmission / 2 ? retransmission * 2 : MaxRetransmission;
            }
        }
        finally
        {
            pending.TryRemove(key, out _);
        }
    }

    /// <summary>Stops the receive loop, so the socket is free for the ICE agent.</summary>
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await receiving.ConfigureAwait(false);
        stop.Dispose();
    }

    private static string Key(IPEndPoint source, ReadOnlySpan<byte> transactionId)
    {
        IPAddress address = source.Address.IsIPv4MappedToIPv6 ? source.Address.MapToIPv4() : source.Address;
        return address + "|" + source.Port.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToHexString(transactionId);
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[1500];
        EndPoint any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP port-unreachable from an earlier send surfaces as a reset on some platforms.
                continue;
            }

            if (received.ReceivedBytes >= StunMessage.HeaderLength &&
                received.RemoteEndPoint is IPEndPoint source &&
                pending.TryRemove(Key(source, buffer.AsSpan(8, StunMessage.TransactionIdLength)), out TaskCompletionSource<byte[]>? waiter))
            {
                waiter.TrySetResult(buffer.AsSpan(0, received.ReceivedBytes).ToArray());
            }
        }
    }
}

internal sealed class WebRtcAsyncEventQueue<T>
    where T : struct
{
    private readonly Queue<T> events = new();
    private readonly Queue<AsyncEventWaiter> waiters = new();
    private readonly object gate = new();
    private bool completed;

    public void Enqueue(T value)
    {
        AsyncEventWaiter? waiter = null;
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            while (waiters.Count != 0)
            {
                waiter = waiters.Dequeue();
                if (waiter.TrySetResult(value))
                {
                    break;
                }

                waiter.Dispose();
                waiter = null;
            }

            if (waiter is null)
            {
                events.Enqueue(value);
                return;
            }
        }

        waiter.Dispose();
    }

    public bool TryRead(out T value)
    {
        lock (gate)
        {
            if (events.Count == 0)
            {
                value = default;
                return false;
            }

            value = events.Dequeue();
            return true;
        }
    }

    public ValueTask<T?> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (events.Count != 0)
            {
                return new ValueTask<T?>((T?)events.Dequeue());
            }

            if (completed)
            {
                return new ValueTask<T?>((T?)null);
            }

            var waiter = new AsyncEventWaiter(cancellationToken);
            waiters.Enqueue(waiter);
            return new ValueTask<T?>(waiter.Task);
        }
    }

    public void Complete()
    {
        Queue<AsyncEventWaiter> drained;
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            drained = new Queue<AsyncEventWaiter>(waiters);
            waiters.Clear();
        }

        while (drained.Count != 0)
        {
            AsyncEventWaiter waiter = drained.Dequeue();
            _ = waiter.TrySetResult(null);
            waiter.Dispose();
        }
    }

    private sealed class AsyncEventWaiter : IDisposable
    {
        private readonly CancellationTokenRegistration cancellationRegistration;

        public AsyncEventWaiter(CancellationToken cancellationToken)
        {
            Source = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.CanBeCanceled)
            {
                cancellationRegistration = cancellationToken.Register(
                    static state => ((AsyncEventWaiter)state!).Source.TrySetCanceled(),
                    this);
            }
        }

        public Task<T?> Task => Source.Task;

        private TaskCompletionSource<T?> Source { get; }

        public bool TrySetResult(T? value) => Source.TrySetResult(value);

        public void Dispose() => cancellationRegistration.Dispose();
    }
}

/// <summary>
/// Log events of ICE candidate gathering: ids 5150-5199, in the WebRTC range 5000-5199. Servers appear as scheme, host, and
/// port, and candidates as addresses; TURN usernames and credentials are never written.
/// </summary>
internal static partial class IceGatheringLog
{
    /// <summary>The category of candidate gathering.</summary>
    public const string Category = "HPD.Media.WebRTC.FullIceDatagramPathFactory";

    [LoggerMessage(EventId = 5150, EventName = "IceServerUnresolved", Level = LogLevel.Warning,
        Message = "The ICE server {Server} could not be resolved; no candidate comes from it.")]
    public static partial void ServerUnresolved(ILogger logger, string server);

    [LoggerMessage(EventId = 5151, EventName = "IceServerWrongFamily", Level = LogLevel.Warning,
        Message = "The ICE server {Server} has no {AddressFamily} address, the family of the ICE socket; it is skipped.")]
    public static partial void ServerWrongFamily(ILogger logger, string server, AddressFamily addressFamily);

    [LoggerMessage(EventId = 5152, EventName = "IceServerReflexiveGathered", Level = LogLevel.Debug,
        Message = "The STUN server {Server} mapped the ICE socket to {MappedEndPoint}.")]
    public static partial void ServerReflexiveGathered(ILogger logger, string server, IPEndPoint? mappedEndPoint);

    [LoggerMessage(EventId = 5153, EventName = "IceTurnAllocated", Level = LogLevel.Debug,
        Message = "The TURN server {Server} allocated the relay {RelayEndPoint}.")]
    public static partial void TurnAllocated(ILogger logger, string server, IPEndPoint? relayEndPoint);

    [LoggerMessage(EventId = 5154, EventName = "IceServerRefused", Level = LogLevel.Warning,
        Message = "The ICE server {Server} answered with an error; for a TURN server, check its credentials.")]
    public static partial void ServerRefused(ILogger logger, string server);

    [LoggerMessage(EventId = 5155, EventName = "IceServersUnanswered", Level = LogLevel.Warning,
        Message = "Candidate gathering ended after {ElapsedMilliseconds:F0} ms without an answer from {Servers}; it goes on with {GatheredCount} server candidates besides its host candidates.")]
    public static partial void ServersUnanswered(ILogger logger, string servers, double elapsedMilliseconds, int gatheredCount);

    [LoggerMessage(EventId = 5157, EventName = "IceServerFailed", Level = LogLevel.Warning,
        Message = "Querying the ICE server {Server} failed; gathering goes on without it.")]
    public static partial void ServerFailed(ILogger logger, string server, Exception exception);

    [LoggerMessage(EventId = 5156, EventName = "IceTurnServerWithoutCredentials", Level = LogLevel.Warning,
        Message = "The TURN server {Server} has no username or credential; it is skipped.")]
    public static partial void TurnServerWithoutCredentials(ILogger logger, string server);
}
