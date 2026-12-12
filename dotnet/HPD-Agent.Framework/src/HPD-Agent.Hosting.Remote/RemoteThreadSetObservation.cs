using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Client;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// An <see cref="IThreadSetObservation"/> over the server's SSE <c>.../threads/{threadId}/events</c> route.
/// </summary>
/// <remarks>
/// The stream is opened by <see cref="ReadAsync"/> with the client's automatic reconnect disabled, so the reader's own
/// reconnect, catch-up and fell-behind handling runs exactly as it does over the in-process observation. A
/// <c>fell-behind</c> terminal event is thrown as <see cref="ThreadSetObservationFellBehindException"/>, an
/// <c>error</c> event with code <c>CursorBeyondHead</c> as <see cref="ThreadCursorConflictException"/>, and any other
/// <c>error</c> event as <see cref="InvalidOperationException"/>. Uncommitted chunks published between opening the
/// observation and the stream starting are not seen; committed events are recovered through the cursor.
/// </remarks>
internal sealed class RemoteThreadSetObservation : IThreadSetObservation
{
    private readonly RemoteContext _context;
    private readonly ThreadKey _anchor;
    private readonly CancellationTokenSource _disposed = new();
    private int _read;

    internal RemoteThreadSetObservation(RemoteContext context, ThreadKey anchor, AgentEventHierarchy hierarchy)
    {
        _context = context;
        _anchor = anchor;
        Scope = ThreadSetScope.Thread(anchor, hierarchy);
    }

    public ThreadSetScope Scope { get; }

    public AgentEventCodec EventCodec => _context.EventCodec;

    public IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
        ThreadSetReadStart? from = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _read, 1) != 0)
            throw new InvalidOperationException("The observation was already read.");
        return ReadCoreAsync(from ?? ThreadSetReadStart.Beginning, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            _disposed.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        return ValueTask.CompletedTask;
    }

    private async IAsyncEnumerable<ThreadSetDelivery> ReadCoreAsync(
        ThreadSetReadStart start,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var cursor = ThreadSetCursor.Start;
        string? lastEventId = null;
        var query = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["hierarchy"] = HierarchyName(Scope.Hierarchy)
        };
        if (ReferenceEquals(start, ThreadSetReadStart.Live))
        {
            query["from"] = "live";
        }
        else
        {
            cursor = StartCursor(start);
            if (cursor.Positions.Count > 0)
                lastEventId = cursor.ToString(_anchor);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
        var path = RemoteAgentThreadService.ThreadPath(_anchor.SessionId, _anchor.ThreadId) + "/events";
        await using var messages = _context.Transport
            .StreamSseAsync(path, query, lastEventId, HpdAgentSseReconnectOptions.Disabled, null, linked.Token)
            .GetAsyncEnumerator(linked.Token);
        while (true)
        {
            HpdAgentSseMessage message;
            try
            {
                if (!await messages.MoveNextAsync().ConfigureAwait(false))
                {
                    // The transport ends a cancelled stream quietly; a cancelled read throws, as in-process.
                    cancellationToken.ThrowIfCancellationRequested();
                    yield break;
                }
                message = messages.Current;
            }
            catch (OperationCanceledException) when (_disposed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            switch (message.EventName)
            {
                case "agent-event":
                case "live-agent-event":
                    if (!string.IsNullOrWhiteSpace(message.Id))
                        cursor = ParseCursor(message.Id);
                    yield return new ThreadSetDelivery(
                        Decode(message.Data), message.EventName == "live-agent-event", cursor);
                    break;
                case "fell-behind":
                    throw new ThreadSetObservationFellBehindException(ParseCursor(
                        message.Data.TryGetProperty("cursor", out var token) ? token.GetString() : null));
                case "error":
                    throw ToError(message.Data);
                default:
                    // An event this client does not know is skipped.
                    break;
            }
        }
    }

    /// <summary>
    /// The cursor a start position replays after. <see cref="ThreadSetReadStart"/> exposes no accessor for it outside
    /// HPD-Agent (its cases are internal), so it is read from the record's generated text,
    /// <c>FromCursor { Cursor = &lt;token&gt; }</c>; a test pins that format. Replace it with a public accessor on
    /// <see cref="ThreadSetReadStart"/> when one exists.
    /// </summary>
    internal static ThreadSetCursor StartCursor(ThreadSetReadStart start)
    {
        var text = start.ToString();
        const string marker = "Cursor = ";
        var begin = text.IndexOf(marker, StringComparison.Ordinal);
        var end = text.LastIndexOf(" }", StringComparison.Ordinal);
        if (begin < 0 || end < begin + marker.Length ||
            !ThreadSetCursor.TryParse(text[(begin + marker.Length)..end], out var cursor))
            throw new NotSupportedException($"The read start '{text}' is not one this observation understands.");
        return cursor;
    }

    private AgentEventDelivery Decode(JsonElement data)
    {
        var evt = _context.EventCodec.DeserializeEvent(data.GetProperty("event").GetRawText());
        return new AgentEventDelivery(evt, DecodeRoute(data.GetProperty("route")));
    }

    private static AgentEventRoute DecodeRoute(JsonElement route)
    {
        var origin = Key(Property(route, "origin"));
        var path = Property(route, "path").EnumerateArray().Select(Key).ToList();
        string? executionId = TryProperty(route, "threadExecutionId", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
        return new AgentEventRoute(origin, path, executionId);
    }

    internal static ThreadKey Key(JsonElement key) =>
        new(Property(key, "sessionId").GetString()!, Property(key, "threadId").GetString()!);

    internal static JsonElement Property(JsonElement element, string name) =>
        TryProperty(element, name, out var value)
            ? value
            : throw new JsonException($"The server's response has no '{name}'.");

    internal static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private ThreadSetCursor ParseCursor(string? token) =>
        ThreadSetCursor.TryParse(token, _anchor, out var cursor)
            ? cursor
            : throw new InvalidOperationException($"The server sent a cursor this client cannot read: '{token}'.");

    private Exception ToError(JsonElement data)
    {
        var code = TryProperty(data, "code", out var codeValue) ? codeValue.GetString() : null;
        var message = TryProperty(data, "message", out var messageValue) ? messageValue.GetString() : null;
        if (code == "CursorBeyondHead")
            return CursorConflict(message);
        return new InvalidOperationException(message ?? "The event stream failed.");
    }

    // The server's message is "Thread '<id>' cursor <n> is beyond head <m>."; the exception is rebuilt from it so the
    // reader sees the same type, thread and positions as in-process.
    private ThreadCursorConflictException CursorConflict(string? message)
    {
        var thread = _anchor;
        long cursor = 0, head = 0;
        if (message is not null)
        {
            const string threadMarker = "Thread '";
            const string cursorMarker = "' cursor ";
            const string headMarker = " is beyond head ";
            var threadStart = message.IndexOf(threadMarker, StringComparison.Ordinal);
            var cursorStart = message.IndexOf(cursorMarker, StringComparison.Ordinal);
            var headStart = message.IndexOf(headMarker, StringComparison.Ordinal);
            if (threadStart >= 0 && cursorStart > threadStart && headStart > cursorStart)
            {
                var threadId = message[(threadStart + threadMarker.Length)..cursorStart];
                thread = new ThreadKey(_anchor.SessionId, threadId);
                _ = long.TryParse(
                    message.AsSpan(cursorStart + cursorMarker.Length, headStart - cursorStart - cursorMarker.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out cursor);
                _ = long.TryParse(
                    message.AsSpan(headStart + headMarker.Length).TrimEnd('.'),
                    NumberStyles.None, CultureInfo.InvariantCulture, out head);
            }
        }
        return new ThreadCursorConflictException(thread, new ThreadJournalCursor(cursor), new ThreadJournalCursor(head));
    }

    internal static string HierarchyName(AgentEventHierarchy hierarchy) => hierarchy switch
    {
        AgentEventHierarchy.ExactThread => "exactThread",
        AgentEventHierarchy.DirectChildren => "directChildren",
        AgentEventHierarchy.ThreadAndDirectChildren => "threadAndDirectChildren",
        AgentEventHierarchy.Descendants => "descendants",
        AgentEventHierarchy.ThreadAndDescendants => "threadAndDescendants",
        _ => throw new ArgumentOutOfRangeException(nameof(hierarchy), hierarchy, "Unknown agent event hierarchy.")
    };
}
