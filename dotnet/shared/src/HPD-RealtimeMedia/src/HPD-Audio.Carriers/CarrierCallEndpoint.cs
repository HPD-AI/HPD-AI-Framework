#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using HPD.Audio.Calls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Carriers;

/// <summary>Configures a <see cref="CarrierCallEndpoint"/>.</summary>
public sealed class CarrierCallEndpointOptions
{
    /// <summary>Gets the carriers served; each name once.</summary>
    public required IReadOnlyList<Carrier> Carriers { get; init; }

    /// <summary>
    /// Gets the public base URL carriers reach this server at, such as <c>https://example.ngrok.app</c>,
    /// or null to use the URL each request arrived with. Set it behind a TLS-terminating proxy or tunnel:
    /// webhook signatures cover the public URL byte for byte, and stream URLs are built from it. Dialing
    /// needs it, because the carrier is told where to post the answered call before any request arrives.
    /// </summary>
    public string? PublicBaseUrl { get; init; }

    /// <summary>
    /// Gets the path the endpoint's routes are mapped under, as carriers request it (including any path base), such as
    /// <c>/phone</c>: a carrier's webhook is <c>{Path}/{carrier}</c>. Dialing builds the webhook and callback URLs it gives
    /// the carrier from <see cref="PublicBaseUrl"/> and this path. The default is <c>/phone</c>.
    /// </summary>
    public string Path { get; init; } = "/phone";

    /// <summary>Gets the options for each admitted call.</summary>
    public CarrierAudioCallOptions Call { get; init; } = new();

    /// <summary>Gets how to answer each incoming call; null connects every call, passing the webhook's query fields as stream parameters.</summary>
    public Func<CarrierIncomingCall, CancellationToken, ValueTask<CarrierAnswer>>? Answer { get; init; }

    /// <summary>Gets how long a stream token is valid after the webhook answers.</summary>
    public TimeSpan TokenLifetime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the key stream tokens are signed with, at least 32 bytes, or empty for 32 random bytes per
    /// endpoint. Set the same key on every instance when webhooks and media sockets may reach different ones.
    /// </summary>
    public ReadOnlyMemory<byte> TokenKey { get; init; }

    /// <summary>Gets a callback told about every refused request or call, or null.</summary>
    public Action<CarrierRejection>? Rejected { get; init; }

    /// <summary>Gets the clock for token expiry and for the ringing timeout of dialed calls.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory for the endpoint's logger (category <c>HPD.Audio.Carriers.CarrierCallEndpoint</c>), or null for none.
    /// It is also the calls' logger factory when <see cref="CarrierAudioCallOptions.LoggerFactory"/> is null.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the factory the <c>HPD.RealtimeMedia</c> meter is created from, or null for the process-wide meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>
    /// Gets a value indicating whether the callers' and called numbers appear in Information logs. By default they appear
    /// only at Debug and below, so that production logs hold no personal data.
    /// </summary>
    public bool LogCallerIdentity { get; init; }

    /// <summary>
    /// Gets a value indicating whether the URLs the web framework passes are already the public URLs carriers requested,
    /// because the framework restores the forwarded scheme and host from trusted proxies. It only silences the
    /// <c>CarrierNoPublicBaseUrl</c> warning; requests are handled the same either way.
    /// </summary>
    public bool RequestUrlIsPublic { get; init; }
}

/// <summary>
/// A media socket <see cref="CarrierCallEndpoint.AuthorizeMediaSocket"/> accepted: the carrier and the
/// call its token is bound to. Pass it to <see cref="CarrierCallEndpoint.RunMediaSocketAsync"/> once
/// the socket is accepted.
/// </summary>
public sealed class CarrierMediaGrant
{
    internal CarrierMediaGrant(Carrier carrier, string callId, CarrierIncomingCall? announced)
    {
        Target = carrier;
        CallId = callId;
        Announced = announced;
    }

    /// <summary>Gets the carrier's name.</summary>
    public string Carrier => Target.Name;

    /// <summary>Gets the call the token is bound to.</summary>
    public string CallId { get; }

    internal Carrier Target { get; }

    internal CarrierIncomingCall? Announced { get; }
}

/// <summary>
/// Turns carrier webhooks and media sockets into <see cref="CarrierAudioCall"/>s run by an
/// <see cref="AudioCallHost"/>, independent of any web framework. Map it into one:
/// <code>
/// POST {pattern}/{carrier}              HandleWebhookAsync(carrier, request)
/// POST {pattern}/{carrier}/{path}       HandleExtraWebhookAsync(carrier, path, request), for each Carrier.ExtraWebhookPaths
/// GET  {pattern}/{carrier}/media/{token} AuthorizeMediaSocket, accept the WebSocket, RunMediaSocketAsync
/// </code>
/// where <c>{pattern}</c> is <see cref="CarrierCallEndpointOptions.Path"/>.
/// </summary>
/// <remarks>
/// <para>
/// A webhook from an unknown carrier gets 404, one that is not a valid form 400, and one with a bad
/// signature 403 with an empty body. A host at <see cref="AudioCallHost.MaxCalls"/> answers busy.
/// Otherwise <see cref="CarrierCallEndpointOptions.Answer"/> decides; a connected call gets a
/// single-use stream token bound to its call id, in the path of the stream URL
/// <c>wss://{public host}{webhook path}/media/{token}</c> (<c>ws</c> when the public URL is http).
/// </para>
/// <para>
/// A media socket is authorized before the upgrade: unknown carrier 404; bad token or upgrade
/// signature 403. Once accepted, the stream must start for the token's call and the carrier's
/// account, else the socket closes with 1008 and nothing is admitted. A stream for a call this side
/// dialed (<see cref="Carrier.DialCoreAsync"/>) is attached to that call; a second stream for the same
/// call closes with 1008. Any other stream is admitted as a new call; a full host closes it with
/// 1013 and ends the call through the carrier. The call runs until it ends.
/// </para>
/// <para>
/// Calls placed through a carrier wait here, in this process, until their stream starts: see
/// <see cref="Carrier.DialCoreAsync"/> for the ringing timeout and for deployments with several instances.
/// </para>
/// <para>
/// Logging (event ids 4000-4099, category <c>HPD.Audio.Carriers.CarrierCallEndpoint</c>) never includes auth tokens,
/// signatures, stream tokens, or the token key; numbers appear only at Debug unless
/// <see cref="CarrierCallEndpointOptions.LogCallerIdentity"/> is set. Every refused request is counted on
/// <c>hpd.carrier.webhooks.rejected</c> (tags <c>carrier</c> and <c>reason</c>), and every refused call on
/// <c>hpd.calls.refused</c>.
/// </para>
/// </remarks>
public sealed partial class CarrierCallEndpoint : IAsyncDisposable
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(5);
    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;

    private readonly AudioCallHost host;
    private readonly CarrierCallEndpointOptions options;
    private readonly CarrierAudioCallOptions callOptions;
    private readonly string basePath;
    private readonly ILogger logger;
    private readonly AudioCallMetrics callMetrics;
    private readonly Counter<long> webhooksRejected;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CarrierStreamToken.Nonce, Announcement> announced = new();
    private readonly ConcurrentDictionary<string, byte> admitted = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes an endpoint that admits calls into <paramref name="host"/>, binds each carrier to it, and logs the
    /// configuration warnings: <c>CarrierNoTokenKey</c> without <see cref="CarrierCallEndpointOptions.TokenKey"/>, and
    /// <c>CarrierNoPublicBaseUrl</c> without <see cref="CarrierCallEndpointOptions.PublicBaseUrl"/> (unless
    /// <see cref="CarrierCallEndpointOptions.RequestUrlIsPublic"/>).
    /// </summary>
    /// <exception cref="ArgumentException">No carrier, a repeated or invalid carrier name or extra path, a carrier another endpoint serves, a public base URL that is not absolute http or https, a path that does not start with <c>/</c> or has a query, or a token key shorter than 32 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public CarrierCallEndpoint(AudioCallHost host, CarrierCallEndpointOptions options)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Carriers, "options.Carriers");
        ArgumentNullException.ThrowIfNull(options.Call, "options.Call");
        ArgumentNullException.ThrowIfNull(options.TimeProvider, "options.TimeProvider");
        ArgumentNullException.ThrowIfNull(options.Path, "options.Path");
        if (options.Carriers.Count == 0)
        {
            throw new ArgumentException("At least one carrier is required.", nameof(options));
        }

        if (options.PublicBaseUrl is { } publicBase && !CarrierUrl.IsHttpBase(publicBase))
        {
            throw new ArgumentException("The public base URL must be an absolute http or https URL without a query.", nameof(options));
        }

        if (!options.Path.StartsWith('/') || options.Path.AsSpan().IndexOfAny('?', '#') >= 0 || options.Path.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("The path must start with '/' and have no query, fragment, or empty segment.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.TokenLifetime, TimeSpan.Zero, "options.TokenLifetime");
        if (!options.TokenKey.IsEmpty && options.TokenKey.Length < 32)
        {
            throw new ArgumentException("The token key must be at least 32 bytes.", nameof(options));
        }

        options.Call.Validate(8000);
        foreach (Carrier carrier in options.Carriers)
        {
            ArgumentNullException.ThrowIfNull(carrier, "options.Carriers");
            string name = carrier.Name;
            if (!IsSegment(name, allowUnderscore: false))
            {
                throw new ArgumentException($"The carrier name '{name}' must be lowercase letters, digits, and '-'.", nameof(options));
            }

            if (entries.ContainsKey(name))
            {
                throw new ArgumentException($"The carrier '{name}' is configured twice.", nameof(options));
            }

            if (carrier.Endpoint is not null)
            {
                throw new ArgumentException($"The carrier '{name}' is already served by another CarrierCallEndpoint; a carrier is served by one endpoint.", nameof(options));
            }

            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in carrier.ExtraWebhookPaths)
            {
                if (!IsSegment(path, allowUnderscore: true) || path == "media" || !paths.Add(path))
                {
                    throw new ArgumentException($"The carrier '{name}' declares an invalid, reserved, or repeated extra webhook path '{path}'.", nameof(options));
                }
            }

            entries[name] = new Entry(carrier, paths);
        }

        byte[] key = options.TokenKey.IsEmpty ? RandomNumberGenerator.GetBytes(32) : options.TokenKey.ToArray();
        foreach (Entry entry in entries.Values)
        {
            entry.Token = new CarrierStreamToken(key, entry.Carrier.Name, options.TimeProvider);
            entry.Carrier.Bind(this);
        }

        CryptographicOperations.ZeroMemory(key);
        basePath = options.Path.TrimEnd('/');
        callOptions = options.Call.LoggerFactory is null && options.LoggerFactory is not null
            ? options.Call with { LoggerFactory = options.LoggerFactory }
            : options.Call;
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger("HPD.Audio.Carriers.CarrierCallEndpoint");
        callMetrics = AudioCallMetrics.Get(options.MeterFactory);
        webhooksRejected = CarrierMetrics.Get(options.MeterFactory).WebhooksRejected;
        Carriers = options.Carriers;
        ReportConfiguration();
    }

    /// <summary>Gets the carriers served.</summary>
    public IReadOnlyList<Carrier> Carriers { get; }

    /// <summary>Gets <see cref="CarrierCallEndpointOptions.Path"/>, without a trailing <c>/</c>.</summary>
    public string Path => basePath;

    /// <summary>Answers a carrier's call webhook.</summary>
    /// <param name="carrier">The carrier name from the path.</param>
    /// <param name="request">The request as received.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    public async ValueTask<CarrierHttpResponse> HandleWebhookAsync(string carrier, CarrierHttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        ArgumentNullException.ThrowIfNull(request);
        if (!entries.TryGetValue(carrier, out Entry? entry))
        {
            return NotFound;
        }

        CarrierHttpRequest webhook = request.WithUrl(CarrierUrl.ToPublic(request.Url, options.PublicBaseUrl));
        if (webhook.Form is null)
        {
            return BadRequest;
        }

        if (!entry.Carrier.ValidateWebhook(webhook))
        {
            Report(carrier, CarrierRejectionReason.InvalidSignature, null, AudioCallRefusalReasons.Authentication);
            return Forbidden;
        }

        CarrierIncomingCall call;
        try
        {
            call = entry.Carrier.ReadIncomingCall(webhook);
        }
        catch (ArgumentException)
        {
            return BadRequest;
        }

        // A call this side dialed is already admitted and counted; its answer must not be refused as busy.
        bool dialed = entry.Dialed.ContainsKey(call.CallId);
        if (!dialed && host.MaxCalls is { } max && host.ActiveCalls >= max)
        {
            Report(carrier, CarrierRejectionReason.Busy, call.CallId, AudioCallRefusalReasons.HostFull);
            return entry.Carrier.Reject(CarrierRejectReason.Busy);
        }

        CarrierAnswer answer = options.Answer is { } decide
            ? await decide(call, cancellationToken).ConfigureAwait(false)
            : CarrierAnswer.Connect(ToParameters(call.Query));
        switch (answer)
        {
            case CarrierAnswer.RejectAnswer reject:
                Report(carrier, CarrierRejectionReason.Rejected, call.CallId, dialed ? null : AudioCallRefusalReasons.Rejected);
                return entry.Carrier.Reject(reject.Reason);
            case CarrierAnswer.ConnectAnswer connect:
                string token = entry.Token.Mint(call.CallId, options.TokenLifetime, out CarrierStreamToken.Nonce nonce);
                PruneAnnouncements();
                announced[nonce] = new Announcement(call, options.TimeProvider.GetUtcNow() + options.TokenLifetime);
                string streamUrl = CarrierUrl.ToWebSocketScheme(CarrierUrl.WithoutQuery(webhook.Url)).TrimEnd('/') + "/media/" + token;
                Log.WebhookAnswered(logger, call.CallId, carrier, call.Direction, call.From, call.To);
                if (options.LogCallerIdentity)
                {
                    Log.CallIdentity(logger, call.CallId, carrier, call.From, call.To);
                }

                return entry.Carrier.Connect(call, streamUrl, connect.Parameters);
            default:
                throw new InvalidOperationException("The answer must come from CarrierAnswer.Connect or CarrierAnswer.Reject.");
        }
    }

    /// <summary>
    /// Handles a request to one of a carrier's <see cref="Carrier.ExtraWebhookPaths"/>, such as a
    /// call-status callback: 404 for an unknown carrier or path, 400 for a body that is not a valid
    /// form, 403 with an empty body for a bad signature, else the carrier's response.
    /// </summary>
    public async ValueTask<CarrierHttpResponse> HandleExtraWebhookAsync(string carrier, string path, CarrierHttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(request);
        if (!entries.TryGetValue(carrier, out Entry? entry) || !entry.ExtraPaths.Contains(path))
        {
            return NotFound;
        }

        CarrierHttpRequest webhook = request.WithUrl(CarrierUrl.ToPublic(request.Url, options.PublicBaseUrl));
        if (webhook.Form is null)
        {
            return BadRequest;
        }

        if (!entry.Carrier.ValidateWebhook(webhook))
        {
            Report(carrier, CarrierRejectionReason.InvalidSignature, null, refusal: null);
            return Forbidden;
        }

        return await entry.Carrier.HandleExtraWebhookAsync(path, webhook, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks a media socket's upgrade request before it is accepted: the carrier, its upgrade
    /// signature, and the single-use token from the path.
    /// </summary>
    /// <param name="carrier">The carrier name from the path.</param>
    /// <param name="token">The token from the path.</param>
    /// <param name="upgrade">The upgrade request as received.</param>
    /// <param name="grant">The grant to run the socket with, when authorized.</param>
    /// <returns>Null when authorized; otherwise the response to refuse the upgrade with (404 or 403 with an empty body).</returns>
    public CarrierHttpResponse? AuthorizeMediaSocket(string carrier, string token, CarrierHttpRequest upgrade, out CarrierMediaGrant? grant)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(upgrade);
        grant = null;
        if (!entries.TryGetValue(carrier, out Entry? entry))
        {
            return NotFound;
        }

        CarrierHttpRequest publicUpgrade = upgrade.WithUrl(CarrierUrl.ToWebSocketScheme(CarrierUrl.ToPublic(upgrade.Url, options.PublicBaseUrl)));
        if (!entry.Carrier.ValidateMediaSocket(publicUpgrade))
        {
            Report(carrier, CarrierRejectionReason.InvalidMediaSignature, null, AudioCallRefusalReasons.Authentication);
            return Forbidden;
        }

        if (!entry.Token.TryConsume(token, out string callId, out CarrierStreamToken.Nonce nonce))
        {
            Report(carrier, CarrierRejectionReason.InvalidToken, null, AudioCallRefusalReasons.Authentication);
            return Forbidden;
        }

        announced.TryRemove(nonce, out Announcement? announcement);
        grant = new CarrierMediaGrant(entry.Carrier, callId, announcement?.Call);
        return null;
    }

    /// <summary>
    /// Runs an accepted media socket: reads the start, checks it against the grant, attaches it to the
    /// dialed call it belongs to or admits a new call into the host, and completes when the call ends.
    /// The socket belongs to the call once attached or admitted.
    /// </summary>
    /// <param name="grant">The grant from <see cref="AuthorizeMediaSocket"/>.</param>
    /// <param name="socket">The accepted socket.</param>
    /// <param name="cancellationToken">A token that ends the call, such as the request being aborted.</param>
    public async Task RunMediaSocketAsync(CarrierMediaGrant grant, WebSocket socket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(socket);
        Carrier carrier = grant.Target;
        ICarrierProtocol protocol = carrier.CreateProtocol();
        CarrierCallInfo start;
        try
        {
            start = await CarrierAudioCall.ReadStartAsync(socket, protocol, options.Call.StartTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is CarrierProtocolException or TimeoutException or WebSocketException)
        {
            Report(carrier.Name, CarrierRejectionReason.NoStart, grant.CallId, AudioCallRefusalReasons.InvalidStream);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "No valid start.").ConfigureAwait(false);
            return;
        }

        if (!string.Equals(start.CallId, grant.CallId, StringComparison.Ordinal) || !carrier.Matches(start, grant.Announced))
        {
            Report(carrier.Name, CarrierRejectionReason.CallMismatch, grant.CallId, AudioCallRefusalReasons.Authentication);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "The stream is for another call.").ConfigureAwait(false);
            return;
        }

        Entry entry = entries[carrier.Name];
        if (entry.Dialed.TryGetValue(start.CallId, out DialedCall? dialed) && TryClaim(entry, start.CallId, dialed))
        {
            await RunDialedStreamAsync(dialed.Call, socket, protocol, start, cancellationToken).ConfigureAwait(false);
            return;
        }

        CarrierAudioCall call;
        try
        {
            call = await host.AdmitAsync(
                start.CallId,
                carrier.Name,
                _ => Task.FromResult(CarrierAudioCall.Start(socket, protocol, start, callOptions, carrier.CallControl)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
        {
            // The host counted the refusal (host_full); only the request is counted here.
            Report(carrier.Name, CarrierRejectionReason.Busy, start.CallId, refusal: null);
            await CloseAsync(socket, TryAgainLater, "Busy.").ConfigureAwait(false);
            await EndThroughCarrierAsync(carrier, start).ConfigureAwait(false);
            return;
        }
        catch (AudioCallException)
        {
            // The host already runs a call with this id: a second stream for one call.
            Log.DuplicateStream(logger, start.CallId, carrier.Name);
            Report(carrier.Name, CarrierRejectionReason.CallMismatch, start.CallId, refusal: null);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "The call already has a stream.").ConfigureAwait(false);
            return;
        }

        Track(start.CallId);
        await RunUntilEndAsync(call, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends every call this endpoint admitted or dialed with <see cref="AudioCallEnd.HostStopped"/>; dialed calls still
    /// ringing are cancelled through their carrier. The host and the carriers keep running.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        int ended = 0;
        foreach (string id in admitted.Keys)
        {
            await host.EndAsync(id, AudioCallEnd.HostStopped).ConfigureAwait(false);
            ended++;
        }

        admitted.Clear();
        foreach (Entry entry in entries.Values)
        {
            foreach (KeyValuePair<string, DialedCall> pending in entry.Dialed)
            {
                if (TryClaim(entry, pending.Key, pending.Value))
                {
                    await pending.Value.Call.HangUpAsync(AudioCallEnd.HostStopped).ConfigureAwait(false);
                }
            }
        }

        Log.Stopped(logger, ended);
    }

    private static CarrierHttpResponse NotFound { get; } = new(404, null, null);

    private static CarrierHttpResponse BadRequest { get; } = new(400, null, null);

    private static CarrierHttpResponse Forbidden { get; } = new(403, null, null);

    private static async ValueTask CloseAsync(WebSocket socket, WebSocketCloseStatus status, string description)
    {
        using var timeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            await socket.CloseAsync(status, description, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            socket.Abort();
        }
    }

    private static IReadOnlyDictionary<string, string> ToParameters(IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in fields)
        {
            parameters[key] = value;
        }

        return parameters;
    }

    private static bool IsSegment(string value, bool allowUnderscore)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-' || (allowUnderscore && c == '_')))
            {
                return false;
            }
        }

        return true;
    }

    private static string ReasonName(CarrierRejectionReason reason) => reason switch
    {
        CarrierRejectionReason.InvalidSignature => "invalid_signature",
        CarrierRejectionReason.InvalidToken => "invalid_token",
        CarrierRejectionReason.InvalidMediaSignature => "invalid_media_signature",
        CarrierRejectionReason.CallMismatch => "call_mismatch",
        CarrierRejectionReason.NoStart => "no_start",
        CarrierRejectionReason.Busy => "busy",
        CarrierRejectionReason.Rejected => "rejected",
        _ => "unknown"
    };

    private async Task RunUntilEndAsync(AudioCall call, CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration aborted = cancellationToken.Register(
            static state => _ = ((AudioCall)state!).HangUpAsync(AudioCallEnd.RemoteHungUp),
            call);
        await call.WaitForEndAsync().ConfigureAwait(false);
    }

    /// <summary>Ends a call the endpoint will not run, through the carrier's API, logging rather than throwing.</summary>
    private async ValueTask EndThroughCarrierAsync(Carrier carrier, CarrierCallInfo call)
    {
        if (carrier.CallControl is not { } control)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(ControlTimeout, options.TimeProvider);
        try
        {
            if (!await control.HangUpAsync(call, timeout.Token).ConfigureAwait(false))
            {
                Log.RefusedCallHangUpRefused(logger, call.CallId, carrier.Name);
            }
        }
        catch (Exception failure)
        {
            Log.RefusedCallHangUpFailed(logger, call.CallId, carrier.Name, failure);
        }
    }

    private void ReportConfiguration()
    {
        Log.Created(logger, string.Join(", ", entries.Keys), options.PublicBaseUrl ?? "(the request URL)", basePath);
        if (options.TokenKey.IsEmpty)
        {
            Log.NoTokenKey(logger);
        }

        if (options.PublicBaseUrl is null && !options.RequestUrlIsPublic)
        {
            Log.NoPublicBaseUrl(logger);
        }
    }

    private void Report(string carrier, CarrierRejectionReason reason, string? callId, string? refusal)
    {
        webhooksRejected.Add(1, new KeyValuePair<string, object?>("carrier", carrier), new KeyValuePair<string, object?>("reason", ReasonName(reason)));
        if (refusal is not null)
        {
            callMetrics.RecordRefused(carrier, refusal);
        }

        switch (reason)
        {
            case CarrierRejectionReason.Busy:
                Log.RefusedBusy(logger, carrier, callId);
                break;
            case CarrierRejectionReason.Rejected:
                Log.RejectedByApplication(logger, carrier, callId);
                break;
            default:
                Log.RequestRejected(logger, carrier, reason, callId);
                break;
        }

        if (options.Rejected is not { } report)
        {
            return;
        }

        try
        {
            report(new CarrierRejection(carrier, reason, callId));
        }
        catch (Exception)
        {
            // A failing report must not change the response.
        }
    }

    private void PruneAnnouncements()
    {
        DateTimeOffset now = options.TimeProvider.GetUtcNow();
        foreach (KeyValuePair<CarrierStreamToken.Nonce, Announcement> entry in announced)
        {
            if (entry.Value.Expires <= now)
            {
                announced.TryRemove(entry.Key, out _);
            }
        }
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

    private sealed class Entry(Carrier carrier, HashSet<string> extraPaths)
    {
        public Carrier Carrier { get; } = carrier;

        public HashSet<string> ExtraPaths { get; } = extraPaths;

        public CarrierStreamToken Token { get; set; } = null!;

        /// <summary>Gets the dialed calls waiting for their stream, by call id.</summary>
        public ConcurrentDictionary<string, DialedCall> Dialed { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets outcomes reported for calls whose dial was still being admitted, by call id.</summary>
        public ConcurrentDictionary<string, EarlyOutcome> EarlyOutcomes { get; } = new(StringComparer.Ordinal);

        /// <summary>The dials placing a call right now; outcomes for unknown calls are kept only while one is.</summary>
        public int Placing;
    }

    private sealed record Announcement(CarrierIncomingCall Call, DateTimeOffset Expires);
}
