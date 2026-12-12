using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The runtime's <see cref="IToolInvocationScope"/>. It owns one <see cref="InvocationScope"/> (lane and body budget)
/// that every submission shares; each submission is one group handled by the <see cref="InvocationCoordinator"/>.
/// </summary>
internal sealed class RuntimeToolInvocationScope : IToolInvocationScope
{
    private readonly string _agentName;
    private readonly IServiceProvider? _serviceProvider;
    private readonly AgentConfig? _config;
    private readonly AgentChatClientResolver _chatClientResolver;
    private readonly AgentChatClientHandle? _defaultChatClient;
    private readonly MessageProcessor _messageProcessor;
    private readonly InvocationCoordinator _invocationCoordinator;
    private readonly Middleware.AgentRuntimeContext _runtimeContext;
    private readonly HPD.Events.IEventCoordinator _eventCoordinator;
    private readonly InvocationScope _scope;

    public RuntimeToolInvocationScope(
        string agentName,
        IServiceProvider? serviceProvider,
        AgentConfig? config,
        AgentChatClientResolver chatClientResolver,
        AgentChatClientHandle? defaultChatClient,
        MessageProcessor messageProcessor,
        InvocationCoordinator invocationCoordinator,
        Middleware.AgentRuntimeContext runtimeContext,
        HPD.Events.IEventCoordinator eventCoordinator,
        InvocationScope scope)
    {
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _agentName = agentName ?? throw new ArgumentNullException(nameof(agentName));
        _serviceProvider = serviceProvider;
        _config = config;
        _chatClientResolver = chatClientResolver;
        _defaultChatClient = defaultChatClient;
        _messageProcessor = messageProcessor ?? throw new ArgumentNullException(nameof(messageProcessor));
        _invocationCoordinator = invocationCoordinator ?? throw new ArgumentNullException(nameof(invocationCoordinator));
        _runtimeContext = runtimeContext ?? throw new ArgumentNullException(nameof(runtimeContext));
        _eventCoordinator = eventCoordinator ?? throw new ArgumentNullException(nameof(eventCoordinator));
    }

    public async Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(functionCalls);

        var calls = functionCalls
            .Where(static call => !string.IsNullOrWhiteSpace(call.Name))
            .ToList();
        if (calls.Count == 0)
        {
            return Array.Empty<ToolInvocationResult>();
        }

        var effectiveRunConfig = runConfig ?? _runtimeContext.RunConfig ?? new AgentRunConfig();
        await using var chatLease = HasChatResolutionSource(effectiveRunConfig)
            ? await _chatClientResolver.ResolveAsync(
                new AgentChatClientResolutionRequest
                {
                    AgentConfig = _config ?? throw new InvalidOperationException("Agent configuration is not available."),
                    RunConfig = effectiveRunConfig,
                    BuilderDefault = _defaultChatClient
                },
                cancellationToken).ConfigureAwait(false)
            : null;
        var effectiveOptions = effectiveRunConfig.Clients.Chat?.MergeWith(_messageProcessor.DefaultOptions)
            ?? _messageProcessor.DefaultOptions
            ?? new ChatOptions();
        var messages = new List<ChatMessage>();
        var messageTurnId = Guid.NewGuid().ToString("N");
        var state = AgentLoopState.Initial(
            messages,
            messageTurnId,
            _agentName);

        var agentContext = new Middleware.AgentContext(
            agentName: _agentName,
            initialState: state,
            eventCoordinator: _eventCoordinator,
            threadEvents: _runtimeContext.ThreadEvents,
            session: null,
            thread: null,
            cancellationToken: cancellationToken,
            effectiveChatClient: chatLease?.Handle,
            chatClientResolver: _chatClientResolver,
            services: _serviceProvider,
            runtimeCapabilities: _runtimeContext.RuntimeCapabilities,
            traceId: null,
            parentAgentStore: _runtimeContext.RuntimeOptions.AgentStore,
            config: _config,
            runtimeOptions: _runtimeContext.RuntimeOptions,
            clientSet: _runtimeContext.ClientSet,
            contentStore: _runtimeContext.ContentStore,
            structEvents: _runtimeContext.StructEvents,
            inputHandler: async (input, ct) =>
                await _runtimeContext.RunAsync(input, ct).ConfigureAwait(false));
        // The submission joins the scope's lane and budget instead of owning a private pair.
        agentContext.UseInvocationScope(_scope);

        // Runtime callers run strictly sequentially in submission order: each call is its own single-call group
        // that completes (admit, body, complete) before the next starts, so one call's effects are visible to the
        // next. Concurrency for runtime callers is deferred. Every group still goes through the coordinator.
        var executionId = InvocationCoordinator.ExecutionIdOf(agentContext);
        var results = new List<ToolInvocationResult>(calls.Count);
        foreach (var call in calls)
        {
            var group = InvocationGroup.ForModelCalls(
                [FunctionExecutionCore.NormalizeProviderFunctionCall(call)],
                executionId,
                parentInvocation);
            var outcomes = await _invocationCoordinator.ExecuteGroupAsync(
                    group,
                    effectiveOptions,
                    effectiveRunConfig,
                    agentContext,
                    cancellationToken)
                .ConfigureAwait(false);
            var outcome = outcomes[0];
            results.Add(ToRuntimeResult(outcome));
            if (outcome.ShouldTerminate)
            {
                break;
            }
        }

        return results;
    }

    private bool HasChatResolutionSource(AgentRunConfig runConfig)
        => runConfig.Clients.Chat?.Override is not null ||
           runConfig.Clients.Chat is not null ||
           _config?.Clients.Chat?.Override is not null ||
           _defaultChatClient is not null;

    private static ToolInvocationResult ToRuntimeResult(FunctionExecutionOutcome outcome)
    {
        return new ToolInvocationResult
        {
            CallId = outcome.CallId,
            FunctionName = outcome.FunctionName,
            Result = outcome.Result,
            Payload = outcome.ResultPayload,
            Exception = outcome.Exception,
            Outcome = outcome.Outcome,
            Settlement = outcome.Settlement,
            ResultMetadata = outcome.ResultMetadata
        };
    }
}
