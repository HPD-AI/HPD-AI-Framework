#nullable enable

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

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

/// <summary>Source-generated JSON for the endpoint types, for trimmed and Native AOT hosts.</summary>
[JsonSerializable(typeof(WebRtcOfferRequest))]
[JsonSerializable(typeof(WebRtcOfferResponse))]
[JsonSerializable(typeof(WebRtcCandidateRequest))]
public sealed partial class WebRtcAudioCallJsonContext : JsonSerializerContext;

/// <summary>Configures <see cref="WebRtcAudioCallEndpoint"/>.</summary>
public sealed class WebRtcAudioCallEndpointOptions
{
    /// <summary>Gets a value indicating whether only one call may run at a time; a second new call is refused.</summary>
    public bool SingleCall { get; init; }
}

/// <summary>
/// Turns HTTP signaling into calls: a new <c>pc_id</c> answers a new call, a known one renegotiates
/// it (an ICE restart included), and candidates trickle in by id. The JSON shape matches pipecat's
/// SmallWebRTC, so its clients work unchanged. Map it into any web framework:
/// <code>
/// app.MapPost("/offer", (WebRtcOfferRequest r) => calls.HandleOfferAsync(r));
/// app.MapPatch("/offer", (WebRtcCandidateRequest r) => calls.HandleCandidatesAsync(r));
/// </code>
/// </summary>
/// <remarks>
/// <c>onCall</c> runs for each new call; when it returns, the call ends. A call that fails or closes
/// is removed. Errors surface as <see cref="WebRtcAudioCallException"/>; map
/// <see cref="WebRtcAudioCallFailure.UnknownCall"/> to 404 and the rest to 400 or 409 as suits.
/// </remarks>
public sealed class WebRtcAudioCallEndpoint : IAsyncDisposable
{
    private readonly WebRtcAudioCallOptions options;
    private readonly Func<WebRtcAudioCall, Task> onCall;
    private readonly WebRtcAudioCallEndpointOptions endpointOptions;
    private readonly ConcurrentDictionary<string, WebRtcAudioCall> calls = new();
    private readonly ConcurrentDictionary<string, Task> running = new();
    private readonly SemaphoreSlim admission = new(1, 1);

    public WebRtcAudioCallEndpoint(
        WebRtcAudioCallOptions options,
        Func<WebRtcAudioCall, Task> onCall,
        WebRtcAudioCallEndpointOptions? endpointOptions = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.onCall = onCall ?? throw new ArgumentNullException(nameof(onCall));
        this.endpointOptions = endpointOptions ?? new WebRtcAudioCallEndpointOptions();
    }

    /// <summary>Gets the number of calls in progress.</summary>
    public int ActiveCalls => calls.Count;

    /// <summary>Answers a new call or renegotiates an existing one.</summary>
    public async Task<WebRtcOfferResponse> HandleOfferAsync(WebRtcOfferRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The contract makes `type` optional: a missing or empty type is an offer.
        if (!string.IsNullOrEmpty(request.Type) && !string.Equals(request.Type, "offer", StringComparison.OrdinalIgnoreCase))
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.OfferRejected, $"Expected an offer, got '{request.Type}'.");
        }

        if (request.PcId is { } id && calls.TryGetValue(id, out WebRtcAudioCall? existing))
        {
            if (request.RestartPc != true)
            {
                string answer = await existing.RenegotiateAsync(request.Sdp, cancellationToken).ConfigureAwait(false);
                return new WebRtcOfferResponse { Sdp = answer, PcId = id };
            }

            await EndAsync(id).ConfigureAwait(false);
        }
        else if (request.PcId is not null && request.RestartPc != true)
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        await admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (endpointOptions.SingleCall && !calls.IsEmpty)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.Busy, "A call is already in progress.");
            }

            WebRtcAudioCall call = await WebRtcAudioCall.AnswerAsync(request.Sdp, options, cancellationToken).ConfigureAwait(false);
            string pcId = request.PcId ?? "pc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            calls[pcId] = call;
            running[pcId] = RunAsync(pcId, call);
            return new WebRtcOfferResponse { Sdp = call.LocalDescription, PcId = pcId };
        }
        finally
        {
            admission.Release();
        }
    }

    /// <summary>Adds trickled candidates to a call.</summary>
    public async Task HandleCandidatesAsync(WebRtcCandidateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!calls.TryGetValue(request.PcId, out WebRtcAudioCall? call))
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.UnknownCall, $"No call '{request.PcId}'.");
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

    /// <summary>Ends every call.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (string id in calls.Keys)
        {
            await EndAsync(id).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(string pcId, WebRtcAudioCall call)
    {
        Task handler = Task.Run(() => onCall(call));
        Task ended = WatchForEndAsync(call);
        try
        {
            await Task.WhenAny(handler, ended).ConfigureAwait(false);
        }
        finally
        {
            if (calls.TryGetValue(pcId, out WebRtcAudioCall? stored) && ReferenceEquals(stored, call))
            {
                calls.TryRemove(pcId, out _);
            }

            await call.DisposeAsync().ConfigureAwait(false);

            // The handler sees its call close and should return; the endpoint does not wait on it,
            // so a handler that never returns cannot hold up ending calls or disposing the endpoint.
            _ = handler.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
    }

    private static async Task WatchForEndAsync(WebRtcAudioCall call)
    {
        await foreach (WebRtcAudioCallState state in call.ReadStateChangesAsync().ConfigureAwait(false))
        {
            if (state is WebRtcAudioCallState.Failed or WebRtcAudioCallState.Closed)
            {
                return;
            }
        }
    }

    private async Task EndAsync(string pcId)
    {
        if (calls.TryRemove(pcId, out WebRtcAudioCall? call))
        {
            await call.DisposeAsync().ConfigureAwait(false);
        }

        if (running.TryRemove(pcId, out Task? task))
        {
            await task.ConfigureAwait(false);
        }
    }
}
