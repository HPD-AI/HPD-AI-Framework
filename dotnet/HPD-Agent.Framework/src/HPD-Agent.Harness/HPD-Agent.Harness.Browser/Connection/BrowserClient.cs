using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>Something that was not done, or not known to be done, and why.</summary>
internal class BrowserException(Refusal refusal, string message) : Exception(message)
{
    public Refusal Refusal { get; } = refusal;

    /// <summary>What to do about it.</summary>
    public string? Hint { get; init; }

    /// <summary>What it is about: which ones it could have been, what is there now.</summary>
    public IReadOnlyList<On>? Things { get; init; }

    public BrowserError Error => new(Refusal.Token(), Message, Hint, Things);
}

/// <summary>An event of the browser. On CDP <paramref name="Session"/> is the tab or frame it is from; null is the browser itself.</summary>
internal readonly record struct BrowserMessage(string Method, JsonElement Params, string? Session);

/// <summary>Commands and their answers, and events, over an <see cref="IBrowser"/>. It knows the form of both protocols and no command of either.</summary>
internal sealed class BrowserClient : IAsyncDisposable
{
    private readonly IBrowser _browser;
    private readonly Action<BrowserMessage> _heard;
    private readonly ConcurrentDictionary<long, (string Method, TaskCompletionSource<JsonElement> Answer)> _waiting = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Task _reading;
    private long _last;
    private volatile string? _end;

    /// <param name="heard">Gets every event, in order, on the thread that reads. It must return at once and not wait for an answer.</param>
    public BrowserClient(IBrowser browser, Action<BrowserMessage> heard)
    {
        (_browser, _heard) = (browser, heard);
        _reading = Task.Run(ReadAsync);
    }

    public BrowserProtocol Protocol => _browser.Protocol;

    /// <summary>Why nothing can be sent any more; null while it can.</summary>
    public string? End => _end;

    /// <param name="parameters">A JSON object.</param>
    /// <param name="session">CDP: the tab or frame; null is the browser itself.</param>
    /// <exception cref="BrowserException">The browser refused it or has ended, or the answer did not come in time. In the last case the command may have been done.</exception>
    public async Task<JsonElement> SendAsync(string method, ReadOnlyMemory<byte> parameters, string? session = null, TimeSpan? within = null, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = (method, answer);
        try
        {
            if (_end is { } end) throw Lost(end);
            var message = Write(id, method, parameters, session);
            await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Not stopped halfway: what follows would be read as the rest of it.
            try { await _browser.SendAsync(message, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The reading knows why in a moment.
                await Task.WhenAny(_reading, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None)).ConfigureAwait(false);
                throw Lost(_end ?? e.Message);
            }
            finally { _sending.Release(); }

            return await answer.Task.WaitAsync(within ?? BrowserTiming.Command, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new BrowserException(Refusal.DeliveryUncertain, $"The browser did not answer {method} in time. It may have been done.");
        }
        finally { _waiting.TryRemove(id, out _); }
    }

    private static ReadOnlyMemory<byte> Write(long id, string method, ReadOnlyMemory<byte> parameters, string? session)
    {
        var buffer = new ArrayBufferWriter<byte>(parameters.Length + 128);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("id"u8, id);
        writer.WriteString("method"u8, method);
        writer.WritePropertyName("params"u8);
        writer.WriteRawValue(parameters.Span);
        if (session is not null) writer.WriteString("sessionId"u8, session);
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenMemory;
    }

    private async Task ReadAsync()
    {
        string end;
        try
        {
            await foreach (var message in _browser.ReadAsync(_closed.Token).ConfigureAwait(false)) Take(message.Span);
            end = await _browser.Ended.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { end = "it was closed."; }
        catch (TimeoutException) { end = "it stopped sending."; }
        catch (Exception e) { end = e.Message; }
        _end = end;
        foreach (var (_, answer) in _waiting.Values) answer.TrySetException(Lost(end));
    }

    private void Take(ReadOnlySpan<byte> message)
    {
        var reader = new Utf8JsonReader(message);
        var root = JsonElement.ParseValue(ref reader);
        if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
        {
            if (!_waiting.TryRemove(id.GetInt64(), out var asked)) return;   // nobody waits any more
            if (root.TryGetProperty("error", out var error)) asked.Answer.TrySetException(Refused(asked.Method, root, error));
            else asked.Answer.TrySetResult(root.TryGetProperty("result", out var result) ? result : default);
        }
        else if (root.TryGetProperty("method", out var method))
            _heard(new(method.GetString()!, root.TryGetProperty("params", out var p) ? p : default, root.TryGetProperty("sessionId", out var s) ? s.GetString() : null));
    }

    // CDP: "error": { code, message }. BiDi: "error": "word", "message": "text".
    private static BrowserException Refused(string method, JsonElement root, JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return new(BrowserWords.FromBidiError(error.GetString()!), $"{method}: {error.GetString()}. {(root.TryGetProperty("message", out var words) ? words.GetString() : null)}".TrimEnd());
        return new(BrowserWords.FromCdpError(error.GetProperty("code").GetInt32()), $"{method}: {error.GetProperty("message").GetString()}");
    }

    /// <param name="why">With what the browser printed last, which can be long: how it ended stands at the beginning, and the reason mostly at the end.</param>
    internal static BrowserException Lost(string why) => new(Refusal.BrowserLost, $"{Refusal.BrowserLost.Explanation()} Why: {(why.Length > 1200 ? $"{why[..200]} … {why[^900..]}" : why)}");

    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
    }
}
