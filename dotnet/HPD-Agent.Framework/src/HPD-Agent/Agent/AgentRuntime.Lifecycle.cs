using System.Threading.Channels;
using HPD.Agent.Middleware;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

// The runtime's own start and stop: the runtime start and stop hooks of the shared middleware run here, once.
public sealed partial class AgentRuntime
{
    private AgentRuntimeContext? _sharedRuntimeContext;
    private AgentMiddlewarePipeline? _sharedPipeline;
    private readonly CancellationTokenSource _runtimeCancellation = new();

    // Cancelled when disposal begins: inputs still waiting for a busy thread leave the line instead of starting once
    // another agent's drained turn frees it. Running turns drain as their agents stop.
    private readonly CancellationTokenSource _stopping = new();

    internal CancellationToken Stopping => _stopping.Token;

    internal async Task StartFeaturesAsync(CancellationToken cancellationToken)
    {
        foreach (var feature in _features)
            await feature.OnStartedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the runtime: runs the shared middleware's <c>BeforeStart</c> and <c>AfterStarted</c> hooks once, with a
    /// runtime context whose input runs through <see cref="RunAsync(AgentInputEvent, CancellationToken)"/>. Agents
    /// run only the turn hooks of the shared middleware.
    /// </summary>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var feature in _features)
        {
            await feature.OnBuildingAsync(new AgentRuntimeFeatureContext(this, feature), cancellationToken)
                .ConfigureAwait(false);
        }
        if (SharedMiddlewares.Count == 0)
            return;
        var pipeline = new AgentMiddlewarePipeline(SharedMiddlewares);
        var inbox = Channel.CreateUnbounded<AgentInputEvent>();
        var defaultConfig = DefaultAgentId is { } defaultId &&
            Catalog.CodeDefinitions.FirstOrDefault(definition => definition.Id == defaultId) is { Config: { } config }
                ? AgentConfigCopies.PortablePart(config)
                : new AgentConfig { Name = "runtime" };
        var context = new AgentRuntimeContext(
            DefaultAgentId ?? defaultConfig.Name,
            DefaultAgentId,
            defaultConfig,
            new AgentRuntimeOptions
            {
                AgentId = DefaultAgentId,
                SessionStore = SessionStore,
                SessionStoreOptions = SessionStoreOptions,
                EventComposition = EventComposition,
                AgentStore = AgentStore,
                DefinitionValidationLimits = ValidationLimits,
                RuntimeEventOwner = _eventCoordinator,
                ClientOverrides = ClientOverrides,
                Inputs = Inputs,
                RuntimeStopping = Stopping,
                Channels = ChannelRegistry,
                DefaultTransport = DefaultTransport
            },
            Services,
            _eventCoordinator,
            _structEvents,
            inbox.Writer,
            async (input, token) => await RunAsync(input, token).ConfigureAwait(false),
            () => Catalog.LiveAgents.Any(static agent => agent.IsRunning),
            _runtimeCancellation.Token,
            new AgentEventPublisher(SessionStore, _eventCoordinator, _eventContentArchiver),
            runConfig: RuntimeRunConfig,
            contentStore: ContentStore);
        _sharedPipeline = pipeline;
        _sharedRuntimeContext = context;

        try
        {
            var beforeStart = context.AsBeforeStart();
            await pipeline.ExecuteBeforeStartAsync(beforeStart, cancellationToken).ConfigureAwait(false);
            if (beforeStart.CancelStart)
                throw new InvalidOperationException(beforeStart.CancelReason ?? "Agent runtime start was cancelled by middleware.");
            context.MarkStarted();
            await pipeline.ExecuteAfterStartedAsync(context.AsAfterStarted(), cancellationToken).ConfigureAwait(false);
            context.SealRuntimeCapabilities();
        }
        catch (Exception exception)
        {
            // The shared middleware observes the failure through its error hooks, then stops as faulted.
            await MiddlewareErrorRouter.ReportAsync(
                CreateRuntimeErrorContext(context, cancellationToken),
                pipeline,
                exception,
                ErrorSource.Runtime,
                cancellationToken,
                context.RunConfig).ConfigureAwait(false);
            var failures = new List<Exception>();
            await StopSharedMiddlewareAsync(failures, RuntimeStopReason.Faulted, exception).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Runs the shared middleware's <c>OnChannelOpenedAsync</c> for a channel whose key was just stored. Each failure
    /// goes to their <c>OnErrorAsync</c> with <see cref="ErrorSource.Channel"/> and is logged; none is thrown.
    /// </summary>
    internal async Task RunChannelOpenedAsync(HPD.Agent.Channels.AgentChannel channel)
    {
        if (_sharedPipeline is not { } pipeline || _sharedRuntimeContext is not { } runtimeContext)
            return;
        IReadOnlyList<Exception> failures;
        try
        {
            failures = await pipeline.ExecuteOnChannelOpenedAsync(new ChannelOpenedContext(channel, Services), Stopping)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
            return;
        }
        foreach (var failure in failures)
        {
            _logger?.LogError(
                failure,
                "OnChannelOpenedAsync failed for channel '{ChannelKey}'; the channel proceeds.",
                channel.Key.ToString());
            await ReportSharedErrorAsync(failure, ErrorSource.Channel, "OnChannelOpenedAsync").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives a failure to the shared middleware's <c>OnErrorAsync</c> as coming from <paramref name="source"/>. A failure
    /// of the report itself is logged; nothing is thrown. A runtime without shared middleware does nothing.
    /// </summary>
    /// <param name="failure">What failed.</param>
    /// <param name="source">Where it failed.</param>
    /// <param name="hook">The hook that failed, for the log.</param>
    internal async Task ReportSharedErrorAsync(Exception failure, ErrorSource source, string hook)
    {
        if (_sharedPipeline is not { } pipeline || _sharedRuntimeContext is not { } runtimeContext)
            return;
        try
        {
            await MiddlewareErrorRouter.ReportAsync(
                CreateRuntimeErrorContext(runtimeContext, Stopping),
                pipeline,
                failure,
                source,
                Stopping,
                runtimeContext.RunConfig).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Reporting a {Hook} failure to OnErrorAsync failed.", hook);
        }
    }

    private AgentContext CreateRuntimeErrorContext(AgentRuntimeContext context, CancellationToken cancellationToken)
    {
        var conversationId = $"runtime:{context.RuntimeId}";
        return new AgentContext(
            agentName: context.AgentName,
            conversationId: conversationId,
            initialState: AgentLoopState.InitialSafe(
                messages: [],
                runId: Guid.NewGuid().ToString("N"),
                conversationId: conversationId,
                agentName: context.AgentName),
            eventCoordinator: _eventCoordinator,
            session: null,
            thread: null,
            cancellationToken: cancellationToken,
            threadEvents: context.ThreadEvents,
            services: Services,
            runtimeCapabilities: context.RuntimeCapabilities,
            agentId: context.AgentId,
            parentAgentStore: AgentStore,
            config: context.AgentConfig,
            runtimeOptions: context.RuntimeOptions,
            contentStore: ContentStore,
            structEvents: _structEvents);
    }

    /// <summary>Runs the shared middleware's stop hooks once and releases what they registered on the runtime context.</summary>
    private async ValueTask StopSharedMiddlewareAsync(
        List<Exception> failures,
        RuntimeStopReason reason = RuntimeStopReason.UserRequested,
        Exception? error = null)
    {
        if (_sharedPipeline is not { } pipeline || _sharedRuntimeContext is not { } context)
            return;
        _sharedRuntimeContext = null;
        // A runtime that failed to start skips the graceful stop phase.
        if (reason != RuntimeStopReason.Faulted)
        {
            try
            {
                await pipeline.ExecuteBeforeStopAsync(context.AsBeforeStop(reason), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) { failures.Add(ex); }
        }
        context.CompleteInputWriter();
        _runtimeCancellation.Cancel();
        context.MarkStopped();
        try
        {
            await pipeline.ExecuteAfterStoppedAsync(
                context.AsAfterStopped(reason, error), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { failures.Add(ex); }
        try { await context.DisposeRegisteredResourcesAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { failures.Add(ex); }
        _logger?.LogDebug("Agent runtime shared middleware stopped.");
    }
}
