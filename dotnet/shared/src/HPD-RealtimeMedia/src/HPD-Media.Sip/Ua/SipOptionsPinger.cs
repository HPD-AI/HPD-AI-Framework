#nullable enable

using Microsoft.Extensions.Logging;
using System.Globalization;

namespace HPD.Media.Sip;

/// <summary>The health of a peer as an <see cref="SipOptionsPinger"/> sees it.</summary>
public enum SipPeerHealth
{
    /// <summary>No ping has completed yet.</summary>
    Unknown = 0,

    /// <summary>The peer answers.</summary>
    Up = 1,

    /// <summary><see cref="SipOptionsPingerOptions.FailureThreshold"/> consecutive pings timed out or failed on the transport.</summary>
    Down = 2
}

/// <summary>Configures an OPTIONS pinger.</summary>
public sealed record SipOptionsPingerOptions
{
    /// <summary>Gets the URI pinged: the Request-URI and To of each OPTIONS (a trunk or proxy address).</summary>
    public required SipUri Target { get; init; }

    /// <summary>Gets the time between the start of one ping and the next.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long a ping waits for its final response before it counts as failed; below Timer F, so a dead peer is seen
    /// sooner (the transaction still runs its timers for retransmissions).
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the consecutive failures that make an <see cref="SipPeerHealth.Up"/> or unknown peer <see cref="SipPeerHealth.Down"/>.</summary>
    public int FailureThreshold { get; init; } = 3;

    /// <summary>
    /// Gets the consecutive answers that make a <see cref="SipPeerHealth.Down"/> peer <see cref="SipPeerHealth.Up"/>; the first
    /// answer makes an <see cref="SipPeerHealth.Unknown"/> peer Up.
    /// </summary>
    public int RecoveryThreshold { get; init; } = 1;

    /// <summary>Gets credentials for peers that challenge OPTIONS (some SBCs), or null; a challenge counts as an answer either way.</summary>
    public SipCredentials? Credentials { get; init; }

    /// <summary>Gets the From of each OPTIONS, or null for <c>sip:ping@</c> the advertised host.</summary>
    public SipNameAddress? From { get; init; }

    /// <summary>Gets a route to preload, or null for the stack's outbound proxy.</summary>
    public IReadOnlyList<SipUri>? Route { get; init; }

    /// <summary>Gets the only transport to use, or null for RFC 3263 selection.</summary>
    public SipTransportProtocol? Transport { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Target, nameof(Target));
        if (Target.Scheme is not (SipUriScheme.Sip or SipUriScheme.Sips))
        {
            throw new ArgumentException("The ping target must be a sip or sips URI.", nameof(Target));
        }

        Positive(Interval, nameof(Interval));
        Positive(Timeout, nameof(Timeout));
        if (FailureThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(FailureThreshold), FailureThreshold, "The failure threshold must be at least 1.");
        }

        if (RecoveryThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(RecoveryThreshold), RecoveryThreshold, "The recovery threshold must be at least 1.");
        }

        Credentials?.Validate(nameof(Credentials));
    }

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value == System.Threading.Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be a positive, finite duration.");
        }
    }
}

/// <summary>
/// Pings a peer with OPTIONS at a fixed interval and tracks its health: any final response,
/// 403/404/405/501 and challenges included, means the peer is alive, as Asterisk qualify and the Kamailio dispatcher
/// treat it; only a timeout or a transport failure counts as a failure. Also usable as a UDP NAT keep-alive toward a peer.
/// </summary>
/// <remarks>
/// One Call-ID per pinger with CSeq + 1 per ping. A ping that times out is abandoned (its transaction still finishes its
/// timers); the next starts on schedule. Pings never overlap. The pinger logs under <c>HPD.Media.Sip.SipOptionsPinger</c>
/// through the stack's <see cref="SipStackOptions.LoggerFactory"/>: a peer going down is a warning naming its host and port.
/// </remarks>
public sealed class SipOptionsPinger : IAsyncDisposable
{
    private readonly SipStack stack;
    private readonly SipOptionsPingerOptions options;
    private readonly SipStateBroadcast<SipPeerHealth> health = new(SipPeerHealth.Unknown);
    private readonly SipDigestClient? digest;
    private readonly string callId = SipDialogId.CreateCallId(null);
    private readonly string fromTag = SipDialogId.CreateTag();
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private uint cseq = SipDialogId.CreateInitialCSeq();
    private int consecutiveFailures;
    private int consecutiveSuccesses;
    private TimeSpan? lastRoundTrip;
    private SipResponse? lastResponse;
    private Task? loop;
    private int disposed;

    internal SipOptionsPinger(SipStack stack, SipOptionsPingerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.stack = stack;
        this.options = options;
        digest = options.Credentials is { } credentials ? new SipDigestClient(credentials) : null;
    }

    /// <summary>Gets the current health.</summary>
    public SipPeerHealth State => health.Current;

    /// <summary>Gets the time from sending the last answered ping to its final response, or null before the first answer.</summary>
    public TimeSpan? LastRoundTrip
    {
        get
        {
            lock (gate)
            {
                return lastRoundTrip;
            }
        }
    }

    /// <summary>Gets the final response of the last answered ping, or null.</summary>
    public SipResponse? LastResponse
    {
        get
        {
            lock (gate)
            {
                return lastResponse;
            }
        }
    }

    /// <summary>Reads the current health, then every change; ends when the pinger is disposed.</summary>
    public IAsyncEnumerable<SipPeerHealth> ReadStateChangesAsync(CancellationToken cancellationToken = default) =>
        health.ReadAllAsync(cancellationToken);

    /// <summary>Stops pinging and ends every state reader.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        stopping.Cancel();
        if (loop is { } running)
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        health.Complete();
        stack.Forget(this);
        stopping.Dispose();
    }

    internal void Start() => loop = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        CancellationToken token = stopping.Token;
        while (!token.IsCancellationRequested)
        {
            long started = stack.Time.GetTimestamp();
            await PingOnceAsync(token).ConfigureAwait(false);
            TimeSpan elapsed = stack.Time.GetElapsedTime(started);
            TimeSpan wait = options.Interval - elapsed;
            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, stack.Time, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task PingOnceAsync(CancellationToken token)
    {
        SipRequest request;
        SipSendOptions send;
        try
        {
            request = BuildOptions();
            send = stack.PrepareOutOfDialog(request, new SipSendOptions { Route = options.Route, Transport = options.Transport }, null);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or SipTransportException)
        {
            Record(answered: false, null, null);
            return;
        }

        stack.Statistics.CountOptionsPing();
        long sentAt = stack.Time.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<SipAuthenticatedResult> ping = stack.SendAuthenticatedAsync(request, send, digest, NextPing, timeout.Token).AsTask();
        Task delay = Task.Delay(options.Timeout, stack.Time, token);
        Task finished = await Task.WhenAny(ping, delay).ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            Observe(ping);
            return;
        }

        if (finished != ping)
        {
            timeout.Cancel();
            Observe(ping);
            Record(answered: false, null, null);
            return;
        }

        try
        {
            SipAuthenticatedResult result = await ping.ConfigureAwait(false);
            bool answered = result.Transaction.Failure == SipClientTransactionFailure.None;
            Record(answered, answered ? result.Response : null, answered ? stack.Time.GetElapsedTime(sentAt) : null);
        }
        catch (SipAuthenticationFailedException)
        {
            // The peer answered with a challenge again: alive, whatever our credentials.
            Record(answered: true, null, stack.Time.GetElapsedTime(sentAt));
        }
        catch (OperationCanceledException)
        {
            Record(answered: false, null, null);
        }
    }

    private SipRequest BuildOptions()
    {
        uint number;
        lock (gate)
        {
            number = ++cseq;
        }

        SipNameAddress from = options.From ?? new SipNameAddress(stack.CreateContactUri("ping", options.Target, null).WithoutParameter("transport"));
        from = from.WithTag(fromTag);
        SipRequest request = SipRequest.Create(SipMethod.Options, options.Target, from, new SipNameAddress(options.Target), callId, new SipCSeq(number, SipMethod.Options));
        request.Headers.Add(SipHeaderNames.Accept, stack.Responder.Accept);
        request.Headers.Add(SipHeaderNames.UserAgent, stack.Options.UserAgent);
        return request;
    }

    private SipRequest NextPing(SipRequest previous)
    {
        uint number;
        lock (gate)
        {
            number = ++cseq;
        }

        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(number, SipMethod.Options).ToString());
        return retry;
    }

    private void Record(bool answered, SipResponse? response, TimeSpan? roundTrip)
    {
        SipPeerHealth? next = null;
        lock (gate)
        {
            if (answered)
            {
                consecutiveFailures = 0;
                consecutiveSuccesses++;
                lastRoundTrip = roundTrip ?? lastRoundTrip;
                lastResponse = response ?? lastResponse;
                if (consecutiveSuccesses >= options.RecoveryThreshold || health.Current == SipPeerHealth.Unknown)
                {
                    next = SipPeerHealth.Up;
                }
            }
            else
            {
                consecutiveSuccesses = 0;
                consecutiveFailures++;
                if (consecutiveFailures >= options.FailureThreshold)
                {
                    next = SipPeerHealth.Down;
                }
            }
        }

        if (!answered)
        {
            stack.Statistics.CountOptionsPingFailure();
        }

        if (next is { } value && health.Set(value) is not null)
        {
            ILogger logger = stack.OptionsPingerLogger;
            SipOptionsPingerLog.PeerHealthChanged(logger, options.Target, value);
            if (value == SipPeerHealth.Down && logger.IsEnabled(LogLevel.Warning))
            {
                SipOptionsPingerLog.PeerDown(logger, PeerName(options.Target), options.FailureThreshold);
            }
        }
    }

    /// <summary>Names a peer without its user part (which may be a phone number): host, and port when given.</summary>
    private static string PeerName(SipUri target) =>
        target.Port is { } port ? string.Create(CultureInfo.InvariantCulture, $"{target.Host}:{port}") : target.Host;

    private static void Observe(Task task) => _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
}
