using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What the computer harness keeps for one agent: the functions it is offered. It also shows the desktop to the agent between its steps. What
/// agents share on a desktop is the desktop's (<see cref="DesktopConnection"/>), so stopping an agent stops nothing there. No two elements ever
/// get the same ref number, whichever desktop, agent or run they are from, as far as a model can still see the first (<see cref="RefNumbers"/>).
/// </summary>
/// <remarks>
/// <see cref="ComputerToolHarness"/> declares it as its agent resource, so registering the harness is all it takes: HPD creates one per built
/// agent and runs its lifecycle hooks with the agent's.
/// </remarks>
[ToolHarnessAgentResource(typeof(ComputerDesktops))]
internal sealed class ComputerDesktops(RefNumbers numbers) : IAgentMiddleware
{
    public ComputerDesktops() : this(RefNumbers.Shared) { }

    private readonly RefNumbers _numbers = numbers;

    /// <summary>The functions this agent has, by its definition.</summary>
    internal OfferedTools Offered { get; private set; } = OfferedTools.All;

    /// <summary>
    /// New refs are numbered past the last number saved with the session, and skip every ref the conversation shows. The conversation covers a run that ended before it could save; the saved number covers old results the
    /// conversation no longer shows but the model can still open.
    /// </summary>
    public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Offered = ComputerHarnessConfig.Offered(context.AgentConfig);
        if (context.Options?.Tools is { } tools) HideLooking(tools, Offered);
        if (context.GetMiddlewareState<ComputerRefState>() is { } saved) _numbers.Past(saved.Windows, saved.Elements);
        Seen(context.Messages);
        var now = new ComputerRefState { Windows = _numbers.Windows, Elements = _numbers.Elements };
        if (now != (context.GetMiddlewareState<ComputerRefState>() ?? new())) context.UpdateMiddlewareState<ComputerRefState>(_ => now);
        if (await ListeningAsync(context, cancellationToken).ConfigureAwait(false) is not var (a11y, conversation)) return;
        if (conversation.Watch is { } last) await last.DisposeAsync().ConfigureAwait(false);
        conversation.Watch = DesktopWatch.Start(a11y, conversation, conversation.Notes!.Value.Awareness, conversation.Notes.Value.Options);
    }

    /// <summary>
    /// With automatic views the agent looks by acting: Observe and Capture are left out of what the model is offered, unless
    /// the definition asks for them.
    /// </summary>
    internal static void HideLooking(IList<Microsoft.Extensions.AI.AITool> tools, OfferedTools offered)
    {
        for (var i = tools.Count - 1; i >= 0; i--)
            if (tools[i] is { } tool && (tool.Name is nameof(ComputerToolHarness.Observe) && !offered.Observe || tool.Name is nameof(ComputerToolHarness.Capture) && !offered.Capture)
                && tool.AdditionalProperties.TryGetValue("ToolHarnessName", out var owner) && owner is nameof(ComputerToolHarness))
                tools.RemoveAt(i);
    }

    /// <summary>
    /// Tells the model what changed on the desktop since it was last shown it. Here, and not before the next model call: what a
    /// call is given is collected before those hooks run. Not after the model's last answer either: it would start it again.
    /// </summary>
    public async Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await ComputerView.OpenAsync(this, context, cancellationToken).ConfigureAwait(false);
        if (await ListeningAsync(context, cancellationToken).ConfigureAwait(false) is not var (a11y, conversation)) return;
        var watch = conversation.Watch;
        conversation.Watch = null;
        if (watch is not null) await watch.DisposeAsync().ConfigureAwait(false);
        if (context.ToolResults.Count == 0) return;
        var (awareness, options) = conversation.Notes!.Value;
        string? note;
        try { note = await DesktopNotes.ComposeAsync(a11y, conversation, awareness, options, watch, cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return; /* the helper went: the next call says so */ }
        if (note is not null)
            await context.NotifyAsync(AgentNotificationSource.ForHarness("computer", "desktop"), new ToolResultPayload(Text: note),
                new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn }).ConfigureAwait(false);
    }

    /// <summary>Puts the picture an Act answer brings beside its text.</summary>
    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Exception is null && context.ResultMetadata.TryGet<IReadOnlyList<Microsoft.Extensions.AI.AIContent>>(ComputerView.Parts, out var parts)) context.Result = parts;
        return Task.CompletedTask;
    }

    /// <summary>The desktop and this conversation's record of it, when the conversation has used it and is to hear of its changes. Starts nothing.</summary>
    private static async ValueTask<(IAccessibilityBackend A11y, ObserveState Conversation)?> ListeningAsync(HookContext context, CancellationToken ct)
    {
        if (!context.RuntimeCapabilities.TryGet<IAgentEnvironmentAccess>(out var access) || (access.Desktop?.Opened ?? access.Desktop?.Running) is not { } desktop) return null;
        DesktopConnection connection;
        try { connection = await DesktopConnection.OfAsync(desktop, context.Services, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return null; /* it just closed, or cannot be reached: the next call says so */ }
        if (connection.Running?.Accessibility is not { } a11y) return null;
        var conversation = connection.Conversation(new(context.SessionId, context.ThreadId, context.AgentId));
        return conversation.Notes is { Awareness: not DesktopAwareness.Off } ? (a11y, conversation) : null;
    }

    internal void Seen(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages)
    {
        var (windows, elements) = SeenRefs.In(messages);
        _numbers.Skip(windows, elements);
    }
}
