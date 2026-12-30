using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

internal sealed partial class Agent
{
    /// <summary>
    /// Starts the model's first response to <paramref name="input"/> on <paramref name="thread"/> without running a turn
    /// (decision D20 (b)), and holds it for the turn that later runs the same input (see <see cref="ReplySpeculation"/>).
    /// The request is prepared as a turn prepares its first one, from the thread's committed history, the agent's options
    /// and run configuration and its tools; middleware hooks are not run (they run in the turn, and a hook that changes the
    /// request makes the turn drop the speculation). Null when the agent cannot answer this way: no session store, no such
    /// thread, or a realtime transport.
    /// </summary>
    internal async ValueTask<ReplySpeculation?> SpeculateReplyAsync(
        ThreadKey thread,
        UserMessagesInputEvent input,
        TimeSpan withdrawAfter,
        CancellationToken cancellationToken)
    {
        ThrowIfShutdownStarted();
        if (RuntimeOptions.SessionStore is not { } store || input.Messages.Count != 1)
            return null;
        if (await store.GetThreadAsync(thread, cancellationToken).ConfigureAwait(false) is null)
            return null;

        // The run configuration the turn would run with, captured as a turn captures it.
        var captured = CaptureInput(input);
        var runConfig = captured.RunConfig ?? new AgentRunConfig();
        if (ResolveModelTransport(runConfig) is not Middleware.AgentModelTransport.Chat)
            return null;

        var (_, loaded) = await LoadSessionAndThreadAsync(thread.SessionId, thread.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        var inputMessages = ((UserMessagesInputEvent)captured).Messages.ToList();
        var chatOptions = ResolveTurnChatOptions(runConfig);
        if (_capabilityCatalog is not null)
            await _capabilityCatalog.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var catalogLease = _capabilityCatalog?.Acquire();
        AgentChatClientLease? clientLease = null;
        try
        {
            var turn = await _messageProcessor.PrepareTurnAsync(
                loaded, inputMessages, chatOptions, Name, cancellationToken, catalogLease?.Snapshot.Functions)
                .ConfigureAwait(false);
            // The same tools a turn's request carries, result shapes included, so the turn can take this reply.
            var options = _modelFacingTools.Apply(
                ComposeFirstIterationOptions(turn with { CatalogLease = catalogLease }, runConfig), Config, runConfig);

            clientLease = await _chatClientResolver.ResolveAsync(
                new AgentChatClientResolutionRequest
                {
                    AgentConfig = Config ?? throw new InvalidOperationException("Agent configuration is not available."),
                    RunConfig = runConfig,
                    BuilderDefault = _defaultChatClientHandle
                },
                cancellationToken).ConfigureAwait(false);
            Providers.PromptCacheKeyChatClient.Set(options, clientLease.Client, thread.SessionId, thread.ThreadId);
            var messages = ModelHistory.Project(
                turn.MessagesForLLM,
                null,
                Config?.IncludeReasoningInModelHistory != false,
                ModelHistory.OriginOf(clientLease.Handle.ExecutionIdentity));

            var speculation = new ReplySpeculation(
                thread, inputMessages[0], messages, options.Clone(), clientLease.Handle.ExecutionIdentity);
            var speculations = Runtime.ReplySpeculations;
            speculations.Hold(speculation);
            speculation.WithdrawAfter(withdrawAfter, TimeProvider.System, speculations.Withdraw);
            var heldLease = clientLease;
            var heldCatalog = catalogLease;
            clientLease = null;
            catalogLease = null;
            _ = speculation.FillAsync(
                _agentTurn.RunAsync(messages, options, heldLease.Client, speculation.Token),
                async () =>
                {
                    await heldLease.DisposeAsync().ConfigureAwait(false);
                    if (heldCatalog is not null)
                        await heldCatalog.DisposeAsync().ConfigureAwait(false);
                });
            return speculation;
        }
        finally
        {
            if (clientLease is not null)
                await clientLease.DisposeAsync().ConfigureAwait(false);
            if (catalogLease is not null)
                await catalogLease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The chat options a turn starts from: the agent's chat client options, the run's, and instruction overrides.</summary>
    private ChatOptions? ResolveTurnChatOptions(AgentRunConfig? runConfig)
    {
        var baseDefaultOptions =
            (Config?.ResolveClientConfig(ProviderClientFamily.Chat) as ChatClientSettings)?.ToMicrosoftChatOptions();
        var chatOptions = runConfig?.Clients.Chat?.MergeWith(baseDefaultOptions) ?? baseDefaultOptions;
        return ApplySystemInstructionOverrides(chatOptions, runConfig);
    }

    /// <summary>
    /// A turn's options as its first iteration starts, before middleware: the prepared options with the turn's tool
    /// overlay (catalog, run tools) and the run's tool mode.
    /// </summary>
    private static ChatOptions ComposeFirstIterationOptions(PreparedTurn turn, AgentRunConfig? runConfig)
    {
        var overlay = AgentTurnCapabilityOverlay.Compose(
            turn.CatalogLease?.Snapshot,
            turn.Options?.Tools,
            runConfig?.RuntimeTools,
            runConfig?.Tools?.Additional);
        var options = turn.Options?.Clone() ?? new ChatOptions();
        options.Tools = overlay.Tools.ToArray();
        if ((runConfig?.Tools?.Mode ?? runConfig?.RuntimeToolMode) is { } toolMode)
            options.ToolMode = toolMode;
        return options;
    }
}
