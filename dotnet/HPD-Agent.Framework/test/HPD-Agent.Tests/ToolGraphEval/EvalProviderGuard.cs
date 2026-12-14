using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>What the provider-error guard does: how often it retries and how it waits (a test injects the wait: no real sleeping).</summary>
/// <param name="MaxRetries">Retries after the first attempt (2: at most three attempts).</param>
/// <param name="InitialBackoff">The wait before the first retry; it doubles for each following one.</param>
/// <param name="Delay">The wait itself; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> when null.</param>
/// <param name="Secrets">Values (the API key) that never appear in a recorded error text.</param>
/// <param name="Clock">The time of day (<see cref="DateTimeOffset.UtcNow"/> when null): a Retry-After date is read against it.</param>
/// <param name="Pacer">Holds back a request that would pass the model's requests per minute; null sends every request at once. Shared by every guard of a run.</param>
internal sealed record EvalGuardOptions(
    int MaxRetries = 2, TimeSpan? InitialBackoff = null, Func<TimeSpan, CancellationToken, Task>? Delay = null, IReadOnlyList<string>? Secrets = null,
    Func<DateTimeOffset>? Clock = null, EvalRequestPacer? Pacer = null)
{
    public TimeSpan Backoff(int retry) => TimeSpan.FromTicks((InitialBackoff ?? TimeSpan.FromSeconds(2)).Ticks << retry);
}

/// <summary>A task the provider could not answer: reported apart from plan failures.</summary>
/// <param name="Kind"><c>transient</c> (HTTP 408, 429, 5xx or a network error or timeout: retried, still failing), <c>safety</c> (a safety block, never retried) or <c>error</c> (any other provider error, such as a 400: not retried, recorded at once).</param>
/// <param name="Message">The error text, without secrets.</param>
/// <param name="Attempts">How many times the request was sent.</param>
internal sealed record ProviderFailure(string Kind, string Message, int Attempts);

/// <summary>How a provider error is told apart: retry it, give up on it as a safety block, or give up on it.</summary>
internal static partial class EvalProviderErrors
{
    public enum Kind { Transient, Safety, Other }

    [GeneratedRegex(@"quota|rate.?limit|RESOURCE_EXHAUSTED|UNAVAILABLE|DEADLINE_EXCEEDED|overloaded|temporar|timed? ?out|connection (reset|refused|closed)|network|socket|EOF", RegexOptions.IgnoreCase)]
    private static partial Regex TransientText();

    [GeneratedRegex(@"safety|blocked|PROHIBITED|content.?filter|BLOCK_REASON|recitation", RegexOptions.IgnoreCase)]
    private static partial Regex SafetyText();

    // A provider status the text names but the exception does not carry as a number (Google's status names), never retried.
    [GeneratedRegex(@"INVALID_ARGUMENT|FAILED_PRECONDITION|PERMISSION_DENIED|NOT_FOUND|UNAUTHENTICATED|OUT_OF_RANGE|ALREADY_EXISTS")]
    private static partial Regex RejectedStatusText();

    // An HTTP status in an error text: "HTTP 400", "status code: 429", "status 503", {"code": 400}, or a text that starts with it.
    [GeneratedRegex(@"(?:\b(?:HTTP|status(?: code)?)\W{0,4}|""code""\s*:\s*|^\s*)([1-5]\d\d)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StatusText();

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            yield return current;
    }

    // Only 408, 429 and 5xx are worth another attempt; any other status is the provider saying the request itself is wrong.
    private static Kind OfStatus(int status) => status is 408 or 429 or >= 500 ? Kind.Transient : Kind.Other;

    /// <summary>The HTTP status of the error, from the exception or, when the exception carries none, from its text; null when there is none.</summary>
    public static int? StatusOf(Exception exception)
    {
        foreach (var current in Chain(exception))
        {
            if (current is HttpRequestException { StatusCode: { } status })
                return (int)status;
            foreach (var name in new[] { "StatusCode", "Status", "HttpStatusCode" })
            {
                var value = current.GetType().GetProperty(name)?.GetValue(current);
                if (value is HttpStatusCode code) return (int)code;
                if (value is int number && number is >= 100 and <= 599) return number;
            }
        }
        foreach (var current in Chain(exception))
        {
            if (StatusText().Match(current.Message) is { Success: true } match)
                return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }

    public static Kind Classify(Exception exception)
    {
        // Safety first: a blocked answer's text can mention a limit too.
        var text = string.Join(" | ", Chain(exception).Select(static e => e.Message));
        if (StatusOf(exception) is { } status)
        {
            var kind = OfStatus(status);
            return kind == Kind.Other && SafetyText().IsMatch(text) ? Kind.Safety : kind;
        }
        foreach (var current in Chain(exception))
        {
            if (current is HttpRequestException { StatusCode: null } or System.IO.IOException or TimeoutException or System.Net.Sockets.SocketException)
                return Kind.Transient;
        }
        if (SafetyText().IsMatch(text)) return Kind.Safety;
        if (RejectedStatusText().IsMatch(text)) return Kind.Other;
        return TransientText().IsMatch(text) ? Kind.Transient : Kind.Other;
    }
}

/// <summary>
/// The wait a provider asked for with Retry-After (seconds or an HTTP date), as far as the error shows it: the exception's
/// <c>Data["Retry-After"]</c> or a <c>RetryAfter</c> property (a <see cref="TimeSpan"/>, a <see cref="DateTimeOffset"/>, seconds or text),
/// else the error text ("Retry-After: 30", "retryDelay": "30s").
/// </summary>
internal static partial class EvalRetryAfter
{
    [GeneratedRegex(@"Retry-After\W{0,3}([^\r\n,;""}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderText();

    [GeneratedRegex(@"retryDelay\W{0,4}(\d+(?:\.\d+)?)\s*s", RegexOptions.IgnoreCase)]
    private static partial Regex DelayText();

    public static TimeSpan? Read(Exception exception, DateTimeOffset now)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data.Contains("Retry-After") && Parse(current.Data["Retry-After"], now) is { } fromData)
                return fromData;
            if (Parse(current.GetType().GetProperty("RetryAfter")?.GetValue(current), now) is { } fromProperty)
                return fromProperty;
            if (HeaderText().Match(current.Message) is { Success: true } header && Parse(header.Groups[1].Value.Trim(), now) is { } fromHeader)
                return fromHeader;
            if (DelayText().Match(current.Message) is { Success: true } delay)
                return TimeSpan.FromSeconds(double.Parse(delay.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        }
        return null;
    }

    private static TimeSpan? Parse(object? value, DateTimeOffset now)
    {
        switch (value)
        {
            case null: return null;
            case TimeSpan span: return span < TimeSpan.Zero ? TimeSpan.Zero : span;
            case DateTimeOffset date: return date - now is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;
            case int or long or double:
                return TimeSpan.FromSeconds(Math.Max(0, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)));
            case string text:
                var trimmed = text.Trim().TrimEnd('s');
                if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                    return TimeSpan.FromSeconds(Math.Max(0, seconds));
                return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                    ? Parse(parsed, now) : null;
            default: return null;
        }
    }
}

/// <summary>
/// Keeps the requests to a model under a rate: at most <c>maxPerMinute</c> sent in any 60 seconds (a sliding window). A request that
/// would pass it waits until the oldest one leaves the window. The clock and the wait are injectable, so a test runs in no time.
/// One pacer serves every request of a run (one model), whichever task or retry sends it.
/// </summary>
internal sealed class EvalRequestPacer(int maxPerMinute, Func<DateTimeOffset>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string Variable = "HPD_TOOLGRAPH_EVAL_MAX_RPM";
    public const int DefaultMaxPerMinute = 25;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _sent = new();

    /// <summary>No pacing.</summary>
    public static EvalRequestPacer None => new(0);

    /// <summary>The rate from <see cref="Variable"/>; <see cref="DefaultMaxPerMinute"/> when it is missing or not a positive number.</summary>
    public static int ReadMaxPerMinute(Func<string, string?> environment) =>
        int.TryParse(environment(Variable), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0 ? value : DefaultMaxPerMinute;

    /// <summary>Returns when a request may be sent, and counts it as sent.</summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (maxPerMinute <= 0)
            return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var now = (clock ?? (static () => DateTimeOffset.UtcNow))();
                while (_sent.Count > 0 && now - _sent.Peek() >= Window)
                    _sent.Dequeue();
                if (_sent.Count < maxPerMinute)
                {
                    _sent.Enqueue(now);
                    return;
                }
                await (delay ?? Task.Delay)(_sent.Peek() + Window - now, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Sits between the measuring client and a live model: a provider error is retried at most <see cref="EvalGuardOptions.MaxRetries"/>
/// times with a growing wait; a safety block is not retried; when it still fails the guard records a <see cref="ProviderFailure"/>
/// (the run reports the task as a provider failure, not a plan failure) and rethrows. Streams are read to the end before they are
/// handed on, so a retry never repeats part of an answer.
/// </summary>
internal sealed class ProviderGuardChatClient(IChatClient inner, EvalGuardOptions? options = null) : DelegatingChatClient(inner)
{
    private readonly EvalGuardOptions _options = options ?? new EvalGuardOptions();

    /// <summary>Set when a request could not be answered; the task ends as a provider failure.</summary>
    public ProviderFailure? Failure { get; private set; }

    /// <summary>The retries made (over all requests of the task).</summary>
    public int Retries { get; private set; }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? [.. messages];
        return await AttemptAsync(async () =>
        {
            var response = await base.GetResponseAsync(list, chatOptions, cancellationToken).ConfigureAwait(false);
            if (response.FinishReason == ChatFinishReason.ContentFilter)
                throw new ProviderBlockedException("The response was blocked by a safety filter (finish reason content_filter).");
            return response;
        }, cancellationToken).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? [.. messages];
        var updates = await AttemptAsync(async () =>
        {
            var collected = new List<ChatResponseUpdate>();
            await foreach (var update in base.GetStreamingResponseAsync(list, chatOptions, cancellationToken).ConfigureAwait(false))
            {
                if (update.FinishReason == ChatFinishReason.ContentFilter)
                    throw new ProviderBlockedException("The response was blocked by a safety filter (finish reason content_filter).");
                collected.Add(update);
            }
            return collected;
        }, cancellationToken).ConfigureAwait(false);
        foreach (var update in updates)
            yield return update;
    }

    private async Task<T> AttemptAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (_options.Pacer is { } pacer)
                    await pacer.WaitAsync(cancellationToken).ConfigureAwait(false);
                return await send().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var kind = exception is ProviderBlockedException ? EvalProviderErrors.Kind.Safety : EvalProviderErrors.Classify(exception);
                if (kind == EvalProviderErrors.Kind.Transient && attempt <= _options.MaxRetries)
                {
                    Retries++;
                    // A Retry-After the provider sent is a floor: the retry waits at least that long (it still counts as one of the retries).
                    var wait = _options.Backoff(attempt - 1);
                    if (EvalRetryAfter.Read(exception, (_options.Clock ?? (static () => DateTimeOffset.UtcNow))()) is { } asked && asked > wait)
                        wait = asked;
                    await (_options.Delay ?? Task.Delay)(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                Failure = new ProviderFailure(
                    kind switch { EvalProviderErrors.Kind.Transient => "transient", EvalProviderErrors.Kind.Safety => "safety", _ => "error" },
                    EvalRedaction.Scrub(exception.Message, _options.Secrets), attempt);
                throw;
            }
        }
    }

    private sealed class ProviderBlockedException(string message) : Exception(message);
}

/// <summary>Keeps secrets out of anything the harness writes.</summary>
internal static partial class EvalRedaction
{
    [GeneratedRegex(@"AIza[0-9A-Za-z_\-]{20,}|(?<=[?&]key=)[^&\s""']+|(?<=x-goog-api-key[:=]\s?)[^\s,""']+|(?<=Bearer\s)[A-Za-z0-9._\-]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex KeyLike();

    public static string Scrub(string text, IReadOnlyList<string>? secrets = null)
    {
        foreach (var secret in secrets ?? [])
        {
            if (!string.IsNullOrEmpty(secret))
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }
        return KeyLike().Replace(text, "[redacted]");
    }
}
