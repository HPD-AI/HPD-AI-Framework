using System.Text.Json;
using HPD.Agent.Serialization;
using HPD.Agent.AspNetCore.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.AspNetCore.Streaming;

/// <summary>One transport-ready SSE event produced from a committed or live agent event.</summary>
/// <param name="EventName">The SSE event name.</param>
/// <param name="DataJson">Compact JSON or text written as the SSE data payload.</param>
public sealed record AgentSseProjection(string EventName, string DataJson);

/// <summary>Context supplied to a review- or product-specific SSE projector.</summary>
/// <param name="Delivery">The event and its route.</param>
/// <param name="EventCodec">The codec of the store the event was read from.</param>
/// <param name="IsLive">False for an event replayed from before the stream began; true for every later event.</param>
/// <param name="IsAnchorThread">Whether the event comes from the observed anchor thread itself.</param>
/// <param name="Cursor">The position after this event; written as the SSE id of a committed event.</param>
public sealed record AgentSseProjectionContext(
    AgentEventDelivery Delivery,
    AgentEventCodec EventCodec,
    bool IsLive,
    bool IsAnchorThread,
    ThreadSetCursor Cursor);

/// <summary>Projects one framework event into zero or one product-safe SSE event.</summary>
public delegate ValueTask<AgentSseProjection?> AgentSseProjector(
    AgentSseProjectionContext context,
    CancellationToken cancellationToken);

/// <summary>Writes an <see cref="IThreadSetObservation"/> as server-sent events.</summary>
/// <remarks>
/// Each committed event carries an SSE id: the <see cref="ThreadSetCursor"/> after it, a position per observed
/// thread, written relative to the anchor (<see cref="ThreadSetCursor.ToString(ThreadKey)"/>): the anchor's
/// sequence number while no other thread has a position, else the cursor's token. A client resumes with that id
/// in the <c>after</c> query parameter or the <c>Last-Event-ID</c> header. The raw overload writes the framework's delivery envelope;
/// <see cref="StreamProjectedEventsAsync"/> applies an application-owned projection.
/// <para><b>Start position.</b> <c>after=&lt;cursor&gt;</c> replays what follows the cursor, then follows live events.
/// <c>from=live</c> reads only events published after the stream opened: nothing is replayed. <c>from</c> and
/// <c>after</c> together are refused; a non-empty <c>Last-Event-ID</c> header (an automatic reconnect) takes
/// precedence over <c>from=live</c>, since it is a resume. With neither, the stream replays from the beginning.
/// Any other <c>from</c> value is refused. <see cref="TryReadStart"/> validates these before a response begins.</para>
/// <para><b>Wire format.</b> The response is <c>text/event-stream</c>. It opens with the comment <c>: connected</c>
/// and sends <c>: heartbeat</c> comments while idle. Each projected event is
/// <c>[id: &lt;cursor&gt;\n]event: &lt;name&gt;\ndata: &lt;json&gt;\n\n</c>; <c>id:</c> is written only for a committed event
/// (one with a thread sequence number), never for a live-only chunk; the raw handler names events
/// <c>agent-event</c> (replayed) and <c>live-agent-event</c> (live).</para>
/// <para><b>Terminal events.</b> When reading ends abnormally after the stream began, the handler writes one
/// terminal event, with no <c>id:</c>, and then ends the response normally (it does not abort the connection):</para>
/// <list type="bullet">
/// <item><description><c>event: fell-behind</c>, <c>data: {"cursor":"&lt;cursor&gt;"}</c>. The reader was too slow.
/// <c>cursor</c> is the position after the last event read, in the same form as an <c>id:</c>, valid as <c>after</c>.
/// Reconnect with <c>after=&lt;cursor&gt;</c>; committed events are replayed, live-only chunks are not.</description></item>
/// <item><description><c>event: error</c>, <c>data: {"code":"&lt;code&gt;","message":"&lt;text&gt;"}</c>. Reading failed.
/// <c>code</c> is <c>CursorBeyondHead</c> when the requested cursor is past a thread's journal head (do not retry with
/// the same cursor), or <c>StreamFailed</c> for any other failure (the message is generic).</description></item>
/// </list>
/// <para>A stream that ends with neither event ended because the client disconnected or the host is stopping.</para>
/// </remarks>
public static class SseEventHandler
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>Streams the framework's full event delivery envelope.</summary>
    public static Task StreamEventsAsync(
        HttpContext context,
        IThreadSetObservation observation,
        CancellationToken cancellationToken)
        => StreamProjectedEventsAsync(
            context,
            observation,
            static (projectionContext, _) => ValueTask.FromResult<AgentSseProjection?>(
                new AgentSseProjection(
                    projectionContext.IsLive ? "live-agent-event" : "agent-event",
                    SerializeDelivery(
                        projectionContext.EventCodec,
                        projectionContext.Delivery))),
            cancellationToken);

    /// <summary>
    /// Streams zero or one application-projected SSE event for every framework event, resuming from the request's
    /// cursor.
    /// </summary>
    public static async Task StreamProjectedEventsAsync(
        HttpContext context,
        IThreadSetObservation observation,
        AgentSseProjector projector,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(projector);

        var applicationLifetime = context.RequestServices is { } services
            ? services.GetService<IHostApplicationLifetime>()
            : null;
        using var streamLifetime = applicationLifetime is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                applicationLifetime.ApplicationStopping);
        var streamCancellationToken = streamLifetime.Token;

        var anchor = observation.Scope.Anchor;
        if (!TryReadStart(context.Request, anchor, out var start, out var startProblem))
            throw new BadHttpRequestException(startProblem!.Value.Message);

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";
        await context.Response.WriteAsync(
            ": connected\n\n",
            streamCancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(
            streamCancellationToken).ConfigureAwait(false);

        // The reader's own token stops a pending read before the reader is disposed.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(streamCancellationToken);
        var deliveries = observation.ReadAsync(start, reading.Token).GetAsyncEnumerator(reading.Token);
        Task<bool>? next = null;
        try
        {
            try
            {
                while (true)
                {
                    next = deliveries.MoveNextAsync().AsTask();
                    if (!next.IsCompleted)
                    {
                        // Flush what was written before waiting, and keep the connection alive while idle.
                        await context.Response.Body.FlushAsync(
                            streamCancellationToken).ConfigureAwait(false);
                        while (await Task.WhenAny(
                                   next,
                                   Task.Delay(HeartbeatInterval, streamCancellationToken)).ConfigureAwait(false) != next)
                        {
                            await context.Response.WriteAsync(
                                ": heartbeat\n\n",
                                streamCancellationToken).ConfigureAwait(false);
                            await context.Response.Body.FlushAsync(
                                streamCancellationToken).ConfigureAwait(false);
                        }
                    }

                    var more = await next.ConfigureAwait(false);
                    next = null;
                    if (!more)
                        return;
                    var item = deliveries.Current;
                    await ProjectAndWriteAsync(
                        context,
                        projector,
                        anchor,
                        new AgentSseProjectionContext(
                            item.Delivery,
                            observation.EventCodec,
                            item.IsLive,
                            item.Delivery.Route.Origin == anchor,
                            item.Cursor),
                        streamCancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                await reading.CancelAsync().ConfigureAwait(false);
                if (next is not null)
                {
                    try
                    {
                        await next.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The abandoned read's outcome no longer matters.
                    }
                }
                await deliveries.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (streamCancellationToken.IsCancellationRequested)
        {
            // The client disconnected or the host began graceful shutdown.
        }
        catch (ThreadSetObservationFellBehindException ex)
        {
            // The client read too slowly. A typed terminal event tells it where to resume: committed events are
            // replayed from the journal after the cursor.
            await TryWriteTerminalAsync(
                context, "fell-behind",
                WriteJson(writer => writer.WriteString("cursor", FormatCursor(ex.Cursor, anchor))),
                streamCancellationToken).ConfigureAwait(false);
        }
        catch (ThreadCursorConflictException ex)
        {
            await TryWriteTerminalAsync(
                context, "error",
                WriteJson(writer =>
                {
                    writer.WriteString("code", "CursorBeyondHead");
                    writer.WriteString("message", ex.Message);
                }),
                streamCancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Headers are already committed: tell the client in-band, and end the response normally.
            context.RequestServices?.GetService<ILoggerFactory>()
                ?.CreateLogger("HPD.Agent.AspNetCore.Streaming.SseEventHandler")
                .LogError(ex, "The event stream failed.");
            await TryWriteTerminalAsync(
                context, "error",
                WriteJson(writer =>
                {
                    writer.WriteString("code", "StreamFailed");
                    writer.WriteString("message", "The event stream failed.");
                }),
                streamCancellationToken).ConfigureAwait(false);
        }
    }

    private static string FormatCursor(ThreadSetCursor cursor, ThreadKey? anchor) =>
        anchor is { } key ? cursor.ToString(key) : cursor.ToString();

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Writes a terminal event; a client that is already gone is not an error.</summary>
    private static async Task TryWriteTerminalAsync(
        HttpContext context, string eventName, string dataJson, CancellationToken cancellationToken)
    {
        try
        {
            await context.Response.WriteAsync($"event: {eventName}\ndata: {dataJson}\n\n", cancellationToken)
                .ConfigureAwait(false);
            await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection is closed; there is nobody to tell.
        }
    }

    /// <summary>
    /// Reads where a stream starts from the request: <c>from=live</c>, else the <c>after</c> query parameter, else the
    /// <c>Last-Event-ID</c> header, else the beginning. Call it before a response begins to refuse a bad request.
    /// </summary>
    /// <param name="request">The stream request.</param>
    /// <param name="anchor">The observed anchor thread, which cursors are written relative to.</param>
    /// <param name="start">The start position when the request is valid.</param>
    /// <param name="problem">The refusal's code (<c>InvalidStreamStart</c> or <c>InvalidCursor</c>) and message otherwise.</param>
    public static bool TryReadStart(
        HttpRequest request,
        ThreadKey? anchor,
        out ThreadSetReadStart start,
        out (string Code, string Message)? problem)
    {
        ArgumentNullException.ThrowIfNull(request);
        start = ThreadSetReadStart.Beginning;
        problem = null;
        var hasAfter = request.Query.TryGetValue("after", out var afterValue);
        var hasHeader = request.Headers.TryGetValue("Last-Event-ID", out var headerValue) &&
            !string.IsNullOrWhiteSpace(headerValue.ToString());
        if (request.Query.TryGetValue("from", out var fromValue))
        {
            var from = fromValue.ToString().Trim();
            if (!from.Equals("live", StringComparison.OrdinalIgnoreCase))
            {
                problem = ("InvalidStreamStart", $"Unknown stream start '{from}'. The only supported value is 'live'.");
                return false;
            }
            if (hasAfter)
            {
                problem = ("InvalidStreamStart", "'from' and 'after' cannot be used together.");
                return false;
            }
            if (!hasHeader)
            {
                start = ThreadSetReadStart.Live;
                return true;
            }
        }

        var value = (hasAfter ? afterValue.ToString() : hasHeader ? headerValue.ToString() : string.Empty).Trim();
        var parsed = anchor is { } key
            ? ThreadSetCursor.TryParse(value, key, out var cursor)
            : ThreadSetCursor.TryParse(value, out cursor);
        if (!parsed)
        {
            problem = ("InvalidCursor", "The event cursor is not a journal sequence number or cursor token.");
            return false;
        }
        start = ThreadSetReadStart.After(cursor!);
        return true;
    }

    private static async Task ProjectAndWriteAsync(
        HttpContext context,
        AgentSseProjector projector,
        ThreadKey? anchor,
        AgentSseProjectionContext projectionContext,
        CancellationToken cancellationToken)
    {
        var projection = await projector(projectionContext, cancellationToken).ConfigureAwait(false);
        if (projection is null)
            return;

        ValidateProjection(projection);
        if (projectionContext.Delivery.Event.ThreadSequenceNumber > 0)
        {
            await context.Response.WriteAsync(
                $"id: {FormatCursor(projectionContext.Cursor, anchor)}\n",
                cancellationToken).ConfigureAwait(false);
        }

        await context.Response.WriteAsync(
            $"event: {projection.EventName}\n",
            cancellationToken).ConfigureAwait(false);
        var normalized = projection.DataJson
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            await context.Response.WriteAsync(
                $"data: {line}\n",
                cancellationToken).ConfigureAwait(false);
        }
        await context.Response.WriteAsync(
            "\n",
            cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateProjection(AgentSseProjection projection)
    {
        if (string.IsNullOrWhiteSpace(projection.EventName) ||
            projection.EventName.Any(static character =>
                character is '\r' or '\n' or ':'))
        {
            throw new InvalidOperationException(
                "The projected SSE event name is invalid.");
        }
    }

    private static string SerializeDelivery(
        AgentEventCodec codec,
        AgentEventDelivery delivery)
    {
        var eventJson = codec.Serialize(delivery.Event);
        var routeJson = JsonSerializer.Serialize(
            delivery.Route,
            HPDAgentAspNetCoreJsonSerializerContext.Default.AgentEventRoute);
        return $"{{\"event\":{eventJson},\"route\":{routeJson}}}";
    }
}
