using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Permissions;
using HPD.Agent.Planning;
using HPD.Agent.Providers;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

public sealed class CodingSubAgentInvocationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [RequiresBubblewrapTheory]
    [InlineData("synchronous")]
    [InlineData("background")]
    public async Task CodingSubAgent_RunsInTheSandboxAndReturnsItsReport(string invocationMode)
    {
        var root = Directory.CreateTempSubdirectory("hpd-coding-subagent-");
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root.FullName, "workspace"));
            var client = new ScriptedClient(invocationMode);
            // Mirrors a provider configured with an inline key, such as WithOpenAI(model, apiKey: literal).
            await using var agent = await new AgentRuntimeBuilder(ScriptedProvider.Composition(client))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithFileSessionStore(Path.Combine(root.FullName, "sessions"))
                .WithPermissions(AuthorizationMode.Bypass)
                .WithSandbox(new HostProcessProviderModule(), HostProcessSandbox.ForDirectory(workspace.FullName))
                .AddAgent("coding-parent", new AgentConfig { Name = "coding-parent", MaxAgenticIterations = 8 }
                    .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-literal-coding-subagent-key")
                    .WithPlanMode()
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var sessionId = (await agent.CreateSessionAsync()).SessionId;
            await agent.RunAsync("Use the explorer.", sessionId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await client.ParentSawResult.Task.WaitAsync(timeout.Token); }
            finally
            {
                foreach (var line in client.Log) output.WriteLine(line);
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, "sessions"), "*.events", SearchOption.AllDirectories))
                {
                    output.WriteLine("== " + file);
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync() is { } l)
                    {
                        var t = System.Text.RegularExpressions.Regex.Match(l, "\"type\":\"([A-Z_]+)\"").Groups[1].Value;
                        output.WriteLine(t is "TOOL_CALL_RESULT" or "AGENT_OPERATION_TRANSITIONED" or "SUBAGENT_INVOCATION_STARTED" ? l[..Math.Min(l.Length, 1500)] : "  " + t);
                    }
                }
            }

            Assert.True(client.ChildRequests > 0, "The child never reached its model.");
            Assert.Contains("Parent", client.ChildToolNames);
            Assert.Contains("child-report-23", client.ParentSawResult.Task.Result);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>A provider whose every chat client is the shared scripted client.</summary>
    internal static class ScriptedProvider
    {
        internal const string Key = "scripted";

        internal static ProviderComposition Composition(IChatClient client) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration(Key, ["local"], [ProviderClientFamily.Chat],
                        () => new Factory(client))],
                    [],
                    [])
            ]);

        private sealed class Factory(IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
        {
            public string ProviderKey => Key;
            public string DisplayName => "Scripted";

            public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
                ProviderClientCredentialBinding.ConstructionTime;

            public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
                ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
                ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
                {
                    Client = client,
                    Owner = ProviderClientConstructionUtilities.Own()
                });

            public IProviderErrorHandler CreateErrorHandler() => new GenericErrorHandler();

            public ProviderMetadata GetMetadata() => new()
            {
                ProviderKey = Key,
                DisplayName = DisplayName,
                Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new()
                    {
                        Family = ProviderClientFamily.Chat,
                        Capabilities = new Dictionary<string, object?>
                        {
                            ["SupportsStreaming"] = true,
                            ["SupportsFunctionCalling"] = true
                        }
                    }
                }
            };

            public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
                ProviderValidationResult.Success();
        }

        private sealed class Descriptor : IProviderDescriptor
        {
            private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
            public string ProviderKey => Key;
            public string DisplayName => "Scripted";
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
                                Kind = ProviderAuthenticationKind.ApiKey,
                                IsDefault = true,
                                DefaultSecretKey = "scripted:ApiKey",
                                SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }

    private sealed class ScriptedClient(string invocationMode) : IChatClient
    {
        private int _parentRequests;
        private int _childRequests;
        internal int ChildRequests => Volatile.Read(ref _childRequests);
        internal ConcurrentBag<string> ChildToolNames { get; } = [];
        internal ConcurrentQueue<string> Log { get; } = new();
        internal TaskCompletionSource<string> ParentSawResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var list = messages.ToList();
            var system = (options?.Instructions ?? string.Empty) + string.Join("\n",
                list.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
            var tools = options?.Tools?.OfType<AIFunction>().Select(t => t.Name).ToArray() ?? [];
            Log.Enqueue($"REQUEST child={system.Contains("focused codebase explorer")} tools=[{string.Join(",", tools)}] last={string.Join(" | ", list.TakeLast(2).Select(m => m.Role + ":" + string.Join(";", m.Contents.Select(c => c is FunctionResultContent r ? "result:" + r.Result : c.ToString()))))}");
            if (system.Contains("focused codebase explorer", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _childRequests);
                foreach (var tool in tools) ChildToolNames.Add(tool);
                if (tools.Contains("Parent") && !list.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
                {
                    yield return Call("child-complete", "Parent", new { request = new { action = "complete", report = "child-report-23" } });
                    yield break;
                }
                yield return Text("23");
                yield break;
            }

            // The synchronous result answers the call itself. A background terminal notification arrives as labelled text, at
            // the end of the last tool result or in a message of its own (AgentNotifications).
            var results = list.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .Where(r => r.CallId == "invoke-explore").ToList();
            var notified = string.Join("\n", list.SelectMany(m => m.Contents)
                .Select(c => c is FunctionResultContent r ? r.Result?.ToString() : (c as TextContent)?.Text)
                .Where(text => text?.Contains("<agent_notification", StringComparison.Ordinal) == true));
            var n = Interlocked.Increment(ref _parentRequests);
            if (n == 1)
            {
                yield return Call("expand-coding", nameof(CodingToolHarness), new { });
                yield break;
            }
            if (n == 2)
            {
                yield return Call("invoke-explore", "SubAgents", new
                {
                    invocation = new { mode = invocationMode },
                    arguments = new { request = new { action = "explore", input = "Reply with 17 + 6.", context = "fresh" } }
                });
                yield break;
            }
            var observed = string.Join("\n", results.Select(r => r.Result?.ToString())) + "\n" + notified;
            if (observed.Contains("child-report", StringComparison.Ordinal) ||
                observed.Contains("StoppedWithoutResult", StringComparison.Ordinal) ||
                observed.Contains("Failed", StringComparison.Ordinal))
                ParentSawResult.TrySetResult(observed);
            yield return Text("done");
        }

        private static ChatResponseUpdate Call(string id, string name, object args) => new()
        {
            Contents = [new FunctionCallContent(id, name,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))],
            FinishReason = ChatFinishReason.ToolCalls
        };

        private static ChatResponseUpdate Text(string text) => new()
        {
            Contents = [new TextContent(text)],
            FinishReason = ChatFinishReason.Stop
        };

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
