using System.Text.Json;
using HPD.Agent.Serialization;
using HPD.Agent.AspNetCore.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
        var after = ReadCursor(context.Request, anchor);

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
        var deliveries = observation.ReadAsync(ThreadSetReadStart.After(after), reading.Token).GetAsyncEnumerator(reading.Token);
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
        catch (ThreadSetObservationFellBehindException)
        {
            // The client read too slowly. Closing the connection makes it reconnect from its last applied cursor,
            // and committed events are replayed from the journal.
            context.Abort();
        }
        catch
        {
            // Headers are already committed. Closing the connection is the protocol error signal;
            // clients reconnect from their last successfully applied cursor.
            context.Abort();
            throw;
        }
    }

    /// <summary>Reads the resume cursor from the <c>after</c> query parameter, else the <c>Last-Event-ID</c> header.</summary>
    private static ThreadSetCursor ReadCursor(HttpRequest request, ThreadKey? anchor)
    {
        var value = request.Query.TryGetValue("after", out var queryValue)
            ? queryValue.ToString()
            : request.Headers.TryGetValue("Last-Event-ID", out var headerValue)
                ? headerValue.ToString()
                : string.Empty;
        value = value.Trim();
        var parsed = anchor is { } key
            ? ThreadSetCursor.TryParse(value, key, out var cursor)
            : ThreadSetCursor.TryParse(value, out cursor);
        return parsed
            ? cursor!
            : throw new BadHttpRequestException("The event cursor is not a journal sequence number or cursor token.");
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
                $"id: {(anchor is { } key ? projectionContext.Cursor.ToString(key) : projectionContext.Cursor.ToString())}\n",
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
