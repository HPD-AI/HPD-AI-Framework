using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit;

/// <summary>
/// Configures a <see cref="LiveKitServerClient"/>: the server, the API key and secret that sign its short-lived admin tokens,
/// timeouts and retries. A record, so ready-made settings can be adjusted with <c>with { ... }</c>. <see cref="ToString"/>
/// never prints the API secret.
/// </summary>
public sealed record LiveKitServerOptions
{
    /// <summary>Gets the LiveKit server URL: <c>wss</c>, <c>ws</c>, <c>https</c> or <c>http</c> (the scheme is swapped for HTTP), optionally with a path prefix.</summary>
    public required Uri Url { get; init; }

    /// <summary>Gets the API key.</summary>
    public required string ApiKey { get; init; }

    /// <summary>Gets the API secret. A secret: never logged.</summary>
    public required string ApiSecret { get; init; }

    /// <summary>
    /// Gets how long one attempt of a request may take. Ten seconds by default. SIP requests wait at least as long as the
    /// server does (it waits up to 30 seconds for a SIP participant to join, and up to the ringing timeout for a transfer).
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how many times an idempotent request is attempted when the server is unavailable or cannot be reached. Three by
    /// default; 1 turns retries off. Requests that are not idempotent (deleting a room, removing a participant, placing or
    /// transferring a SIP call) are attempted once.
    /// </summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Gets the delay before the first retry; each later retry waits four times longer (±20 %). 200 milliseconds by default.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Gets a function that returns the <see cref="System.Net.Http.HttpClient"/> for a request, such as
    /// <c>() =&gt; factory.CreateClient("livekit")</c> with <c>IHttpClientFactory</c>; the client is not disposed. Null for one
    /// client the server client owns (pooled connections renewed every two minutes).
    /// </summary>
    public Func<HttpClient>? HttpClient { get; init; }

    /// <summary>Gets the clock of token lifetimes, timeouts and retry delays. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the logger factory, or null for none: the client logs under <c>HPD.Media.LiveKit.LiveKitServerClient</c> (events
    /// 5496-5499). Tokens, the API secret and data payloads are never logged.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory, or null for the process-wide <c>HPD.RealtimeMedia</c> meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>Checks every option.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Url, "options.Url");
        if (!Url.IsAbsoluteUri || Url.Scheme.ToLowerInvariant() is not ("wss" or "ws" or "https" or "http"))
        {
            throw new ArgumentException("The URL must be an absolute wss, ws, https or http URL.", "options.Url");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new ArgumentException("The API key is required.", "options.ApiKey");
        }

        if (string.IsNullOrEmpty(ApiSecret))
        {
            throw new ArgumentException("The API secret is required.", "options.ApiSecret");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RequestTimeout, TimeSpan.Zero, "options.RequestTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1, "options.MaxAttempts");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxAttempts, 10, "options.MaxAttempts");
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelay, TimeSpan.Zero, "options.RetryDelay");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Url = ").Append(Url)
            .Append(", ApiKey = ").Append(ApiKey)
            .Append(", ApiSecret = (hidden)")
            .Append(", RequestTimeout = ").Append(RequestTimeout)
            .Append(", MaxAttempts = ").Append(MaxAttempts);
        return true;
    }
}
