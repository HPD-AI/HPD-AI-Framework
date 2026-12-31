using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

// Resuming the plans (execute_tool_graph run in the background) a restart found unfinished (048 9.10, 6.7c). The thread's operations are
// rehydrated from its journal as detached; a plan among them has its journals and its ledger in the agent's journal store, which is all
// it needs. Nothing runs until the thread is loaded again: that is when the operations are known.
internal sealed partial class Agent
{
    // A plan is resumed once per process, however often its thread is loaded.
    private readonly ConcurrentDictionary<string, byte> _resumedPlans = new(StringComparer.Ordinal);

    /// <summary>
    /// Resumes the plan operations of <paramref name="thread"/> that no process runs: each is given a scope of its own like the one it
    /// had (its context rebuilt from the session and thread, the agent's tool list as it is now, the original call as the parent of its
    /// steps), and its plan carries on from its journals. A plan the process stopped on purpose (interrupted) is left for an explicit resume.
    /// </summary>
    private async ValueTask ResumePlanOperationsAsync(Session session, Thread thread)
    {
        if (Config?.ToolGraph is null || RuntimeOptions.SessionStore is not { } sessions)
            return;
        foreach (var operation in _operationRegistry.LiveOperations())
        {
            var snapshot = operation.Snapshot;
            if (snapshot.SourceKind != AgentOperationSourceKind.LocalTool || snapshot.Name != ToolGraphTool.Name ||
                snapshot.ObservationStatus != AgentOperationObservationStatus.Detached ||
                snapshot.ProviderStatus is AgentOperationProviderStatus.Completed or AgentOperationProviderStatus.Failed or AgentOperationProviderStatus.Cancelled ||
                snapshot.Address.Thread.SessionId != thread.SessionId || snapshot.Address.Thread.ThreadId != thread.Id ||
                !_resumedPlans.TryAdd(snapshot.OperationId, 0))
                continue;
            try
            {
                await ResumePlanAsync(operation, session, thread, sessions).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await FailPlanOperationAsync(operation, "plan_resume_failed", $"The plan could not be resumed: {exception.Message}").ConfigureAwait(false);
            }
        }
    }

    private async ValueTask ResumePlanAsync(AgentOperation operation, Session session, Thread thread, ISessionStore sessions)
    {
        var operationId = operation.Snapshot.OperationId;
        var store = ToolGraphJournals.For(sessions);
        var ledger = await ToolGraphPlanLedger.OpenAsync(store, operationId).ConfigureAwait(false);
        if (ledger is null)
        {
            // The process stopped before the plan was recorded (its body was still checking it): there is nothing to carry on from.
            await FailPlanOperationAsync(operation, "plan_not_resumable", "The process stopped before the plan had started, so there is nothing to resume.").ConfigureAwait(false);
            return;
        }
        if (ledger.Interrupted)
            return;

        var record = ledger.Record;
        var runConfig = CaptureRunConfig(_runtimeContext?.RunConfig);
        operation.Snapshot.Limits?.ToContinue().ApplyTo(runConfig, Config?.Security);
        var cancellation = new CancellationTokenSource();
        var sessionState = MiddlewareState.LoadFromSession(session, _stateFactories);
        var threadState = MiddlewareState.LoadFromThread(thread, _stateFactories);
        var state = AgentLoopState.Initial(new List<ChatMessage>(), Guid.NewGuid().ToString("N"), Name, sessionState.Merge(threadState));
        var coordinator = GetActiveEventCoordinator();
        var clientLease = _clientSet?.AcquireBorrowedLease();
        AgentChatClientLease? chatLease = null;
        EnvironmentUse? environmentUse = null;
        try
        {
            if (runConfig.Clients.Chat?.Override is not null || runConfig.Clients.GetFamilyConfig(HPD.Agent.Providers.ProviderClientFamily.Chat) is not null || Config?.Clients.Chat?.Override is not null || _defaultChatClientHandle is not null)
            {
                chatLease = await _chatClientResolver.ResolveAsync(
                    new AgentChatClientResolutionRequest { AgentConfig = Config!, RunConfig = runConfig, BuilderDefault = _defaultChatClientHandle },
                    CancellationToken.None).ConfigureAwait(false);
            }
            var capabilities = new RuntimeCapabilityRegistry(_runtimeContext?.RuntimeCapabilities);
            var place = runConfig.Place = RunPlace.Of(runConfig, Config?.Environment);
            // Not for the thread: that its sandbox is a new one is for the agent's next turn to say.
            if (EnvironmentFor(place, runConfig) is { } environment)
                (environmentUse, _) = await environment.BindAsync(capabilities, thread: null, Config, NeedsOfEnvironment, runConfig, RuntimeOptions.RuntimeStopping).ConfigureAwait(false);
            capabilities.Set(new AgentCompanions(Runtime, Config!, runConfig));
            capabilities.Seal();
            var context = new AgentContext(
                agentName: _name,
                initialState: state,
                eventCoordinator: coordinator,
                threadEvents: CreateEventPublisher(sessions, coordinator),
                session: session,
                thread: thread,
                cancellationToken: cancellation.Token,
                effectiveChatClient: chatLease?.Handle,
                chatClientResolver: _chatClientResolver,
                services: _serviceProvider,
                runtimeCapabilities: capabilities,
                traceId: record.TraceId,
                threadExecutionId: record.ThreadExecutionId,
                agentId: AgentId,
                parentAgentMetadata: AgentMetadata,
                parentAgentStore: RuntimeOptions.AgentStore,
                config: Config,
                runtimeOptions: RuntimeOptions,
                clientSet: _clientSet,
                contentStore: _contentStore,
                structEvents: GetActiveStructEvents(),
                agentResources: _agentResources.Resources);
            context.GetInvocationScope();
            await EndStaleRequestsAsync(context, sessions, record).ConfigureAwait(false);
            var options = (runConfig.Clients.Chat?.MergeWith(_messageProcessor.DefaultOptions) ?? _messageProcessor.DefaultOptions)?.Clone() ?? new ChatOptions();
            // A function that must be opened first has the name of what opens it. A turn shows one of the two; the plan's steps are the functions.
            options.Tools = options.Tools?.Where(static tool =>
                tool.AdditionalProperties.GetValueOrDefault(HPDCapabilityMetadata.AdditionalPropertiesKey) is not
                    HPDCapabilityMetadata { Kind: HPDCapabilityKind.FunctionActivation }).ToList();
            var parent = new InvocationIdentity(record.InvocationId, record.IdentityExecutionId, null, record.ProviderCallId, record.GroupId, record.GroupOrder);
            var scope = new BodyInvocationScope(
                new InvocationCoordinator(_functionExecutionCore, _stateFactories, Config!.AgenticLoop), options, context, runConfig, parent, operationId, cancellation);
            var hostFunctions = Runtime.ToolGraphFunctions;

            await AgentLocalOperationScheduler.ResumeAsync(operation, async (_, token) =>
            {
                using var limits = RunLimits.Enter(runConfig);
                // Cancelling the operation cancels what the plan's steps wait for (an approval), as it does for a plan that was never stopped.
                using var cancelling = token.Register(static state => ((BodyInvocationScope)state!).CancelOperation(), scope);
                try
                {
                    return await ToolGraphResume.RunAsync(scope, ledger, hostFunctions, _operationRegistry, token).ConfigureAwait(false);
                }
                finally
                {
                    scope.EndOperation();
                    environmentUse?.Dispose();
                    if (chatLease is not null)
                        await chatLease.DisposeAsync().ConfigureAwait(false);
                    if (clientLease is not null)
                        await clientLease.DisposeAsync().ConfigureAwait(false);
                    cancellation.Dispose();
                }
            }, RuntimeOptions.RuntimeStopping).ConfigureAwait(false);
        }
        catch
        {
            environmentUse?.Dispose();
            if (chatLease is not null)
                await chatLease.DisposeAsync().ConfigureAwait(false);
            if (clientLease is not null)
                await clientLease.DisposeAsync().ConfigureAwait(false);
            cancellation.Dispose();
            throw;
        }
    }

    // An approval a step of the plan was waiting for when the process stopped is still open in the thread's journal, and no process holds its
    // waiter any more: it is ended, and the resumed plan asks again (a new request for the same call).
    private static async ValueTask EndStaleRequestsAsync(AgentContext context, ISessionStore sessions, ToolGraphPlanRecord record)
    {
        if (record.SessionId is null || record.ThreadId is null)
            return;
        var events = await sessions.CollectThreadEventsAsync(new ThreadKey(record.SessionId, record.ThreadId), CancellationToken.None).ConfigureAwait(false);
        if (events is null)
            return;
        foreach (var request in AgentRequestProjector.ProjectPending(events, record.ThreadExecutionId).OfType<PermissionRequestEvent>()
                     .Where(request => request.CallId.StartsWith(record.PlanId + ":", StringComparison.Ordinal)))
        {
            await context.PublishAsync(new AgentRequestTerminatedEvent(
                request.RequestId, request.SourceName, AgentRequestTerminalKind.Abandoned,
                "The process that asked stopped. The plan was resumed and asks again.", DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
    }

    private static async ValueTask FailPlanOperationAsync(AgentOperation operation, string code, string message)
    {
        while (true)
        {
            try
            {
                await operation.TransitionAsync(new AgentOperationTransition
                {
                    ProviderStatus = AgentOperationProviderStatus.Failed,
                    ObservationStatus = AgentOperationObservationStatus.Stopped,
                    Failure = new AgentOperationFailure(code, message),
                    ProviderDeduplicationKey = $"plan-not-resumed:{operation.Snapshot.OperationId}"
                }, operation.Snapshot.Version, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (AgentOperationVersionConflictException) { }
            catch (InvalidOperationException) { return; }
        }
    }
}
