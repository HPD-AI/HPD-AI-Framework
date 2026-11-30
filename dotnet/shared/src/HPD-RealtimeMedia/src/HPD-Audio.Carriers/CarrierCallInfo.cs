#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Codecs;

namespace HPD.Audio.Carriers;

/// <summary>
/// What a carrier says about a call when its media stream starts: the ids, the parties, and the
/// audio format of the stream.
/// </summary>
public sealed class CarrierCallInfo
{
    /// <summary>Gets the carrier's name, such as <c>twilio</c>.</summary>
    public required string Carrier { get; init; }

    /// <summary>Gets the carrier's id for the call; it is also the <see cref="Calls.AudioCall.Id"/>.</summary>
    public required string CallId { get; init; }

    /// <summary>
    /// Gets the carrier's id for the media stream, or null for a call this side dialed whose stream has not started yet
    /// (<see cref="CarrierAudioCall.Info"/> changes to the stream's info when it starts).
    /// </summary>
    public string? StreamId { get; init; }

    /// <summary>Gets the carrier account the call belongs to, or null when the carrier does not say.</summary>
    public string? AccountId { get; init; }

    /// <summary>Gets the caller's number, or null when unknown.</summary>
    public string? From { get; init; }

    /// <summary>Gets the called number, or null when unknown.</summary>
    public string? To { get; init; }

    /// <summary>
    /// Gets who placed the call: <see cref="AudioCallDirection.Inbound"/> when a caller dialed one of the carrier's
    /// numbers, <see cref="AudioCallDirection.Outbound"/> when this side dialed out through the carrier. It is also the
    /// call's <see cref="AudioCall.Direction"/>.
    /// </summary>
    public AudioCallDirection Direction { get; init; }

    /// <summary>Gets the parameters the answer attached to the stream, without the ones this package adds for itself.</summary>
    public IReadOnlyDictionary<string, string> CustomParameters { get; init; } = EmptyParameters;

    /// <summary>Gets the stream's audio format: G.711 PCMU or PCMA, mono, at the carrier's rate (8000 for the public telephone network).</summary>
    public required EncodedAudioFormat MediaFormat { get; init; }

    internal static IReadOnlyDictionary<string, string> EmptyParameters { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
