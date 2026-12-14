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
internal sealed record EvalGuardOptions(
    int MaxRetries = 2, TimeSpan? InitialBackoff = null, Func<TimeSpan, CancellationToken, Task>? Delay = null, IReadOnlyList<string>? Secrets = null)
{
    public TimeSpan Backoff(int retry) => TimeSpan.FromTicks((InitialBackoff ?? TimeSpan.FromSeconds(2)).Ticks << retry);
}

/// <summary>A task the provider could not answer: reported apart from plan failures.</summary>
/// <param name="Kind"><c>transient</c> (retried, still failing), <c>safety</c> (a safety block, never retried) or <c>error</c> (any other provider error, not retried).</param>
/// <param name="Message">The error text, without secrets.</param>
/// <param name="Attempts">How many times the request was sent.</param>
internal sealed record ProviderFailure(string Kind, string Message, int Attempts);

/// <summary>How a provider error is told apart: retry it, give up on it as a safety block, or give up on it.</summary>
internal static partial class EvalProviderErrors
{
    public enum Kind { Transient, Safety, Other }

    [GeneratedRegex(@"\b(429|500|502|503|504)\b|quota|rate.?limit|RESOURCE_EXHAUSTED|UNAVAILABLE|overloaded|temporar|timed? ?out|connection (reset|refused|closed)|network|socket|EOF", RegexOptions.IgnoreCase)]
    private static partial Regex TransientText();

    [GeneratedRegex(@"safety|blocked|PROHIBITED|content.?filter|BLOCK_REASON|recitation", RegexOptions.IgnoreCase)]
    private static partial Regex SafetyText();

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            yield return current;
    }

    public static Kind Classify(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
                return (int)status == 429 || (int)status >= 500 || status == HttpStatusCode.RequestTimeout ? Kind.Transient : Kind.Other;
            if (current is HttpRequestException { StatusCode: null } or System.IO.IOException or TimeoutException or System.Net.Sockets.SocketException)
                return Kind.Transient;
        }
        // Safety first: a blocked answer's text can mention a limit too.
        var text = string.Join(" | ", Chain(exception).Select(static e => e.Message));
        if (SafetyText().IsMatch(text)) return Kind.Safety;
        return TransientText().IsMatch(text) ? Kind.Transient : Kind.Other;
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
                    await (_options.Delay ?? Task.Delay)(_options.Backoff(attempt - 1), cancellationToken).ConfigureAwait(false);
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
