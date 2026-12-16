using System.Runtime.CompilerServices;
using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Collapsing;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Sandbox;
using HPD.Environment.HostProcess;
using HPD.Environment.Contracts;
using HPD.Events.Core;
using HPDOS.ToolHarnesses.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Coding.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public class CodingToolHarnessRuntimeTests
{
    [Fact]
    public async Task DebugActionUnionRequiresFunctionActivationAndCanBeConfiguredOpen()
    {
        using var chatClient = new TestChatClient();
        await using var agent = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions()
            .AddAgent("coding-function-collapse", new AgentConfig
        {
            Name = "coding-function-collapse",
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" },
                ModelName = "test-model"
            } },
            Collapsing = new CollapsingConfig()
        }
                .WithChatClient(chatClient)
                .WithToolHarness<CodingToolHarness>())
            .BuildAsync();
        var tools = (await agent.GetAgentAsync(null)).DefaultOptions!.Tools!.OfType<AIFunction>().ToList();
        var visibility = new ToolVisibilityManager(tools);

        var harnessExpanded = visibility.GetToolsForAgentTurn(
            tools,
            ImmutableHashSet.Create(nameof(CodingToolHarness)));
        var collapsedDebug = harnessExpanded.Should().ContainSingle(tool => tool.Name == "Debug").Subject;
        GetKind(collapsedDebug).Should().Be(HPDCapabilityKind.FunctionActivation);
        collapsedDebug.Description.Should().Be(
            "Debugger session, execution-control, and inspection operations.");

        var debugExpanded = visibility.GetToolsForAgentTurn(
            tools,
            ImmutableHashSet.Create(nameof(CodingToolHarness), "Debug"));
        var revealedDebug = debugExpanded.Should().ContainSingle(tool => tool.Name == "Debug").Subject;
        GetKind(revealedDebug).Should().Be(HPDCapabilityKind.Function);

        var forcedOpen = visibility.GetToolsForAgentTurn(
            tools,
            ImmutableHashSet.Create(nameof(CodingToolHarness)),
            neverCollapseFunctions: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CodingToolHarness.Debug"
            });
        GetKind(forcedOpen.Should().ContainSingle(tool => tool.Name == "Debug").Subject)
            .Should().Be(HPDCapabilityKind.Function);
    }

    [RequiresBubblewrapFact]
    public async Task Debug_UsesHarnessOwnedRuntimeWithoutApplicationServices()
    {
        using var chatClient = new RecordingTestChatClient(debugOnFirstTurn: true);
        var config = CreateTestConfig();
        config = config with { MaxAgenticIterations = 6 };
        await using var agent = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithSessionStore(new InMemorySessionStore(CodingEventTestCodec.Codec))
            .WithSandbox(new HostProcessProviderModule(), new SandboxSessionRequest
            {
                Isolation = ProcessIsolationPolicy.Default,
                Workspaces = [SandboxWorkspaceRequest.HostDirectory(Directory.GetCurrentDirectory())],
            })
            .WithPermissions()
            .AddAgent(config.Name, config
                .WithChatClient(chatClient)
                .WithToolHarness<CodingToolHarness>())
            .BuildAsync();

        var sessionId = (await agent.CreateSessionAsync()).SessionId;
        await agent.RunAsync("List debugger sessions.", sessionId, runConfig: new AgentRunConfig
        {
            Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove }
        });

        chatClient.DebugResult.Should().Contain("listSessions")
            .And.Contain("success=\"true\"");
    }

    [RequiresBubblewrapFact]
    public async Task ExecuteCommand_UsesRegisteredWorkspaceThroughPermissionMiddleware()
    {
        using var chatClient = new RecordingTestChatClient(commandOnFirstTurn:
            OperatingSystem.IsWindows() ? "type selection.txt" : "cat selection.txt");
        var root = Directory.CreateTempSubdirectory("hpd-selected-command-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "selection.txt"), "registered-workspace-content");
            var reference = new AgentWorkspaceReference("selected");
            var request = HostProcessSandbox.ForDirectory(root.FullName);
            if (OperatingSystem.IsLinux())
                request = request with { Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled } };
            await using var agent = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(chatClient))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithSessionStore(new InMemorySessionStore(CodingEventTestCodec.Codec))
                .WithSandbox(new HostProcessProviderModule(), resolveWorkspace: (workspace, _) =>
                    workspace == reference ? ValueTask.FromResult(request) :
                        throw new InvalidOperationException("Incorrect workspace reference."))
                .WithPermissions()
                .AddAgent("HPD-Agent", CreateTestConfig()
                    .WithChatClient(chatClient)
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var sessionId = (await agent.CreateSessionAsync()).SessionId;
            await agent.RunAsync("Read the marker using the shell.", sessionId, runConfig: new AgentRunConfig
            {
                Workspace = reference,
                Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
            });

            chatClient.CommandResult.Should().Contain("registered-workspace-content");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static HPDCapabilityKind GetKind(AIFunction function) =>
        ((HPDCapabilityMetadata)function.AdditionalProperties[
            HPDCapabilityMetadata.AdditionalPropertiesKey]!).Kind;

    [Fact]
    public async Task Runtime_CanCreateAgentWithCodingToolHarness()
    {
        using var chatClient = new TestChatClient();
        var config = new AgentConfig
        {
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" },
                ModelName = "test-model"
            } }
        };

        var agent = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions()
            .AddAgent("coding-toolharness-test-agent", config
                .WithChatClient(chatClient)
                .WithName("coding-toolharness-test-agent")
                .WithToolHarness<CodingToolHarness>())
            .BuildAsync();

        var toolNames = (await agent.GetAgentAsync(null)).DefaultOptions?.Tools?
            .OfType<AIFunction>()
            .Select(tool => tool.Name)
            .ToArray();

        toolNames.Should().NotBeNull();
        toolNames.Should().Contain([
            "ReadFile",
            "ListDirectory",
            "GlobSearch",
            "Grep",
            "ExecuteCommand",
            "SubAgents"
        ]);
    }

    [Fact]
    public void CodingSubAgents_UseFocusedToolProfilesWithoutRecursiveDelegation()
    {
        var harness = CodingHarnessTestFactory.Create();

        var explorer = harness.Explore();
        var worker = harness.Worker();
        var reviewer = harness.Reviewer();

        explorer.InvocationModePolicy.Should().Be(AgentInvocationModePolicy.ModelChoice);
        worker.InvocationModePolicy.Should().Be(AgentInvocationModePolicy.ModelChoice);
        reviewer.InvocationModePolicy.Should().Be(AgentInvocationModePolicy.ModelChoice);

        explorer.ContextPolicy.Should().Be(SubAgentContextPolicy.ModelChoice);
        worker.ContextPolicy.Should().Be(SubAgentContextPolicy.ModelChoice);
        reviewer.ContextPolicy.Should().Be(SubAgentContextPolicy.ModelChoice);

        explorer.Configuration.Should().BeOfType<SuppliedAgentConfiguration>();
        worker.Configuration.Should().BeOfType<SuppliedAgentConfiguration>();
        reviewer.Configuration.Should().BeOfType<SuppliedAgentConfiguration>();

        GetCodingFunctions(explorer).Should().BeEquivalentTo([
            "ReadFile", "ListDirectory", "GlobSearch", "Grep"
        ]);
        GetCodingFunctions(reviewer).Should().BeEquivalentTo([
            "ReadFile", "ListDirectory", "GlobSearch", "Grep"
        ]);
        GetCodingFunctions(worker).Should().BeEquivalentTo([
            "ReadFile", "ListDirectory", "GlobSearch", "Grep",
            "EditFile", "WriteFile", "ExecuteCommand"
        ]);

        GetCodingFunctions(explorer).Should().NotContain(["explore", "worker", "reviewer"]);
        GetCodingFunctions(worker).Should().NotContain(["explore", "worker", "reviewer"]);
        GetCodingFunctions(reviewer).Should().NotContain(["explore", "worker", "reviewer"]);
    }

    [Fact]
    public async Task CodingSubAgentToolProfiles_PreserveCodingHarnessScopedMiddleware()
    {
        using var chatClient = new TestChatClient();
        var subAgent = CodingHarnessTestFactory.Create().Explore();
        var config = GetConfig(subAgent);
        config = config with { Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" },
                ModelName = "test-model"
            }
        } };

        var agent = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions()
            .AddAgent(config.Name, config
                .WithChatClient(chatClient))
            .BuildAsync();

        var toolNames = (await agent.GetAgentAsync(null)).DefaultOptions?.Tools?
            .OfType<AIFunction>()
            .Select(tool => tool.Name)
            .ToArray();

        // DefaultOptions is the complete immutable catalog; turn middleware projects its
        // model-visible subset. The generated activation remains present so scoped middleware
        // and graph relationships can be resolved without reflection.
        toolNames.Should().BeEquivalentTo([
            nameof(CodingToolHarness), "Content", "ReadFile", "ListDirectory", "GlobSearch", "Grep",
        ]);
        toolNames.Should().NotContain(["Parent", "AskUser"]);
        toolNames.Should().NotContain("SubAgents",
            "the read-only profile does not admit any subagent role declarations");
        (await agent.GetAgentAsync(null)).Middlewares.Should().ContainSingle(middleware => middleware is ContainerMiddleware);

        var collapse = typeof(CodingToolHarness)
            .GetCustomAttributes(typeof(CollapseAttribute), inherit: false)
            .OfType<CollapseAttribute>()
            .Should().ContainSingle().Subject;

        collapse.Middlewares.Should().Equal([
            typeof(EnvironmentContextMiddleware),
            typeof(CodingLanguageServerMiddleware)
        ]);
    }

    [Fact]
    public async Task AutomaticCollapsing_RootRun_AdvertisesCodingHarnessContainerByDefault()
    {
        using var chatClient = new RecordingTestChatClient();
        var agent = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions()
            .AddAgent("automatic-collapsing-root", CreateTestConfig()
                .WithChatClient(chatClient)
                .WithName("automatic-collapsing-root")
                .WithToolHarness<CodingToolHarness>())
            .BuildAsync();

        await agent.RunAsync("What tools do you see?");

        chatClient.ToolNamesByRequest.Should().ContainSingle();
        chatClient.ToolNamesByRequest[0].Should().Contain(nameof(CodingToolHarness));
        chatClient.ToolNamesByRequest[0].Should().NotContain([
            "ReadFile", "ListDirectory", "GlobSearch", "Grep", "ExecuteCommand"
        ]);
    }

    [Fact]
    public async Task AutomaticCollapsing_DepthOneReviewer_ExpandsOnlyItsReadOnlyAllowlist()
    {
        using var chatClient = new RecordingTestChatClient(expandContainerOnFirstRequest: true);
        var reviewerConfig = GetConfig(CodingHarnessTestFactory.Create().Reviewer());
        reviewerConfig = reviewerConfig with { Clients = CreateTestConfig().Clients };

        var reviewer = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions()
            .AddAgent(reviewerConfig.Name, reviewerConfig
                .WithChatClient(chatClient))
            .BuildAsync();

        await reviewer.RunAsync("Review this workspace.");

        chatClient.ToolNamesByRequest.Should().HaveCount(2);
        chatClient.ToolNamesByRequest[0].Should().BeEquivalentTo([nameof(CodingToolHarness), "Content"]);
        chatClient.ToolNamesByRequest[1].Should().BeEquivalentTo([
            "Content", "ReadFile", "ListDirectory", "GlobSearch", "Grep"
        ]);
        chatClient.ToolNamesByRequest[1].Should().NotContain([
            "EditFile", "WriteFile", "ExecuteCommand", "SubAgents", "explore", "worker", "reviewer"
        ]);
    }

    [Fact]
    public void CodingToolHarnessPrompt_IncludesExecuteCommandGuidance()
    {
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("Use ExecuteCommand for builds, tests, project scripts");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("one closed request shape");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("\"action\":\"readOutput\"");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("Prefer the workingDirectory argument over cd");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("Use executionMode: \"Background\" on the run request for long-running servers or watchers.");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("Use ListBackground if you need to recover ids");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("background Run result means the process launched");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("the readOutput request branch");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("delayMilliseconds instead of running a separate sleep command");
        CodingToolHarnessPrompts.SystemPrompt.Should().Contain("Use the Content tool with the returned content ID");
    }

    [Fact]
    public async Task GeneratedToolHarnessTools_ApplyDeclaredOptionalParameterDefaults()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hpd-coding-defaults-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "sample.txt"), "hello");

        var originalDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(tempRoot);

            using var chatClient = new TestChatClient();
            var agent = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(chatClient))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithPermissions()
                .AddAgent("coding-toolharness-test-agent", new AgentConfig
                    {
                        Clients = new AgentClientsConfig { Chat = new ChatClientConfig
                        {
                            Provider = new ProviderReference { Key = "test" },
                            ModelName = "test-model"
                        } }
                    }
                    .WithChatClient(chatClient)
                    .WithName("coding-toolharness-test-agent")
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var tools = (await agent.GetAgentAsync(null)).DefaultOptions?.Tools?.OfType<AIFunction>()
                .GroupBy(tool => tool.Name)
                .ToDictionary(group => group.Key, group => group.First())
                ?? throw new InvalidOperationException("No coding toolharness tools were registered.");

            var listResult = await InvokeToolAsync(await agent.GetAgentAsync(null), tools["ListDirectory"], new AIFunctionArguments
            {
                ["path"] = tempRoot
            });

            var globResult = await InvokeToolAsync(await agent.GetAgentAsync(null), tools["GlobSearch"], new AIFunctionArguments
            {
                ["pattern"] = "*.txt"
            });

            var grepResult = await InvokeToolAsync(await agent.GetAgentAsync(null), tools["Grep"], new AIFunctionArguments
            {
                ["pattern"] = "hello",
                ["path"] = tempRoot,
                ["outputMode"] = "Content",
                ["fixedStrings"] = true
            });

            GetStringResult(listResult).Should().Contain("<directory")
                .And.NotContain("Offset must be greater than or equal to 1.")
                .And.NotContain("Limit must be between 1 and 1000.");

            GetStringResult(globResult).Should().Contain("<glob")
                .And.NotContain("Offset must be greater than or equal to 1.")
                .And.NotContain("Limit must be between 1 and 1000.")
                .And.NotContain("Path is required.");

            var grepText = grepResult switch
            {
                string value => value,
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? string.Empty,
                JsonElement json => json.GetRawText(),
                null => string.Empty,
                _ => grepResult.ToString() ?? string.Empty
            };

            grepText.Should().NotContain("The JSON value could not be converted to GrepOutputMode")
                .And.NotContain("type_conversion_error");
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async ValueTask<object?> InvokeToolAsync(
        Agent agent,
        AIFunction tool,
        AIFunctionArguments arguments)
    {
        if (tool is not HPDAIFunctionFactory.HPDAIFunction hpdFunction)
            return await tool.InvokeAsync(arguments);

        arguments.SetJson(JsonSerializer.SerializeToElement(
            arguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
        return await hpdFunction.InvokeAsync(arguments, CreateFunctionContext(agent, tool));
    }

    private static string GetStringResult(object? result)
        => result switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
            JsonElement element => element.GetRawText(),
            _ => throw new InvalidOperationException($"Expected a string tool result, but received {result?.GetType().FullName ?? "null"}.")
        };

    private static IReadOnlyList<string> GetCodingFunctions(SubAgent subAgent)
    {
        var reference = GetConfig(subAgent).ToolHarnesses.Should().ContainSingle().Subject;
        reference.Name.Should().Be(new AgentConfig().WithToolHarness<CodingToolHarness>().ToolHarnesses[0].Name);
        return reference.Functions!;
    }

    private static AgentConfig GetConfig(SubAgent subAgent) =>
        subAgent.Configuration.Should().BeOfType<SuppliedAgentConfiguration>().Subject.Config;

    private static AgentConfig CreateTestConfig() => new()
    {
        MaxAgenticIterations = 3,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" },
                ModelName = "test-model"
            }
        }
    };

    private static FunctionExecutionContext CreateFunctionContext(Agent agent, AIFunction function)
    {
        var state = AgentLoopState.InitialSafe([], "run-1", "AgentA");
        var session = new Session("session-1");
        var thread = new Thread("session-1", "test-agent") { Id = "thread-1" };
        var eventCoordinator = new EventCoordinator();
        var agentContext = new AgentContext(
            "AgentA",
            state,
            eventCoordinator,
            session,
            thread,
            CancellationToken.None);
        var cwd = Directory.GetCurrentDirectory();
        var workspace = TestRuntimeWorkspace.Create(cwd);
        var runConfig = agent.CaptureRunConfig(TestRuntimeWorkspace.RunConfig(workspace));
        agentContext.RuntimeCapabilities.Set(workspace);
        var beforeContext = agentContext.AsBeforeFunction(
            function,
            "call-1",
            new Dictionary<string, object?>(),
            runConfig,
            toolharnessName: null,
            skillName: null,
            invocation: null);
        var request = new FunctionRequest
        {
            Function = function,
            CallId = "call-1",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            RunConfig = runConfig,
            ResultMetadata = new ToolResultMetadata(),
            EventCoordinator = eventCoordinator
        };

        return FunctionExecutionContext.CreateChild(beforeContext, request);
    }

    private sealed class TestProviderRegistry(IChatClient chatClient) : IProviderRegistry
    {
        public IProvider? GetProvider(string providerKey)
            => string.Equals(providerKey, "test", StringComparison.Ordinal)
                ? new TestChatClientProvider(chatClient)
                : null;

        public TProvider? GetProvider<TProvider>(string providerKey)
            where TProvider : class
            => GetProvider(providerKey) as TProvider;

        public IReadOnlyCollection<string> GetRegisteredProviders() => ["test"];

        public void Register(IProvider provider)
        {
        }

        public bool IsRegistered(string providerKey) => string.Equals(providerKey, "test", StringComparison.Ordinal);

        public void Clear()
        {
        }
    }

    private sealed class TestChatClientProvider(IChatClient chatClient) : IProvider, IProviderClientFactory<IChatClient>
    {
        public string ProviderKey => "test";

        public string DisplayName => "Test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) => ProviderClientCredentialBinding.RequestTime;
        public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderClientConstruction<IChatClient> { Client = chatClient, Owner = ProviderClientConstructionUtilities.Own() });

        public IProviderErrorHandler CreateErrorHandler() => new GenericErrorHandler();

        public ProviderMetadata GetMetadata()
            => new()
            {
                ProviderKey = ProviderKey,
                DisplayName = DisplayName,
                Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new()
                    {
                        Family = ProviderClientFamily.Chat,
                        Capabilities = new Dictionary<string, object?>
                        {
                            ["SupportsFunctionCalling"] = true,
                            ["SupportsStreaming"] = true
                        }
                    }
                }
            };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) => ProviderValidationResult.Success();
    }

    private sealed class TestChatClient : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("test", defaultModelId: "test-model");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent("ok")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ProviderClientExecutionIdentity)
                ? new ProviderClientExecutionIdentity
                {
                    ProviderKey = "test", BackendKey = "platform", Family = ProviderClientFamily.Chat,
                    ModelName = "test-model", OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test/final", SafeConfigurationFingerprint = "test-builder"
                }
                : null;

        public TService? GetService<TService>(object? serviceKey = null)
            where TService : class => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingTestChatClient(
        bool expandContainerOnFirstRequest = false,
        bool debugOnFirstTurn = false,
        string? commandOnFirstTurn = null) : IChatClient
    {
        private int _requestCount;

        public ChatClientMetadata Metadata { get; } = new("test", defaultModelId: "test-model");

        public List<string[]> ToolNamesByRequest { get; } = [];
        public string? DebugResult { get; private set; }
        public string? CommandResult { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ToolNamesByRequest.Add(options?.Tools?.OfType<AIFunction>().Select(tool => tool.Name).ToArray() ?? []);
            await Task.Yield();

            if (commandOnFirstTurn is not null)
            {
                var commandCall = _requestCount++ switch
                {
                    0 => new FunctionCallContent("expand-coding-harness", nameof(CodingToolHarness)),
                    1 => new FunctionCallContent("run-command", nameof(CodingToolHarness.ExecuteCommand),
                        new Dictionary<string, object?>
                        {
                            ["request"] = JsonSerializer.SerializeToElement(new { action = "run", command = commandOnFirstTurn }),
                        }),
                    _ => null
                };
                if (commandCall is not null)
                {
                    yield return new ChatResponseUpdate
                    {
                        Contents = [commandCall],
                        FinishReason = ChatFinishReason.ToolCalls,
                    };
                    yield break;
                }

                CommandResult = chatMessages.SelectMany(message => message.Contents)
                    .OfType<FunctionResultContent>()
                    .LastOrDefault(result => result.CallId == "run-command")?.Result?.ToString();
            }

            if (debugOnFirstTurn)
            {
                var call = _requestCount++ switch
                {
                    0 => new FunctionCallContent("expand-coding-harness", nameof(CodingToolHarness)),
                    1 => new FunctionCallContent("expand-debug", "Debug"),
                    2 => new FunctionCallContent("list-debug-sessions", "Debug",
                        new Dictionary<string, object?>
                        {
                            ["request"] = JsonSerializer.SerializeToElement(new { action = "listSessions" })
                        }),
                    _ => null
                };
                if (call is not null)
                {
                    yield return new ChatResponseUpdate
                    {
                        Contents = [call],
                        FinishReason = ChatFinishReason.ToolCalls
                    };
                    yield break;
                }

                DebugResult = chatMessages.SelectMany(message => message.Contents)
                    .OfType<FunctionResultContent>()
                    .LastOrDefault(result => result.CallId == "list-debug-sessions")?.Result?.ToString();
            }

            if (expandContainerOnFirstRequest && _requestCount++ == 0)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [new FunctionCallContent("expand-coding-harness", nameof(CodingToolHarness))],
                    FinishReason = ChatFinishReason.ToolCalls
                };
                yield break;
            }

            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent("ok")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ProviderClientExecutionIdentity)
                ? new ProviderClientExecutionIdentity
                {
                    ProviderKey = "test", BackendKey = "platform", Family = ProviderClientFamily.Chat,
                    ModelName = "test-model", OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test/final", SafeConfigurationFingerprint = "test-recording"
                }
                : null;

        public TService? GetService<TService>(object? serviceKey = null)
            where TService : class => null;

        public void Dispose()
        {
        }
    }
}
