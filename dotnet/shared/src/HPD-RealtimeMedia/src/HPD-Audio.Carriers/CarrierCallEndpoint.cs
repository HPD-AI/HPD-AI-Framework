#nullable enable

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers;

/// <summary>Configures a <see cref="CarrierCallEndpoint"/>.</summary>
public sealed class CarrierCallEndpointOptions
{
    /// <summary>Gets the carriers served; each name once.</summary>
    public required IReadOnlyList<Carrier> Carriers { get; init; }

    /// <summary>
    /// Gets the public base URL carriers reach this server at, such as <c>https://example.ngrok.app</c>,
    /// or null to use the URL each request arrived with. Set it behind a TLS-terminating proxy or tunnel:
    /// webhook signatures cover the public URL byte for byte, and stream URLs are built from it.
    /// </summary>
    public string? PublicBaseUrl { get; init; }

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

    /// <summary>Gets the clock for token expiry.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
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
/// account, else the socket closes with 1008 and nothing is admitted; a full host closes it with
/// 1013 and ends the call through the carrier. The admitted call runs until it ends.
/// </para>
/// </remarks>
public sealed class CarrierCallEndpoint : IAsyncDisposable
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);
    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;

    private readonly AudioCallHost host;
    private readonly CarrierCallEndpointOptions options;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CarrierStreamToken.Nonce, Announcement> announced = new();
    private readonly ConcurrentDictionary<string, byte> admitted = new(StringComparer.Ordinal);

    /// <summary>Initializes an endpoint that admits calls into <paramref name="host"/>.</summary>
    /// <exception cref="ArgumentException">No carrier, a repeated or invalid carrier name or extra path, a public base URL that is not absolute http or https, or a token key shorter than 32 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public CarrierCallEndpoint(AudioCallHost host, CarrierCallEndpointOptions options)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Carriers, "options.Carriers");
        ArgumentNullException.ThrowIfNull(options.Call, "options.Call");
        ArgumentNullException.ThrowIfNull(options.TimeProvider, "options.TimeProvider");
        if (options.Carriers.Count == 0)
        {
            throw new ArgumentException("At least one carrier is required.", nameof(options));
        }

        if (options.PublicBaseUrl is { } publicBase && !CarrierUrl.IsHttpBase(publicBase))
        {
            throw new ArgumentException("The public base URL must be an absolute http or https URL without a query.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.TokenLifetime, TimeSpan.Zero, "options.TokenLifetime");
        if (!options.TokenKey.IsEmpty && options.TokenKey.Length < 32)
        {
            throw new ArgumentException("The token key must be at least 32 bytes.", nameof(options));
        }

        options.Call.Validate(8000);
        byte[] key = options.TokenKey.IsEmpty ? RandomNumberGenerator.GetBytes(32) : options.TokenKey.ToArray();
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

            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in carrier.ExtraWebhookPaths)
            {
                if (!IsSegment(path, allowUnderscore: true) || path == "media" || !paths.Add(path))
                {
                    throw new ArgumentException($"The carrier '{name}' declares an invalid, reserved, or repeated extra webhook path '{path}'.", nameof(options));
                }
            }

            entries[name] = new Entry(carrier, new CarrierStreamToken(key, name, options.TimeProvider), paths);
        }

        CryptographicOperations.ZeroMemory(key);
        Carriers = options.Carriers;
    }

    /// <summary>Gets the carriers served.</summary>
    public IReadOnlyList<Carrier> Carriers { get; }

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
            Report(carrier, CarrierRejectionReason.InvalidSignature, null);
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

        if (host.MaxCalls is { } max && host.ActiveCalls >= max)
        {
            Report(carrier, CarrierRejectionReason.Busy, call.CallId);
            return entry.Carrier.Reject(CarrierRejectReason.Busy);
        }

        CarrierAnswer answer = options.Answer is { } decide
            ? await decide(call, cancellationToken).ConfigureAwait(false)
            : CarrierAnswer.Connect(ToParameters(call.Query));
        switch (answer)
        {
            case CarrierAnswer.RejectAnswer reject:
                Report(carrier, CarrierRejectionReason.Rejected, call.CallId);
                return entry.Carrier.Reject(reject.Reason);
            case CarrierAnswer.ConnectAnswer connect:
                string token = entry.Token.Mint(call.CallId, options.TokenLifetime, out CarrierStreamToken.Nonce nonce);
                PruneAnnouncements();
                announced[nonce] = new Announcement(call, options.TimeProvider.GetUtcNow() + options.TokenLifetime);
                string streamUrl = CarrierUrl.ToWebSocketScheme(CarrierUrl.WithoutQuery(webhook.Url)).TrimEnd('/') + "/media/" + token;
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
            Report(carrier, CarrierRejectionReason.InvalidSignature, null);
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
            Report(carrier, CarrierRejectionReason.InvalidMediaSignature, null);
            return Forbidden;
        }

        if (!entry.Token.TryConsume(token, out string callId, out CarrierStreamToken.Nonce nonce))
        {
            Report(carrier, CarrierRejectionReason.InvalidToken, null);
            return Forbidden;
        }

        announced.TryRemove(nonce, out Announcement? announcement);
        grant = new CarrierMediaGrant(entry.Carrier, callId, announcement?.Call);
        return null;
    }

    /// <summary>
    /// Runs an accepted media socket: reads the start, checks it against the grant, admits the call
    /// into the host, and completes when the call ends. The socket belongs to the call once admitted.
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
            Report(carrier.Name, CarrierRejectionReason.NoStart, grant.CallId);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "No valid start.").ConfigureAwait(false);
            return;
        }

        if (!string.Equals(start.CallId, grant.CallId, StringComparison.Ordinal) || !carrier.Matches(start, grant.Announced))
        {
            Report(carrier.Name, CarrierRejectionReason.CallMismatch, grant.CallId);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "The stream is for another call.").ConfigureAwait(false);
            return;
        }

        CarrierAudioCall call;
        try
        {
            call = await host.AdmitAsync(
                start.CallId,
                _ => Task.FromResult(CarrierAudioCall.Start(socket, protocol, start, options.Call, carrier.CallControl)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
        {
            Report(carrier.Name, CarrierRejectionReason.Busy, start.CallId);
            await CloseAsync(socket, TryAgainLater, "Busy.").ConfigureAwait(false);
            if (carrier.CallControl is { } control)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), options.TimeProvider);
                try
                {
                    await control.HangUpAsync(start, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception failure)
                {
                    System.Diagnostics.Trace.TraceWarning($"Ending refused carrier call '{start.CallId}' failed: {failure.Message}");
                }
            }

            return;
        }
        catch (AudioCallException)
        {
            // The host already runs a call with this id: a second stream for one call.
            Report(carrier.Name, CarrierRejectionReason.CallMismatch, start.CallId);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "The call already has a stream.").ConfigureAwait(false);
            return;
        }

        Track(start.CallId);
        using CancellationTokenRegistration aborted = cancellationToken.Register(
            static state => _ = ((AudioCall)state!).HangUpAsync(AudioCallEnd.RemoteHungUp),
            call);
        await call.WaitForEndAsync().ConfigureAwait(false);
    }

    /// <summary>Ends every call this endpoint admitted with <see cref="AudioCallEnd.HostStopped"/>; the host and the carriers keep running.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (string id in admitted.Keys)
        {
            await host.EndAsync(id, AudioCallEnd.HostStopped).ConfigureAwait(false);
        }

        admitted.Clear();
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

    private void Report(string carrier, CarrierRejectionReason reason, string? callId)
    {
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

    private sealed record Entry(Carrier Carrier, CarrierStreamToken Token, HashSet<string> ExtraPaths);

    private sealed record Announcement(CarrierIncomingCall Call, DateTimeOffset Expires);
}
