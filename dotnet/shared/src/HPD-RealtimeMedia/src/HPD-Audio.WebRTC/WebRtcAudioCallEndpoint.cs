#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using HPD.Audio.Calls;

namespace HPD.Audio.WebRTC;

/// <summary>An offer posted by a client: <c>{"sdp", "type", "pc_id"}</c>, as pipecat's SmallWebRTC sends it.</summary>
public sealed class WebRtcOfferRequest
{
    /// <summary>Gets the offer SDP.</summary>
    [JsonPropertyName("sdp")]
    public required string Sdp { get; init; }

    /// <summary>Gets the description type; <c>offer</c>.</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = "offer";

    /// <summary>Gets the call this offer renegotiates, or null for a new call.</summary>
    [JsonPropertyName("pc_id")]
    public string? PcId { get; init; }

    /// <summary>Gets a value indicating whether to replace the call with a new one under the same id.</summary>
    [JsonPropertyName("restart_pc")]
    public bool? RestartPc { get; init; }
}

/// <summary>The answer returned to the client.</summary>
public sealed class WebRtcOfferResponse
{
    /// <summary>Gets the answer SDP.</summary>
    [JsonPropertyName("sdp")]
    public required string Sdp { get; init; }

    /// <summary>Gets the description type; <c>answer</c>.</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = "answer";

    /// <summary>Gets the call id to send with later offers and candidates.</summary>
    [JsonPropertyName("pc_id")]
    public required string PcId { get; init; }
}

/// <summary>Trickled candidates for a call: <c>{"pc_id", "candidates": [...]}</c>.</summary>
public sealed class WebRtcCandidateRequest
{
    /// <summary>Gets the call id.</summary>
    [JsonPropertyName("pc_id")]
    public required string PcId { get; init; }

    /// <summary>Gets the candidates.</summary>
    [JsonPropertyName("candidates")]
    public required IReadOnlyList<WebRtcCandidate> Candidates { get; init; }
}

/// <summary>One trickled candidate, as <c>RTCIceCandidate.toJSON()</c> gives it in snake case.</summary>
public sealed class WebRtcCandidate
{
    /// <summary>Gets the <c>candidate:</c> line; empty marks the end of candidates.</summary>
    [JsonPropertyName("candidate")]
    public required string Candidate { get; init; }

    /// <summary>Gets the media id.</summary>
    [JsonPropertyName("sdp_mid")]
    public string? SdpMid { get; init; }

    /// <summary>Gets the m-line index.</summary>
    [JsonPropertyName("sdp_mline_index")]
    public int? SdpMLineIndex { get; init; }
}

/// <summary>A hang-up sent by a client that ends its call: <c>{"pc_id"}</c>.</summary>
public sealed class WebRtcHangUpRequest
{
    /// <summary>Gets the id of the call to end.</summary>
    [JsonPropertyName("pc_id")]
    public required string PcId { get; init; }
}

/// <summary>Source-generated JSON for the endpoint types, for trimmed and Native AOT hosts.</summary>
[JsonSerializable(typeof(WebRtcOfferRequest))]
[JsonSerializable(typeof(WebRtcOfferResponse))]
[JsonSerializable(typeof(WebRtcCandidateRequest))]
[JsonSerializable(typeof(WebRtcHangUpRequest))]
public sealed partial class WebRtcAudioCallJsonContext : JsonSerializerContext;

/// <summary>
/// Turns HTTP signaling into WebRTC calls run by an <see cref="AudioCallHost"/>: a new <c>pc_id</c>
/// answers a new call, a known one renegotiates it (an ICE restart included), and candidates trickle
/// in by id; a hang-up ends a call by id. The offer and candidate JSON matches pipecat's SmallWebRTC,
/// so its clients work unchanged. Map it into any web framework:
/// <code>
/// app.MapPost("/offer", (WebRtcOfferRequest r) => webrtc.HandleOfferAsync(r));
/// app.MapPatch("/offer", (WebRtcCandidateRequest r) => webrtc.HandleCandidatesAsync(r));
/// app.MapDelete("/offer", (WebRtcHangUpRequest r) => webrtc.HandleHangUpAsync(r));
/// </code>
/// </summary>
/// <remarks>
/// The host runs its handler for each new call and ends the call when the handler returns. Errors
/// surface as <see cref="AudioCallException"/>; map <see cref="AudioCallFailure.UnknownCall"/> to 404
/// and the rest to 400 or 409 as suits. Several endpoints, for example with different options, can
/// share one host.
/// </remarks>
public sealed class WebRtcAudioCallEndpoint : IAsyncDisposable
{
    private readonly AudioCallHost host;
    private readonly WebRtcAudioCallOptions options;
    private readonly ConcurrentDictionary<string, byte> admitted = new(StringComparer.Ordinal);

    /// <summary>Initializes an endpoint that admits calls with <paramref name="options"/> into <paramref name="host"/>.</summary>
    public WebRtcAudioCallEndpoint(AudioCallHost host, WebRtcAudioCallOptions options)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Answers a new call or renegotiates an existing one.</summary>
    public async Task<WebRtcOfferResponse> HandleOfferAsync(WebRtcOfferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The contract makes `type` optional: a missing or empty type is an offer.
        if (!string.IsNullOrEmpty(request.Type) && !string.Equals(request.Type, "offer", StringComparison.OrdinalIgnoreCase))
        {
            throw new AudioCallException(AudioCallFailure.OfferRejected, $"Expected an offer, got '{request.Type}'.");
        }

        if (request.PcId is { } id && TryGetCall(id, out WebRtcAudioCall? existing))
        {
            if (request.RestartPc != true)
            {
                string answer = await existing.RenegotiateAsync(request.Sdp, cancellationToken).ConfigureAwait(false);
                return new WebRtcOfferResponse { Sdp = answer, PcId = id };
            }

            await host.EndAsync(id, AudioCallEnd.RemoteHungUp).ConfigureAwait(false);
        }
        else if (request.PcId is not null && request.RestartPc != true)
        {
            throw new AudioCallException(AudioCallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        string pcId = request.PcId ?? WebRtcAudioCall.NewId();
        WebRtcAudioCall call = await host.AdmitAsync(
            pcId,
            ct => WebRtcAudioCall.AnswerAsync(request.Sdp, options, pcId, ct),
            cancellationToken).ConfigureAwait(false);
        Track(pcId);
        return new WebRtcOfferResponse { Sdp = call.LocalDescription, PcId = pcId };
    }

    /// <summary>Adds trickled candidates to a call.</summary>
    public async Task HandleCandidatesAsync(WebRtcCandidateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryGetCall(request.PcId, out WebRtcAudioCall? call))
        {
            throw new AudioCallException(AudioCallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        foreach (WebRtcCandidate candidate in request.Candidates)
        {
            try
            {
                await call.AddRemoteCandidateAsync(candidate.Candidate, candidate.SdpMid, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                // A candidate this side cannot use, such as an unresolved mDNS name, is ignored
                // (RFC 8445 section 5.1.3); the rest of the batch still applies.
            }
        }
    }

    /// <summary>
    /// Ends a call the client hung up: the call ends with <see cref="AudioCallEnd.RemoteHungUp"/>, and
    /// the returned task completes once the host has removed it.
    /// </summary>
    /// <exception cref="AudioCallException">The request names no call (<see cref="AudioCallFailure.InvalidRequest"/>), or this endpoint runs no call with the id (<see cref="AudioCallFailure.UnknownCall"/>).</exception>
    public async Task HandleHangUpAsync(WebRtcHangUpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(request.PcId))
        {
            throw new AudioCallException(AudioCallFailure.InvalidRequest, "A hang-up names its call in pc_id.");
        }

        if (!TryGetCall(request.PcId, out _))
        {
            throw new AudioCallException(AudioCallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        await host.EndAsync(request.PcId, AudioCallEnd.RemoteHungUp).ConfigureAwait(false);
        admitted.TryRemove(request.PcId, out _);
    }

    /// <summary>Ends every call this endpoint admitted; the host keeps running.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (string id in admitted.Keys)
        {
            await host.EndAsync(id, AudioCallEnd.HostStopped).ConfigureAwait(false);
        }

        admitted.Clear();
    }

    private bool TryGetCall(string id, [NotNullWhen(true)] out WebRtcAudioCall? call)
    {
        // Only calls this endpoint admitted: another front end's call is not a WebRTC peer here.
        if (admitted.ContainsKey(id) && host.TryGetCall(id, out AudioCall? found) && found is WebRtcAudioCall webrtc)
        {
            call = webrtc;
            return true;
        }

        call = null;
        return false;
    }

    private void Track(string id)
    {
        admitted[id] = 0;

        // Forget ids whose calls have ended, so the set stays as small as the running calls.
        foreach (string known in admitted.Keys)
        {
            if (!host.TryGetCall(known, out _))
            {
                admitted.TryRemove(known, out _);
            }
        }
    }
}
