using Microsoft.Extensions.AI;
using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using HPD.Agent.Providers;
using HPD.Agent.StructuredOutput;
using HPD.Events;
using HPD.Events.Struct;
using ClientToolOperationOutcomeEvent = HPD.Agent.ClientTools.ClientToolOperationOutcomeEvent;
using IClientToolOperationRegistry = HPD.Agent.ClientTools.IClientToolOperationRegistry;

namespace HPD.Agent;

// Runtime start, stop, and disposal.
internal sealed partial class Agent
{
    /// <summary>
    /// Starts the agent's continuous runtime input loop.
    /// </summary>
    internal async Task StartAsync(AgentRunConfig? runConfig = null, CancellationToken cancellationToken = default)
    {
        ThrowIfShutdownStarted();
        cancellationToken.ThrowIfCancellationRequested();

        Middleware.AgentRuntimeContext runtimeContext;
        HPD.Events.IEventCoordinator runtimeCoordinator;
        IAgentEventPublisher? runtimeThreadEvents;
        StructEventHub runtimeStructEvents;
        CancellationTokenSource runtimeCts;
        Channel<AgentInputEvent> runtimeInbox;
        AgentWorkScheduler? runtimeWorkScheduler;
        AgentNotificationDispatcher runtimeNotificationDispatcher;

        lock (_runtimeLock)
        {
            if (_runtimeStarting || (!_runtimeStopping && _runtimeLoopTask is { IsCompleted: false }))
            {
                _runtimeNotificationDispatcher?.UpdateRunConfig(
                    AgentRunConfigSnapshot.Capture(runConfig, _chatClientResolver.Composition),
                    null);
                return;
            }

            _runtimeStarting = true;
            _runtimeCts?.Dispose();
            runtimeCts = new CancellationTokenSource();
            runtimeCoordinator = _eventCoordinator.CreateChild(HPD.Events.EventChildOwnership.InheritOwner);
            AgentEventRoutes.AttachCoordinator(runtimeCoordinator, _eventCoordinator);
            runtimeThreadEvents = RuntimeOptions.SessionStore is { } store
                ? CreateEventPublisher(store, runtimeCoordinator)
                : null;
            runtimeStructEvents = new StructEventHub();
            runtimeInbox = Channel.CreateUnbounded<AgentInputEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
            runtimeWorkScheduler = new AgentWorkScheduler(_runtimeLock, runtimeInbox.Writer);
            runtimeContext = new Middleware.AgentRuntimeContext(
                _name,
                AgentId,
                Config ?? throw new InvalidOperationException("Agent configuration is not available."),
                RuntimeOptions,
                _serviceProvider,
                runtimeCoordinator,
                runtimeStructEvents,
                runtimeInbox.Writer,
                async (runtimeInput, ct) =>
                {
                    var registration = _inputDispatcher.GetRegistration(runtimeInput.GetType());
                    if (registration.RoutingClass == AgentInputRoutingClass.Work)
                    {
                        using var receipt = await SubmitRuntimeInputAsync(runtimeInput, ct).ConfigureAwait(false);
                        _ = await receipt.Completion.ConfigureAwait(false);
                    }
                    else
                    {
                        _ = await RunCapturedInputAsync(runtimeInput, ct).ConfigureAwait(false);
                    }
                },
                HasActiveRuntimeInputs,
                runtimeCts.Token,
                runtimeThreadEvents,
                _clientSet,
                runConfig,
                _contentStore);
            runtimeContext.RuntimeCapabilities.Set<IToolInvocationScope>(
                new RuntimeToolInvocationScope(
                    _name,
                    _serviceProvider,
                    Config,
                    _chatClientResolver,
                    _defaultChatClientHandle,
                    _messageProcessor,
                    new InvocationCoordinator(_functionExecutionCore, _stateFactories, Config.AgenticLoop),
                    runtimeContext,
                    runtimeCoordinator,
                    new InvocationScope(Config.AgenticLoop?.MaxParallelFunctions
                        ?? System.Environment.ProcessorCount * 4)));
            runtimeContext.RuntimeCapabilities.Set(_operationRegistry);
            runtimeContext.RuntimeCapabilities.Set<IClientToolOperationRegistry>(runtimeContext);
            runtimeNotificationDispatcher = new AgentNotificationDispatcher(
                _eventCoordinator,
                runtimeThreadEvents,
                new RuntimeNotificationTarget(this, runtimeWorkScheduler),
                AgentRunConfigSnapshot.Capture(runConfig, _chatClientResolver.Composition),
                null);
            AgentOperationNotificationAdapter.Attach(_eventCoordinator, runtimeNotificationDispatcher);
            // Hook contexts reach the same dispatcher (HookContext.NotifyAsync).
            runtimeContext.RuntimeCapabilities.Set(runtimeNotificationDispatcher);

            _runtimeCts = runtimeCts;
            _runtimeEventCoordinator = runtimeCoordinator;
            _runtimeStructEvents = runtimeStructEvents;
            _runtimeContext = runtimeContext;
            _runtimeWorkScheduler = runtimeWorkScheduler;
            _runtimeNotificationDispatcher = runtimeNotificationDispatcher;
            _runtimeInbox = null;
            _runtimeStopping = false;
        }

        try
        {
            var beforeStart = runtimeContext.AsBeforeStart();
            await _middlewarePipeline.ExecuteBeforeStartAsync(beforeStart, cancellationToken).ConfigureAwait(false);

            if (beforeStart.CancelStart)
            {
                throw new InvalidOperationException(
                    beforeStart.CancelReason ?? "Agent runtime start was cancelled by middleware.");
            }

            Task runtimeLoopTask;
            lock (_runtimeLock)
            {
                _runtimeInbox = runtimeInbox;
                runtimeLoopTask = Task.Run(
                    () => RunRuntimeLoopAsync(runtimeInbox.Reader, runtimeCoordinator, runtimeCts.Token),
                    CancellationToken.None);
                _runtimeLoopTask = runtimeLoopTask;
            }

            runtimeContext.MarkStarted();

            await _middlewarePipeline.ExecuteAfterStartedAsync(
                runtimeContext.AsAfterStarted(),
                cancellationToken).ConfigureAwait(false);

            runtimeContext.SealRuntimeCapabilities();

            lock (_runtimeLock)
            {
                if (ReferenceEquals(_runtimeContext, runtimeContext))
                    _runtimeStarting = false;
            }
            await ReconcileRestoredGoalsOnStartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ReportRuntimeMiddlewareErrorAsync(
                runtimeContext,
                ex,
                cancellationToken).ConfigureAwait(false);
            await StopRuntimeAsync(
                runtimeContext,
                runtimeCoordinator,
                runtimeStructEvents,
                runtimeCts,
                RuntimeStopReason.Faulted,
                runBeforeStop: false,
                cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops accepting new runtime inputs and drains queued work.
    /// </summary>
    internal async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Middleware.AgentRuntimeContext? runtimeContext;
        HPD.Events.IEventCoordinator? runtimeCoordinator;
        StructEventHub? runtimeStructEvents;
        CancellationTokenSource? runtimeCts;

        lock (_runtimeLock)
        {
            runtimeContext = _runtimeContext;
            runtimeCoordinator = _runtimeEventCoordinator;
            runtimeStructEvents = _runtimeStructEvents;
            runtimeCts = _runtimeCts;

            if (_runtimeStopping || runtimeContext == null || runtimeCoordinator == null || runtimeStructEvents == null || runtimeCts == null)
                return;

            _runtimeStopping = true;
        }

        await StopRuntimeAsync(
            runtimeContext,
            runtimeCoordinator,
            runtimeStructEvents,
            runtimeCts,
            RuntimeStopReason.UserRequested,
            runBeforeStop: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously stops accepted work and releases observers, transports, capability
    /// revisions, providers, event infrastructure, and owned clients in dependency order.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }
}
