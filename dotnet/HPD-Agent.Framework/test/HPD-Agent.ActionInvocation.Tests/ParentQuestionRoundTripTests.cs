using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HPD.Agent.ActionInvocation.Tests;

public sealed class ParentQuestionRoundTripTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChildReturnsAttentionAndAnswerResumesSameExecution(bool background, bool initial)
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var models = new ModelRouter();
        AgentRuntime parent = null!;
        var childKey = new ThreadKey("session", "child");
        var parentKey = default(ThreadKey);
        string? requestedExecution = null;
        var childClient = new ScriptedClient(step => step switch
        {
            0 => Call("Parent", "ask", """{"request":{"action":"ask","questions":[{"id":"choice","text":"Which environment?"}]}}"""),
            1 => Call("Parent", "complete", """{"request":{"action":"complete","report":"Verified staging result"}}"""),
            _ => throw new InvalidOperationException("Child ran beyond complete")
        });
        models["worker"] = childClient;
        var parentClient = new ScriptedClient(step =>
        {
            if (step == 0) return Call("StartChild", "start", "{}");
            if (background && step == 1) return Call("WaitChild", "attention", "{}");
            if (background && step > 1) step--;
            if (step == 1)
            {
                var child = RuntimeAgent(parent, "worker");
                var request = Assert.Single(PendingRequests(parent, child, childKey).Select(p => p.Request).OfType<ParentQuestionRequestEvent>());
                requestedExecution = request.ThreadExecutionId;
                Assert.Equal(parentKey, request.Parent);
                Assert.Equal("waiting for parent", ThreadActivityReader.ReadAsync(store, childKey).GetAwaiter().GetResult().Status);
                return Call("SubAgents", "answer", """{"arguments":{"request":{"action":"answer","child":"worker-1","requestId":"REQUEST","outcome":"Answered","answers":[{"questionId":"choice","selectedOptionIds":[],"customText":"staging"}]}}}""".Replace("REQUEST", request.RequestId));
            }
            if (step == 2) return Call("WaitChild", "wait", "{}");
            return new(ChatRole.Assistant, "Done.");
        });
        var definition = new AgentConfig { Name = "parent" }.WithChatClient(parentClient);
        var builder = new AgentRuntimeBuilder(Composition(models))
            .WithSessionStore(store)
            .WithEventComposition(CoreAgentEventComposition.Instance);
        if (initial)
            definition = definition.WithNativeFunction(HPDAIFunctionFactory.Create(async (AIFunctionArguments _, FunctionExecutionContext context, CancellationToken token) =>
            {
                var result = await SubAgentRuntime.InvokeAsync(new()
                {
                    Definition = SubAgent.FromConfig("worker", "worker", "Do work", new AgentConfig
                    { Clients = new() { Chat = Model("worker") } },
                        SubAgentContextPolicy.Fresh, AgentInvocationModePolicy.ModelChoice, null),
                    Input = "Do work", CapabilityId = CapabilityId.Create("test:worker"), ParentContext = context,
                    RequestedMode = background ? AgentInvocationMode.Background : AgentInvocationMode.Synchronous
                }, token);
                childKey = (await new SubAgentChildRegistry(store).ProjectAsync(parentKey)).Children.Single().Value.ChildThread;
                return (SubAgentActionResult)result.ToolResult!;
            }, new HPDAIFunctionFactoryOptions
            {
                Name = "StartChild", ResultType = typeof(SubAgentActionResult),
                InvocationModePolicy = background ? AgentInvocationModePolicy.BackgroundOnly : AgentInvocationModePolicy.SynchronousOnly,
                InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone()
            }));
        else definition = definition.WithNativeFunction(Control("StartChild", "continue", """{"child":"worker-1","input":"Do work"}""", background));
        definition = definition.WithNativeFunction(Control("WaitChild", "wait", """{"children":["worker-1"],"mode":"all","timeoutSeconds":5}"""));
        await using var runtime = parent = await builder.AddAgent("parent", definition).BuildAsync();
        parentKey = (await parent.CreateSessionAsync("session")).Key;
        if (!initial)
        {
        await parent.Agents.CreateAsync("worker", Worker("worker"));
        await store.AppendThreadEventsAsync(childKey,
            [new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow, parentKey)]);
        await new SubAgentChildRegistry(store).RegisterAsync(parentKey, new SubAgentChildReference
        {
            LocalId = new("worker-1"), RoleName = "worker", CapabilityId = CapabilityId.Create("test:worker"),
            AgentId = "worker", ChildThread = childKey, CreationContext = SubAgentCreationContext.Fresh,
            InvocationId = "seed", ParentToolCallId = "seed", CreatedAt = DateTimeOffset.UtcNow
        });
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await parent.RunAsync(
            "Delegate",
            sessionId: "session",
            threadId: parentKey.ThreadId,
            cancellationToken: timeout.Token);
        var history = (await store.CollectThreadEventsAsync(childKey))!;
        Assert.True(history.OfType<SubAgentResultSubmittedEvent>().Any(),
            "Child stopped without an explicit result: " + string.Join(" | ", history.OfType<ToolCallResultEvent>().Select(e => e.Result.Text)));
        Assert.Equal(requestedExecution, Assert.Single(history.OfType<SubAgentResultSubmittedEvent>()).ThreadExecutionId);
        Assert.Equal("staging", Assert.Single(history.OfType<QuestionResponseEvent>()).Answers[0].CustomText);
        Assert.Single(history.OfType<ThreadExecutionStartedEvent>());
        Assert.Equal("completed", (await ThreadActivityReader.ReadAsync(store, childKey)).Status);
        Assert.Empty(PendingRequests(parent, RuntimeAgent(parent, "worker"), childKey));
    }

    [Fact]
    public async Task QuestionAnsweredThroughAChannel_ReachesTheChild()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var models = new ModelRouter();
        var childKey = new ThreadKey("session", "child");
        var ada = new Channels.ChannelParticipant("U1", "Ada");
        AgentRuntime parent = null!;
        Channels.AgentChannel channel = null!;
        AgentRespondResult? answered = null;
        models["worker"] = new ScriptedClient(step => step switch
        {
            0 => Call("Parent", "ask", """{"request":{"action":"ask","questions":[{"id":"choice","text":"Which environment?"}]}}"""),
            _ => Call("Parent", "complete", """{"request":{"action":"complete","report":"Verified staging result"}}""")
        });
        var parentClient = new ScriptedClient(step =>
        {
            if (step == 0) return Call("StartChild", "start", "{}");
            if (step == 1)
            {
                // The channel sees the child's question in its session and answers it as a person would.
                var pending = Assert.Single(channel.GetPendingRequests());
                var request = Assert.IsType<ParentQuestionRequestEvent>(pending.Snapshot.Request);
                var prompt = pending.Prompt!;
                var answer = prompt.CreateAnswersResponse!(
                    [new QuestionAnswer("choice", [], "staging")], QuestionOutcome.Answered);
                answered = channel.RespondAsync(request.RequestId, answer, ada).AsTask().GetAwaiter().GetResult();
                return Call("WaitChild", "wait", "{}");
            }
            return new(ChatRole.Assistant, "Done.");
        });
        var definition = new AgentConfig { Name = "parent" }.WithChatClient(parentClient)
            .WithNativeFunction(Control("StartChild", "continue", """{"child":"worker-1","input":"Do work"}"""))
            .WithNativeFunction(Control("WaitChild", "wait", """{"children":["worker-1"],"mode":"all","timeoutSeconds":5}"""));
        await using var runtime = parent = await new AgentRuntimeBuilder(Composition(models))
            .WithSessionStore(store)
            .WithEventComposition(CoreAgentEventComposition.Instance)
            .AddAgent("parent", definition)
            .BuildAsync();
        var parentKey = (await runtime.CreateSessionAsync("session")).Key;
        await runtime.Agents.CreateAsync("worker", Worker("worker"));
        await store.AppendThreadEventsAsync(childKey,
            [new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow, parentKey)]);
        await new SubAgentChildRegistry(store).RegisterAsync(parentKey, new SubAgentChildReference
        {
            LocalId = new("worker-1"), RoleName = "worker", CapabilityId = CapabilityId.Create("test:worker"),
            AgentId = "worker", ChildThread = childKey, CreationContext = SubAgentCreationContext.Fresh,
            InvocationId = "seed", ParentToolCallId = "seed", CreatedAt = DateTimeOffset.UtcNow
        });
        channel = await runtime.Channels.GetOrOpenAsync(new("slack", "T1/C1/1"), new Channels.ChannelOptions
        {
            Session = _ => ValueTask.FromResult<string?>("session")
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await runtime.RunAsync("Delegate", sessionId: "session", threadId: parentKey.ThreadId, cancellationToken: timeout.Token);

        Assert.Equal(AgentRespondStatus.Accepted, answered?.Status);
        var history = (await store.CollectThreadEventsAsync(childKey))!;
        var response = Assert.Single(history.OfType<QuestionResponseEvent>());
        Assert.Equal("staging", Assert.Single(response.Answers).CustomText);
        Assert.Equal(ada.Id, Channels.ChannelResponder.Of(response));
        Assert.Single(history.OfType<SubAgentResultSubmittedEvent>());
        Assert.Empty(channel.GetPendingRequests());
    }

    [Fact]
    public async Task NestedQuestionsResumeEachOriginalExecutionThroughImmediateParent()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var models = new ModelRouter();
        AgentRuntime root = null!;
        var supervisorKey = new ThreadKey("nested", "supervisor");
        var workerKey = new ThreadKey("nested", "worker");
        const string ask = """{"request":{"action":"ask","questions":[{"id":"choice","text":"Which environment?"}]}}""";
        const string complete = """{"request":{"action":"complete","report":"Verified staging"}}""";
        models["worker"] = new ScriptedClient(step => step == 0 ? Call("Parent", "ask", ask) : Call("Parent", "complete", complete));
        // Agents the runtime builds from a definition carry no native functions, so the supervisor controls its child through SubAgents.
        models["supervisor"] = new ScriptedClient(step => step switch
        {
            0 => Call("SubAgents", "start", """{"arguments":{"request":{"action":"continue","child":"worker-1","input":"Work"}},"invocation":{"mode":"synchronous"}}"""),
            1 => Call("Parent", "ask-up", ask),
            2 => Answer(root, RuntimeAgent(root, "worker"), workerKey, "worker-1"),
            3 => Call("SubAgents", "wait", """{"arguments":{"request":{"action":"wait","children":["worker-1"],"mode":"all","timeoutSeconds":5}}}"""),
            _ => Call("Parent", "complete", complete)
        });
        var rootClient = new ScriptedClient(step => step switch
        {
            0 => Call("StartChild", "start", "{}"),
            1 => Answer(root, RuntimeAgent(root, "supervisor"), supervisorKey, "supervisor-1"),
            2 => Call("WaitChild", "wait", "{}"),
            _ => new(ChatRole.Assistant, "Done")
        });
        await using var runtime = root = await new AgentRuntimeBuilder(Composition(models))
            .WithSessionStore(store)
            .WithEventComposition(CoreAgentEventComposition.Instance)
            .AddAgent("root", new AgentConfig { Name = "root" }
                .WithChatClient(rootClient)
                .WithNativeFunction(Control("StartChild", "continue", """{"child":"supervisor-1","input":"Delegate work"}"""))
                .WithNativeFunction(Control("WaitChild", "wait", """{"children":["supervisor-1"],"mode":"all","timeoutSeconds":5}""")))
            .BuildAsync();
        await root.Agents.CreateAsync("supervisor", Worker("supervisor"));
        await root.Agents.CreateAsync("worker", Worker("worker"));
        var rootKey = (await root.CreateSessionAsync("nested")).Key;
        await Register(rootKey, supervisorKey, "supervisor");
        await Register(supervisorKey, workerKey, "worker");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await root.RunAsync(
            "Delegate",
            sessionId: "nested",
            threadId: rootKey.ThreadId,
            cancellationToken: deadline.Token);
        foreach (var key in new[] { supervisorKey, workerKey })
        {
            var history = (await store.CollectThreadEventsAsync(key))!;
            var start = Assert.Single(history.OfType<ThreadExecutionStartedEvent>());
            Assert.Equal(start.ThreadExecutionId, Assert.Single(history.OfType<QuestionResponseEvent>()).ThreadExecutionId);
            Assert.Equal(start.ThreadExecutionId, Assert.Single(history.OfType<SubAgentResultSubmittedEvent>()).ThreadExecutionId);
            Assert.Equal("completed", (await ThreadActivityReader.ReadAsync(store, key)).Status);
        }

        async Task Register(ThreadKey controller, ThreadKey child, string agentId)
        {
            await store.AppendThreadEventsAsync(child, [new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow,new ThreadKey(controller.SessionId, controller.ThreadId))]);
            await new SubAgentChildRegistry(store).RegisterAsync(controller, new SubAgentChildReference
            {
                LocalId = new(agentId + "-1"), RoleName = agentId, CapabilityId = CapabilityId.Create("test:" + agentId),
                AgentId = agentId, ChildThread = child, CreationContext = SubAgentCreationContext.Fresh,
                InvocationId = "seed", ParentToolCallId = "seed", CreatedAt = DateTimeOffset.UtcNow
            });
        }
        static ChatMessage Answer(AgentRuntime runtime, Agent child, ThreadKey key, string localId)
        {
            var pending = Assert.Single(PendingRequests(runtime, child, key).Select(p => p.Request).OfType<ParentQuestionRequestEvent>());
            return Call("SubAgents", "answer", """{"arguments":{"request":{"action":"answer","child":"CHILD","requestId":"REQUEST","outcome":"Answered","answers":[{"questionId":"choice","selectedOptionIds":[],"customText":"staging"}]}}}""".Replace("CHILD", localId).Replace("REQUEST", pending.RequestId));
        }
    }

    private static ProviderComposition Composition(IChatClient client)
        => ProviderComposition.Create([new ProviderManifestFragment(
            [new SummaryDescriptor()], [new("test", ["local"], [ProviderClientFamily.Chat],
                () => new TestChatClientProvider(client))], [], [])]);

    /// <summary>A child definition the runtime builds; its model name selects its scripted client.</summary>
    private static AgentConfig Worker(string id) => new()
    {
        Name = id,
        EnableParentCommunication = true,
        Clients = new() { Chat = Model(id) }
    };

    private static ChatClientConfig Model(string id) => new() { Provider = new() { Key = "test" }, ModelName = id };

    /// <summary>The instance the runtime built for <paramref name="agentId"/>, which owns that agent's requests.</summary>
    private static Agent RuntimeAgent(AgentRuntime runtime, string agentId)
        => runtime.GetAgentAsync(agentId).GetAwaiter().GetResult();

    /// <summary>The requests pending on <paramref name="key"/>, read from the runtime; they are raised by <paramref name="owner"/>.</summary>
    private static IEnumerable<HPD.Events.PendingRequestSnapshot> PendingRequests(AgentRuntime runtime, Agent owner, ThreadKey key)
    {
        var pending = runtime.GetPendingRequests(key);
        Assert.All(pending, snapshot => Assert.True(
            owner.EventCoordinator.GetPendingRequests().Any(own => ReferenceEquals(own.Request, snapshot.Request))));
        return pending;
    }

    private sealed class SummaryDescriptor : IProviderDescriptor
    {
        public string ProviderKey => "test";
        public string DisplayName => "Summary test";
        public Uri? DocumentationUri => null;
        public IReadOnlyList<string> Aliases => [];
        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families { get; } =
            new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat } };
        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
            new Dictionary<string, ProviderBackendDescriptor> { ["local"] = new()
            {
                BackendKey = "local", IsDefault = true,
                Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat } },
                Authentication = [new() { Kind = ProviderAuthenticationKind.Anonymous, IsDefault = true, SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat } }]
            } };
    }

    private static HPDAIFunctionFactory.HPDAIFunction Control(
        string name,
        string action,
        string json,
        bool background = false)
        => HPDAIFunctionFactory.Create(async (AIFunctionArguments _, FunctionExecutionContext context, CancellationToken token) =>
            {
                try { return await SubAgentRuntime.ControlAsync(action, JsonDocument.Parse(json).RootElement, context, token); }
                catch (Exception exception) { throw new InvalidOperationException(exception.ToString(), exception); }
            },
            new HPDAIFunctionFactoryOptions
            {
                InvocationModePolicy = background ? AgentInvocationModePolicy.BackgroundOnly : AgentInvocationModePolicy.SynchronousOnly,
                Name = name, ResultType = typeof(SubAgentActionResult), InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone()
            });

    private static ChatMessage Call(string name, string id, string json)
    {
        var arguments = JsonDocument.Parse(json).RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        return new(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)]);
    }

    /// <summary>Serves each runtime-built agent the scripted client named by its model.</summary>
    private sealed class ModelRouter : Dictionary<string, IChatClient>, IChatClient
    {
        private IChatClient Route(ChatOptions? options) => options?.ModelId is { } model && TryGetValue(model, out var client)
            ? client : throw new InvalidOperationException($"No scripted client for model '{options?.ModelId}'.");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Route(options).GetResponseAsync(messages, options, cancellationToken);
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Route(options).GetStreamingResponseAsync(messages, options, cancellationToken);
        public object? GetService(Type type, object? key = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedClient(Func<int, ChatMessage> next) : IChatClient
    {
        private int _step;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(next(_step++)));
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            ChatMessage message;
            try { message = next(_step++); }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Tool results: " + string.Join(" | ", messages.SelectMany(m => m.Contents)
                    .OfType<FunctionResultContent>().Select(r => r.Result?.ToString())), exception);
            }
            yield return new() { Contents = message.Contents, FinishReason = message.Contents.Any(c => c is FunctionCallContent)
                ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop };
        }
        public object? GetService(Type type, object? key = null) => type == typeof(ProviderClientExecutionIdentity)
            ? ProviderClientExecutionIdentity.CreateSafe("test", "test", ProviderClientFamily.Chat, "fake", "test/chat", "test/final") : null;
        public void Dispose() { }
    }
}
