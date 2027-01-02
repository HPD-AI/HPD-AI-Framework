#nullable enable

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using HPD.Calls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls.WebRTC;

/// <summary>An offer posted by a client: <c>{"sdp", "type", "pc_id"}</c>, as pipecat's SmallWebRTC sends it, and <c>sections</c>.</summary>
public sealed class WebRtcOfferRequest
{
    /// <summary>Gets the offer SDP.</summary>
    [JsonPropertyName("sdp")]
    public required string Sdp { get; init; }

    /// <summary>
    /// Gets what the offer's sections are, by mid, or null to name none (<see cref="WebRtcCallDescription"/>): a page that
    /// shares a screen or its sound names them.
    /// </summary>
    [JsonPropertyName("sections")]
    public IReadOnlyDictionary<string, WebRtcSectionKind>? Sections { get; init; }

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

    /// <summary>Gets what the answer's sections are, by mid.</summary>
    [JsonPropertyName("sections")]
    public required IReadOnlyDictionary<string, WebRtcSectionKind> Sections { get; init; }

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
public sealed partial class WebRtcCallJsonContext : JsonSerializerContext;

/// <summary>
/// Turns HTTP signaling into WebRTC calls run by a <see cref="CallHost"/>: a new <c>pc_id</c>
/// answers a new call, a known one renegotiates it (an ICE restart included), and candidates trickle
/// in by id; a hang-up ends a call by id. The offer and candidate JSON matches pipecat's SmallWebRTC,
/// so its clients work unchanged; <c>sections</c> is added for what they do not send, a shared screen. Map it into any web framework, passing the caller the web framework
/// authenticated:
/// <code>
/// app.MapPost("/offer", (WebRtcOfferRequest r, HttpContext c) =>
///     webrtc.HandleOfferAsync(r, new CallParty { UserId = c.User.Identity?.Name }, c.RequestAborted));
/// app.MapPatch("/offer", (WebRtcCandidateRequest r) => webrtc.HandleCandidatesAsync(r));
/// app.MapDelete("/offer", (WebRtcHangUpRequest r) => webrtc.HandleHangUpAsync(r));
/// </code>
/// </summary>
/// <remarks>
/// <para>
/// The host runs its handler for each new call and ends the call when the handler returns. Errors
/// surface as <see cref="CallException"/>; map <see cref="CallFailure.UnknownCall"/> to 404
/// and the rest to 400 or 409 as suits. Several endpoints, for example with different options, can
/// share one host.
/// </para>
/// <para>
/// <b>Identity.</b> WebRTC signaling carries no identity, so the application supplies the caller with each offer
/// (<see cref="HandleOfferAsync(WebRtcOfferRequest, CallParty?, CancellationToken)"/>), typically the authenticated user of the request as <see cref="CallParty.UserId"/>.
/// It becomes the call's <see cref="Call.From"/>. <see cref="Call.To"/> is null: a browser calls the
/// application itself, not an addressable party. A <c>pc_id</c> is the only key to a running call, so an application
/// that binds calls to users authorizes the signaling routes.
/// </para>
/// <para>
/// <b>Lifetime.</b> <see cref="DisposeAsync"/> stops the endpoint: offers still being answered are cancelled, every call
/// this endpoint admitted ends with <see cref="CallEnd.HostStopped"/>, and later offers are refused. Calls other
/// front ends admitted into the same host keep running, and the host keeps running.
/// </para>
/// </remarks>
public sealed class WebRtcCallEndpoint : IAsyncDisposable
{
    private readonly CallHost host;
    private readonly CallGroup group;
    private readonly WebRtcCallOptions options;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, byte> admitted = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private int pendingOffers;
    private TaskCompletionSource? offersDrained;
    private Task? disposal;

    /// <summary>Initializes an endpoint that admits calls with <paramref name="options"/> into <paramref name="host"/>.</summary>
    /// <remarks>The endpoint logs through <see cref="WebRtcCallOptions.LoggerFactory"/> (category <c>HPD.Calls.WebRTC.WebRtcCallEndpoint</c>).</remarks>
    public WebRtcCallEndpoint(CallHost host, WebRtcCallOptions options)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        group = host.CreateGroup();
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(WebRtcLog.EndpointCategory);
    }

    /// <summary>
    /// Answers a new call or renegotiates an existing one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new call's <see cref="Call.From"/> is <paramref name="caller"/> and its <see cref="Call.To"/> is null.
    /// A renegotiation keeps the running call and its identity. A restart (<see cref="WebRtcOfferRequest.RestartPc"/>)
    /// ends the running call and admits a new one under the same id: it keeps the old call's caller unless
    /// <paramref name="caller"/> names one, which replaces it.
    /// </para>
    /// </remarks>
    /// <param name="request">The offer.</param>
    /// <param name="caller">
    /// The caller, as the application identified it from the signaling request (for example the authenticated user as
    /// <see cref="CallParty.UserId"/>), or null when it does not know one.
    /// </param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <returns>The answer, with the call's id.</returns>
    /// <exception cref="CallException">
    /// The offer was rejected, named an unknown call (<see cref="CallFailure.UnknownCall"/>), or the host is full
    /// (<see cref="CallFailure.Busy"/>); or the endpoint or its host is stopped (<see cref="CallFailure.InvalidState"/>).
    /// </exception>
    public Task<WebRtcOfferResponse> HandleOfferAsync(WebRtcOfferRequest request, CallParty? caller = null, CancellationToken cancellationToken = default) =>
        HandleAsync(request, caller, handler: null, cancellationToken);

    /// <summary>
    /// Answers a new call that <paramref name="handler"/> runs instead of the host's handler, or renegotiates an existing
    /// call; see <see cref="HandleOfferAsync(WebRtcOfferRequest, CallParty?, CancellationToken)"/>. Use it when the
    /// signaling request says how its call is handled, such as which conversation it joins.
    /// </summary>
    /// <remarks>
    /// A renegotiation keeps the running call and its handler. A restart ends the running call and admits a new one that
    /// <paramref name="handler"/> runs.
    /// </remarks>
    /// <param name="request">The offer.</param>
    /// <param name="caller">The caller, as for the other overload, or null.</param>
    /// <param name="handler">Handles the new call; started when the host would start its own handler.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <returns>The answer, with the call's id.</returns>
    /// <exception cref="CallException">As for the other overload.</exception>
    public Task<WebRtcOfferResponse> HandleOfferAsync(WebRtcOfferRequest request, CallParty? caller, CallHandler handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return HandleAsync(request, caller, handler, cancellationToken);
    }

    private async Task<WebRtcOfferResponse> HandleAsync(WebRtcOfferRequest request, CallParty? caller, CallHandler? handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The contract makes `type` optional: a missing or empty type is an offer.
        if (!string.IsNullOrEmpty(request.Type) && !string.Equals(request.Type, "offer", StringComparison.OrdinalIgnoreCase))
        {
            throw new CallException(CallFailure.OfferRejected, $"Expected an offer, got '{request.Type}'.");
        }

        lock (gate)
        {
            if (disposal is not null)
            {
                WebRtcLog.OfferAfterStop(logger);
                throw Stopped();
            }

            pendingOffers++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
            return await AnswerAsync(request, caller, handler, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            WebRtcLog.OfferAfterStop(logger);
            throw Stopped();
        }
        catch (ObjectDisposedException) when (host.IsDisposed)
        {
            WebRtcLog.OfferAfterStop(logger);
            throw new CallException(CallFailure.InvalidState, "The call host is stopped; it admits no more calls.");
        }
        catch (CallException exception)
        {
            WebRtcLog.OfferRefused(logger, request.PcId ?? "(new)", exception.Reason, exception);
            throw;
        }
        finally
        {
            TaskCompletionSource? drained = null;
            lock (gate)
            {
                if (--pendingOffers == 0)
                {
                    drained = offersDrained;
                }
            }

            drained?.TrySetResult();
        }
    }

    /// <summary>Adds trickled candidates to a call.</summary>
    public async Task HandleCandidatesAsync(WebRtcCandidateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryGetCall(request.PcId, out WebRtcCall? call))
        {
            throw new CallException(CallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        // A candidate this side cannot use (another transport, a line that does not parse, an unresolved mDNS name) is
        // ignored by the connection and logged there (RFC 8839 section 5.1); the rest of the batch still applies.
        foreach (WebRtcCandidate candidate in request.Candidates)
        {
            await call.AddRemoteCandidateAsync(candidate.Candidate, candidate.SdpMid, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a call the client hung up: the call ends with <see cref="CallEnd.RemoteHungUp"/>, and
    /// the returned task completes once the host has removed it.
    /// </summary>
    /// <exception cref="CallException">The request names no call (<see cref="CallFailure.InvalidRequest"/>), or this endpoint runs no call with the id (<see cref="CallFailure.UnknownCall"/>).</exception>
    public async Task HandleHangUpAsync(WebRtcHangUpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(request.PcId))
        {
            throw new CallException(CallFailure.InvalidRequest, "A hang-up names its call in pc_id.");
        }

        if (!TryGetCall(request.PcId, out _))
        {
            throw new CallException(CallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        WebRtcLog.HangUpReceived(logger, request.PcId);
        await host.EndAsync(request.PcId, CallEnd.RemoteHungUp).ConfigureAwait(false);
        admitted.TryRemove(request.PcId, out _);
    }

    /// <summary>
    /// Stops the endpoint: later offers are refused with <see cref="CallFailure.InvalidState"/>, offers still being
    /// answered are cancelled, and every call this endpoint admitted ends with <see cref="CallEnd.HostStopped"/>.
    /// The returned task completes once those calls have ended. Calls other front ends admitted keep running, and the host
    /// keeps running. Safe to call more than once and concurrently with offers.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposal ??= StopAsync();
            return new ValueTask(disposal);
        }
    }

    private async Task StopAsync()
    {
        // Runs once, started under the lock: from here no offer starts, and each offer in flight either finishes before
        // the drain completes or ends its own call when it sees the endpoint stopped.
        Task? drained = null;
        if (pendingOffers > 0)
        {
            offersDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = offersDrained.Task;
        }

        await Task.Yield();
        await stopping.CancelAsync().ConfigureAwait(false);
        if (drained is not null)
        {
            await drained.ConfigureAwait(false);
        }

        int running = group.ActiveCalls;
        admitted.Clear();
        await group.EndAsync(CallEnd.HostStopped).ConfigureAwait(false);
        WebRtcLog.EndpointStopped(logger, running);
    }

    private async Task<WebRtcOfferResponse> AnswerAsync(WebRtcOfferRequest request, CallParty? caller, CallHandler? handler, CancellationToken cancellationToken)
    {
        var offer = new WebRtcCallDescription
        {
            Sdp = request.Sdp,
            Sections = request.Sections ?? ReadOnlyDictionary<string, WebRtcSectionKind>.Empty
        };
        if (request.PcId is { } id && TryGetCall(id, out WebRtcCall? existing))
        {
            if (request.RestartPc != true)
            {
                WebRtcCallDescription answer = await existing.RenegotiateAsync(offer, cancellationToken).ConfigureAwait(false);
                WebRtcLog.OfferRenegotiated(logger, id);
                return new WebRtcOfferResponse { Sdp = answer.Sdp, Sections = answer.Sections, PcId = id };
            }

            // Before the running call ends for it: a refused offer changes nothing.
            WebRtcCall.CheckNewCallNames(offer);

            // The restarted call keeps its caller unless this request identifies one.
            caller ??= existing.From;
            WebRtcLog.CallRestarted(logger, id);
            await host.EndAsync(id, CallEnd.RemoteHungUp).ConfigureAwait(false);
            admitted.TryRemove(id, out _);
        }
        else if (request.PcId is not null && request.RestartPc != true)
        {
            throw new CallException(CallFailure.UnknownCall, $"No call '{request.PcId}'.");
        }

        string pcId = request.PcId ?? WebRtcCall.NewId();
        WebRtcCall call = await group.AdmitAsync(
            pcId,
            WebRtcCall.RouteName,
            ct => WebRtcCall.AnswerAsync(offer, options, pcId, from: caller, to: null, ct),
            handler,
            cancellationToken).ConfigureAwait(false);

        bool stopped;
        lock (gate)
        {
            stopped = disposal is not null;
            if (!stopped)
            {
                Track(pcId);
            }
        }

        if (stopped)
        {
            // The endpoint stopped while the call was being set up: end it here, since the stop no longer sees it.
            WebRtcLog.CallAdmittedAfterStop(logger, pcId);
            await host.EndAsync(pcId, CallEnd.HostStopped).ConfigureAwait(false);
            throw Stopped();
        }

        WebRtcLog.OfferAnswered(logger, pcId);
        if (caller is not null)
        {
            WebRtcLog.CallerIdentified(logger, pcId, caller);
        }

        return new WebRtcOfferResponse { Sdp = call.LocalDescription.Sdp, Sections = call.LocalDescription.Sections, PcId = pcId };
    }

    private static CallException Stopped() =>
        new(CallFailure.InvalidState, "The WebRTC endpoint is stopped; it admits no more calls.");

    private bool TryGetCall(string id, [NotNullWhen(true)] out WebRtcCall? call)
    {
        // Only calls this endpoint admitted: another front end's call is not a WebRTC peer here.
        if (admitted.ContainsKey(id) && host.TryGetCall(id, out Call? found) && found is WebRtcCall webrtc)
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
