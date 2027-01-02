using System.Text.Json;
using HPD.Agent.ToolHarness.Coding.Debugging.Protocol;
using HPD.Agent.ToolHarness.Coding.Debugging.Protocol.Generated;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

/// <summary>
/// Starts one DAP protocol session from an activated execution. The boundary keeps
/// reservation and resource-ownership behavior independently verifiable.
/// </summary>
internal interface IDebugProtocolSessionStarter
{
    ValueTask<DebugSession> StartAsync(
        DebugSessionTree tree,
        string sessionId,
        string? parentSessionId,
        DebugAdapterStartPlan adapterPlan,
        JsonElement? restartData,
        DebugDesiredBreakpointSnapshot breakpoints,
        DebugInitialBreakpointPolicy breakpointPolicy,
        DebugExecutionStartRequest request,
        CancellationToken lifetime,
        Action<DebugSession, DebugSessionTree, DebugConfigurationCoordinator,
            DebugExecutionStartRequest> registerHandlers,
        Func<DebugSession, DebugSessionTree, DebugOutputEventCoalescer> createOutputEvents,
        Func<DebugSession, DebugSessionTree, DebugProgressEventCoalescer> createProgressEvents,
        CancellationToken cancellationToken);
}

/// <summary>
/// Starts one DAP protocol session from an already-activated adapter start plan.
/// </summary>
internal sealed class DebugProtocolSessionStarter(
    DebugProtocolTransportFactory transportFactory,
    DebugInitializePolicy initializePolicy) : IDebugProtocolSessionStarter
{
    public async ValueTask<DebugSession> StartAsync(
        DebugSessionTree tree,
        string sessionId,
        string? parentSessionId,
        DebugAdapterStartPlan adapterPlan,
        JsonElement? restartData,
        DebugDesiredBreakpointSnapshot breakpoints,
        DebugInitialBreakpointPolicy breakpointPolicy,
        DebugExecutionStartRequest request,
        CancellationToken lifetime,
        Action<DebugSession, DebugSessionTree, DebugConfigurationCoordinator,
            DebugExecutionStartRequest> registerHandlers,
        Func<DebugSession, DebugSessionTree, DebugOutputEventCoalescer> createOutputEvents,
        Func<DebugSession, DebugSessionTree, DebugProgressEventCoalescer> createProgressEvents,
        CancellationToken cancellationToken)
    {
        IDebugProtocolTransport? transport = null;
        DebugSession? session = null;
        var phase = "transport";
        try
        {
            transport = await transportFactory.CreateAsync(adapterPlan, cancellationToken)
                .ConfigureAwait(false);
            session = new DebugSession
            {
                SessionId = sessionId,
                RootSessionId = tree.RootSessionId,
                ParentSessionId = parentSessionId,
                Workspace = request.Runtime.Workspace ??
                    throw new InvalidOperationException(
                        "A debug session requires a workspace binding."),
                AdapterStartMethod = adapterPlan.Method,
                Protocol = new DebugProtocolClient(transport, new DebugProtocolClientOptions
                {
                    HostTraceSink = request.HostTraceSink
                }),
                AdapterPlan = adapterPlan
            };
            phase = "initialize";
            if (request.EventPublisher is not null)
            {
                session.OutputEvents = createOutputEvents(session, tree);
                session.ProgressEvents = createProgressEvents(session, tree);
            }
            transport = null;
            session.State.Transition(DebugSessionStatus.Initializing);
            var order = new StartOrder { BreakpointsFirst = adapterPlan.StartsAtOnce };
            var coordinator = new DebugConfigurationCoordinator(
                ct => ConfigureAsync(session, breakpoints, adapterPlan.EntryFunction, breakpointPolicy, order, ct), lifetime);
            registerHandlers(session, tree, coordinator, request);

            try
            {
                session.Capabilities = await session.Protocol.InitializeAsync(
                    initializePolicy.Create(adapterPlan.AdapterId, request.InitializeFeatures),
                    cancellationToken).ConfigureAwait(false);
                order.Initialized.TrySetResult();
            }
            finally
            {
                order.Initialized.TrySetCanceled(CancellationToken.None);
            }
            session.State.Transition(DebugSessionStatus.Configuring);
            var attaches = adapterPlan.AttachesToStart || adapterPlan.Method == DebugAdapterStartMethod.Attach;
            phase = attaches
                ? "attach"
                : "launch";
            var startTask = coordinator.RunLaunchAsync(async ct =>
            {
                if (order.BreakpointsFirst)
                    await order.Set.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                Task start = attaches
                    ? session.Protocol.SendAsync(
                        DebugProtocolDescriptors.AttachRequest,
                        DebugProtocolArgumentComposer.Attach(adapterPlan.Arguments, restartData),
                        ct,
                        TimeSpan.FromSeconds(30)).AsTask()
                    : session.Protocol.SendAsync(
                        DebugProtocolDescriptors.LaunchRequest,
                        DebugProtocolArgumentComposer.Launch(
                            adapterPlan.Arguments, noDebug: false, restartData),
                        ct,
                        TimeSpan.FromSeconds(30)).AsTask();
                order.Asked.TrySetResult();
                await start.ConfigureAwait(false);
            }, cancellationToken);
            await coordinator.AwaitStartBoundaryAsync(cancellationToken).ConfigureAwait(false);
            await startTask.ConfigureAwait(false);
            phase = "configuration";
            session.State.ObserveConfigured();

            tree.AddSession(session);
            if (parentSessionId is not null &&
                tree.Sessions.TryGetValue(parentSessionId, out var parent))
            {
                parent.ChildSessionIds.TryAdd(sessionId, 0);
                tree.ActivateSession(sessionId);
            }
            return session;
        }
        catch (Exception exception)
        {
            if (session is not null)
            {
                var diagnostics = session.Protocol.AdapterDiagnostics;
                if (exception is DebugAdapterRequestException adapterFailure)
                {
                    diagnostics = diagnostics with
                    {
                        AdapterError = adapterFailure.Error.ResponseMessage ??
                            adapterFailure.Error.Format
                    };
                }
                await session.DisposeAsync().ConfigureAwait(false);
                if (exception is OperationCanceledException or
                    DebugStartPlanningException or
                    DebugExceptionBreakpointValidationException)
                    throw;
                throw new DebugAdapterStartException(
                    adapterPlan.AdapterId, phase, diagnostics, exception);
            }
            if (transport is not null)
                await transport.DisposeAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException)
                throw;
            throw new DebugAdapterStartException(
                adapterPlan.AdapterId,
                phase,
                new DebugAdapterDiagnosticSnapshot(string.Empty, 0, 0, null),
                exception);
        }
    }

    private static async Task ConfigureAsync(
        DebugSession session,
        DebugDesiredBreakpointSnapshot breakpoints,
        string? entryFunction,
        DebugInitialBreakpointPolicy breakpointPolicy,
        StartOrder order,
        CancellationToken cancellationToken)
    {
        try
        {
            // An adapter says that it is ready for breakpoints right behind its answer to the first request, which may not have been taken in yet.
            await order.Initialized.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            // It may say so before it was told what to start, and refuse them until then.
            if (!order.BreakpointsFirst)
                await order.Asked.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await DebugBreakpointProtocolApplier.ApplyAllAsync(
                session, breakpoints, cancellationToken, entryFunction).ConfigureAwait(false);
            EnsureBreakpointPolicy(
                breakpointPolicy,
                session.AdapterBreakpoints.Snapshot);
        }
        catch (Exception exception)
        {
            order.Set.TrySetException(exception);
            throw;
        }

        if (order.BreakpointsFirst)
        {
            order.Set.TrySetResult();
            await order.Asked.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (session.Capabilities?.SupportsConfigurationDoneRequest != true) return;
        try
        {
            await session.Protocol.SendAsync(
                DebugProtocolDescriptors.ConfigurationDoneRequest,
                new ConfigurationDoneArguments(),
                cancellationToken,
                // Some start the program only now, and the first start of a debugger takes long.
                TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (DebugAdapterRequestException exception)
            when (order.BreakpointsFirst && exception.Error.ResponseMessage == "notStopped")
        {
            // The program already runs, with its breakpoints: an adapter that starts at once was not waiting for this.
        }
    }

    /// <summary>The start is asked for, then come the breakpoints; or, for an adapter that starts at once, the other way round.</summary>
    private sealed class StartOrder
    {
        internal required bool BreakpointsFirst { get; init; }
        internal TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Set { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static void EnsureBreakpointPolicy(
        DebugInitialBreakpointPolicy breakpointPolicy,
        IReadOnlyList<DebugBreakpointBindingState> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (breakpointPolicy == DebugInitialBreakpointPolicy.RequireImmediatelyVerified &&
            states.Any(state => !state.Verified))
            throw new DebugStartPlanningException(
                "debug_initial_breakpoint_unverified",
                "At least one initial breakpoint was acknowledged but not immediately verified.");
    }
}
