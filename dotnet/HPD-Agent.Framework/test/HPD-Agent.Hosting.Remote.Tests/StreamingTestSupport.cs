using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Hosting.Remote.Tests;

/// <summary>Scripting and reading helpers shared by the streaming and request tests.</summary>
internal static class StreamingTestSupport
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    internal static UserMessagesInputEvent Say(string text, string? agentId = null, AgentRunConfig? runConfig = null, string? clientInputId = null) => new()
    {
        Messages = [new ChatMessage(ChatRole.User, text)],
        AgentId = agentId,
        ClientInputId = clientInputId,
        RunConfig = runConfig
    };

    internal static async Task<(string Session, string Thread)> NewThreadAsync(RemoteServerFixture server)
    {
        var session = (await server.Remote.Sessions.CreateSessionAsync()).Id;
        return (session, (await server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!);
    }

    /// <summary>Submits a user message through <paramref name="services"/> and waits until the thread is idle.</summary>
    internal static async Task RunTurnAsync(
        RemoteServerFixture server, HPDAgentHostingServices services, string session, string thread, string text = "hi")
    {
        var submitted = await services.Streaming.SubmitInputAsync(
            session, thread, services.Streaming.ApplyRouteScope(Say(text), session, thread));
        submitted.Status.Should().Be(AgentServiceStatus.Success, submitted.ErrorMessage);
        await server.WaitForIdleAsync(session, thread);
    }

    /// <summary>Reads deliveries until one satisfies <paramref name="until"/> (inclusive).</summary>
    internal static async Task<List<ThreadSetDelivery>> ReadUntilAsync(
        IThreadSetObservation observation,
        ThreadSetReadStart? start,
        Func<ThreadSetDelivery, bool> until)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var seen = new List<ThreadSetDelivery>();
        await foreach (var delivery in observation.ReadAsync(start, timeout.Token))
        {
            seen.Add(delivery);
            if (until(delivery))
                break;
        }
        return seen;
    }

    internal static bool IsFinished(ThreadSetDelivery delivery) => delivery.Delivery.Event is ThreadExecutionFinishedEvent;

    /// <summary>One delivery as a comparable line: type, sequence number, liveness, origin, route path and cursor.</summary>
    internal static string Shape(ThreadSetDelivery delivery, bool withCursor = true) =>
        $"{delivery.Delivery.Event.GetType().Name}|{delivery.Delivery.Event.ThreadSequenceNumber}|{delivery.IsLive}|" +
        $"{delivery.Delivery.Route.Origin.ThreadId}|{string.Join('>', delivery.Delivery.Route.Path.Select(static key => key.ThreadId))}|" +
        (withCursor ? delivery.Cursor.ToString() : "");

    internal static async Task<IThreadSetObservation> ObserveAsync(
        HPDAgentHostingServices services, string session, string thread,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread)
    {
        var opened = await services.Streaming.ObserveThreadEventsAsync(new ThreadKey(session, thread), hierarchy);
        opened.Status.Should().Be(AgentServiceStatus.Success);
        return opened.Value!;
    }
}
