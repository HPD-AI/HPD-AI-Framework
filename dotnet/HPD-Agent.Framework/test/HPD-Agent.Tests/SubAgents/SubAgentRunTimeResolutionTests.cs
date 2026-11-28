using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

/// <summary>
/// A subagent's configuration is resolved when it runs, highest priority last: the runtime, then the
/// child's definition, then the parent's current subagent run configuration. Nothing is snapshotted.
/// </summary>
public sealed class SubAgentRunTimeResolutionTests
{
    private const string LiteralKey = "sk-literal-subagent-key-7c41e9";
    private const string ParentSession = "parent-session";
    private static readonly ThreadKey ParentThread = new(ParentSession, "main");

    [Fact]
    public async Task LiteralKeyParent_RunsChildWithoutClient_AndWritesNoSecretToTheJournal()
    {
        var directory = Directory.CreateTempSubdirectory("hpd-subagent-literal-key-");
        try
        {
            var harness = new Harness(new FileSessionStore(directory.FullName, TestEventApplication.Codec));
            harness.Client.EnqueueToolCall("invoke_worker", "invoke-1", new Dictionary<string, object?>());
            harness.EnqueueChildReport("worked");
            harness.Client.EnqueueTextResponse("Parent finished.");

            await using (var parent = await harness.BuildParentAsync(literalKey: true, childClient: null))
            {
                await harness.RunParentAsync(parent);
            }

            Assert.Equal("worked", harness.Result!.Text);
            var childCalls = harness.CallsOn("child").ToArray();
            Assert.NotEmpty(childCalls);
            Assert.All(childCalls, call =>
            {
                Assert.Equal("runtime-model", call.Model);
                Assert.Equal(LiteralKey, call.Key);
            });
            foreach (var file in Directory.EnumerateFiles(directory.FullName, "*", SearchOption.AllDirectories))
                Assert.DoesNotContain(LiteralKey, await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ChildDefinitionClientWinsOverTheRuntime_AndTheRunConfigWinsOverTheDefinition()
    {
        var harness = new Harness(new InMemorySessionStore(TestEventApplication.Codec));
        harness.Client.EnqueueToolCall("invoke_worker", "invoke-1", new Dictionary<string, object?>());
        harness.EnqueueChildReport("first");
        harness.Client.EnqueueTextResponse("Parent finished.");
        harness.Client.EnqueueToolCall("invoke_worker", "invoke-2", new Dictionary<string, object?>());
        harness.EnqueueChildReport("second");
        harness.Client.EnqueueTextResponse("Parent finished again.");

        await using var parent = await harness.BuildParentAsync(literalKey: false, childClient: "definition-model");
        await harness.RunParentAsync(parent);
        Assert.Equal("definition-model", Assert.Single(harness.CallsOn("child")).Model);
        Assert.All(harness.CallsOn("parent"), call => Assert.Equal("runtime-model", call.Model));

        harness.ResetCalls();
        await harness.RunParentAsync(parent, RunModel("run-model"));
        Assert.Equal("run-model", Assert.Single(harness.CallsOn("child")).Model);
    }

    [Fact]
    public async Task Continue_ResolvesAgainstTheParentsCurrentSubAgentRunConfig()
    {
        var harness = new Harness(new InMemorySessionStore(TestEventApplication.Codec));
        harness.Client.EnqueueToolCall("invoke_worker", "invoke-1", new Dictionary<string, object?>());
        harness.EnqueueChildReport("first");
        harness.Client.EnqueueTextResponse("Parent finished.");
        harness.Client.EnqueueToolCall("continue_worker", "continue-1", new Dictionary<string, object?>());
        harness.EnqueueChildReport("continued");
        harness.Client.EnqueueTextResponse("Parent finished again.");

        await using var parent = await harness.BuildParentAsync(literalKey: false, childClient: "definition-model");
        await parent.StartAsync();
        await harness.RunParentAsync(parent, RunModel("first-model"));
        Assert.Equal("first-model", Assert.Single(harness.CallsOn("child")).Model);

        harness.ResetCalls();
        await harness.RunParentAsync(parent, RunModel("second-model"));

        var continued = Assert.IsType<SubAgentOperationResult>(harness.ContinueResult);
        Assert.Equal(SubAgentOperationStatus.Completed, continued.Status);
        Assert.Equal("second-model", Assert.Single(harness.CallsOn("child")).Model);
    }

    [Fact]
    public async Task ControlledInput_RunsFromTheDefinitionAndRuntimeWithoutParentOverrides()
    {
        var harness = new Harness(new InMemorySessionStore(TestEventApplication.Codec));
        harness.Client.EnqueueToolCall("invoke_worker", "invoke-1", new Dictionary<string, object?>());
        harness.EnqueueChildReport("first");
        harness.Client.EnqueueTextResponse("Parent finished.");
        harness.EnqueueChildReport("controlled");

        await using var parent = await harness.BuildParentAsync(literalKey: false, childClient: "definition-model");
        await parent.StartAsync();
        await harness.RunParentAsync(parent, RunModel("run-model"));
        Assert.Equal("run-model", Assert.Single(harness.CallsOn("child")).Model);

        harness.ResetCalls();
        var child = await harness.ChildThreadAsync();
        var result = await parent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Work again.")],
            SessionId = child.SessionId,
            ThreadId = child.ThreadId,
            AgentId = "test/worker"
        }, new AgentRunOptions { Controller = ParentThread });

        Assert.Equal(AgentInputDisposition.Started, Assert.IsType<AgentInputResult.Control>(result).Disposition);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!harness.CallsOn("child").Any())
            await Task.Delay(20, timeout.Token);
        Assert.Equal("definition-model", Assert.Single(harness.CallsOn("child")).Model);
    }

    private static SubAgentRunConfig RunModel(string model) => new()
    {
        Clients = new AgentClientsConfig { Chat = new ChatClientConfig { ModelName = model } }
    };

    private sealed record ModelCall(string Agent, string? Model, string? Key);

    /// <summary>One parent agent whose tools create and continue the "test/worker" subagent.</summary>
    private sealed class Harness(ISessionStore store)
    {
        private readonly ConcurrentQueue<ModelCall> _calls = new();

        internal FakeChatClient Client { get; } = new();
        internal AgentInvocationResult? Result { get; private set; }
        internal ISessionStore Store => store;

        internal string LocalId => Assert.IsType<SubAgentOperationResult>(Result!.ToolResult).Child!;

        internal async Task<ThreadKey> ChildThreadAsync() =>
            (await new SubAgentChildRegistry(store).ProjectAsync(ParentThread)).AvailableChildren
                .Single().Value.ChildThread;
        internal object? ContinueResult { get; private set; }

        internal IEnumerable<ModelCall> CallsOn(string agent) =>
            _calls.Where(call => string.Equals(call.Agent, agent, StringComparison.Ordinal));

        internal void ResetCalls() => _calls.Clear();

        internal void EnqueueChildReport(string report) =>
            Client.EnqueueToolCall("Parent", $"report-{report}", new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "complete",
                    ["report"] = report
                }
            });

        internal async Task<Agent> BuildParentAsync(bool literalKey, string? childClient)
        {
            var childConfig = new AgentConfig
            {
                Name = "child",
                SystemInstructions = "Child agent.",
                EnableParentCommunication = true
            };
            if (childClient is not null)
                childConfig.Clients.Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "test" },
                    ModelName = childClient
                };
            var definition = SubAgent.FromConfig("test/worker", "Worker", "Does work.", childConfig);
            var invoke = HPDAIFunctionFactory.Create(async (_, context, ct) =>
            {
                Result = await SubAgentRuntime.InvokeAsync(new SubAgentRuntime.SubAgentInvocationRequest
                {
                    Definition = definition,
                    Input = "Do the work.",
                    CapabilityId = CapabilityId.Create("test:worker"),
                    ParentContext = context
                }, ct);
                return Result.Text;
            }, new HPDAIFunctionFactoryOptions { Name = "invoke_worker" });
            var resume = HPDAIFunctionFactory.Create(async (_, context, ct) =>
            {
                using var branch = JsonDocument.Parse(JsonSerializer.Serialize(
                    new Dictionary<string, string> { ["child"] = LocalId, ["input"] = "Continue." }));
                ContinueResult = await SubAgentRuntime.ControlAsync("continue", branch.RootElement, context, ct);
                return "continued";
            }, new HPDAIFunctionFactoryOptions { Name = "continue_worker" });

            var builder = new AgentBuilder(
                new AgentConfig { Name = "parent", SystemInstructions = "Parent agent." },
                RecordingComposition.Create(Client, _calls));
            builder.Config.Clients.Chat = new ChatClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = "test",
                    Authentication = literalKey ? builder.RegisterExplicitApiKey(LiteralKey) : null
                },
                ModelName = "runtime-model"
            };
            builder.RuntimeOptions.ServerConfiguredTools = [invoke, resume];
            var parent = await builder
                .WithEventComposition(TestEventApplication.Composition)
                .WithSessionStore(store)
                .BuildAsync();
            await parent.CreateSessionAsync(ParentSession);
            return parent;
        }

        internal async Task RunParentAsync(Agent parent, SubAgentRunConfig? childRun = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await parent.RunAsync(new UserMessagesInputEvent
            {
                Messages = [new ChatMessage(ChatRole.User, "Delegate the work.")],
                SessionId = ParentThread.SessionId,
                ThreadId = ParentThread.ThreadId,
                SubAgentRunConfigs = childRun is null ? null : [childRun]
            }, timeout.Token);
        }
    }

    /// <summary>
    /// A "test" provider that accepts anonymous and API-key access and records, for every model call,
    /// which agent made it, the model its client was built for, and the API key it was built with.
    /// </summary>
    private static class RecordingComposition
    {
        internal static ProviderComposition Create(FakeChatClient client, ConcurrentQueue<ModelCall> calls) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration("test", ["local"], [ProviderClientFamily.Chat],
                        () => new Factory(client, calls))],
                    [],
                    [])
            ]);

        private sealed class Factory(FakeChatClient client, ConcurrentQueue<ModelCall> calls)
            : TestChatClientProvider(client), IProviderClientFactory<IChatClient>
        {
            ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
                ProviderClientConstructionContext context,
                CancellationToken cancellationToken)
            {
                var key = context.CredentialBinding is ProviderCredentialBindingContext.ConstructionTime
                {
                    Lease.Credential: ProviderCredential.ApiKey apiKey
                }
                    ? new string(apiKey.Value.Value.Span)
                    : null;
                return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
                {
                    Client = new Recording(client, calls, context.EffectiveConfig.ModelName, key),
                    Owner = ProviderClientConstructionUtilities.Own()
                });
            }
        }

        private sealed class Recording(IChatClient inner, ConcurrentQueue<ModelCall> calls, string? model, string? key)
            : DelegatingChatClient(inner)
        {
            public override Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                Record(messages, options);
                return base.GetResponseAsync(messages, options, cancellationToken);
            }

            public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                Record(messages, options);
                return base.GetStreamingResponseAsync(messages, options, cancellationToken);
            }

            // The parent and child share one scripted client; the system prompt tells them apart.
            private void Record(IEnumerable<ChatMessage> messages, ChatOptions? options)
            {
                var agent = options?.Instructions?.Contains("Child agent.", StringComparison.Ordinal) == true ||
                    messages.Any(message => message.Text.Contains("Child agent.", StringComparison.Ordinal))
                    ? "child"
                    : "parent";
                calls.Enqueue(new ModelCall(agent, model, key));
            }

            protected override void Dispose(bool disposing)
            {
                // The scripted client is shared by every construction and outlives each agent.
            }
        }

        private sealed class Descriptor : IProviderDescriptor
        {
            private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
            public string ProviderKey => "test";
            public string DisplayName => "Test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families { get; } =
                new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = Family };
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                        {
                            [ProviderClientFamily.Chat] = Family
                        },
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                            },
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.ApiKey,
                                DefaultSecretKey = "test:ApiKey",
                                SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
