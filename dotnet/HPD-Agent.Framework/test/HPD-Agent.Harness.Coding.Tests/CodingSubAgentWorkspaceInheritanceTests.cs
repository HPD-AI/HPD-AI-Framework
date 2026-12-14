using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

public sealed class CodingSubAgentWorkspaceInheritanceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>An explicit subagent run configuration may still give the child another workspace.</summary>
    [RequiresBubblewrapFact]
    public Task SubAgentRunConfigWorkspace_OverridesTheInheritedWorkspace() => RunAsync(childWorkspace: "build");

    /// <summary>A parent run limited to a read-only workspace must not be able to write through a subagent.</summary>
    [RequiresBubblewrapFact]
    public Task SubAgentOfAReadOnlyRun_CannotWriteToTheDefaultWorkspace() => RunAsync(childWorkspace: null);

    private async Task RunAsync(string? childWorkspace)
    {
        var root = Directory.CreateTempSubdirectory("hpd-subagent-workspace-");
        try
        {
            var writable = Directory.CreateDirectory(Path.Combine(root.FullName, "default")).FullName;
            var review = Directory.CreateDirectory(Path.Combine(root.FullName, "review")).FullName;
            var client = new WritingClient();
            await using var runtime = await new AgentRuntimeBuilder(
                    CodingSubAgentInvocationTests.ScriptedProvider.Composition(client))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithFileSessionStore(Path.Combine(root.FullName, "sessions"))
                .WithPermissions(AuthorizationMode.Bypass)
                .WithSandbox(
                    new HostProcessProviderModule(),
                    HostProcessSandbox.ForDirectory(writable),
                    (workspace, _) => ValueTask.FromResult(workspace.Id == "review"
                        ? HostProcessSandbox.ForDirectory(review, readOnly: true)
                        : workspace.Id == "build"
                            ? HostProcessSandbox.ForDirectory(writable)
                            : throw new InvalidOperationException("Unknown workspace.")))
                .AddAgent("parent", new AgentConfig { Name = "parent", MaxAgenticIterations = 8 }
                    .WithProvider(CodingSubAgentInvocationTests.ScriptedProvider.Key, "scripted-model", "sk-test")
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var first = (await runtime.CreateSessionAsync()).Key;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync(
                new UserMessagesInputEvent
                {
                    Messages = [new ChatMessage(ChatRole.User, "Write a file.")],
                    SessionId = first.SessionId,
                    ThreadId = first.ThreadId,
                    RunConfig = new AgentRunConfig { Workspace = new AgentWorkspaceReference("review") },
                    SubAgentRunConfigs = childWorkspace is null
                        ? null
                        : [new SubAgentRunConfig { Workspace = new AgentWorkspaceReference(childWorkspace) }]
                },
                timeout.Token);

            output.WriteLine("parent write: " + client.ParentWriteResult);
            output.WriteLine("child write: " + client.ChildWriteResult);
            foreach (var file in Directory.EnumerateFiles(root.FullName, "*.txt", SearchOption.AllDirectories))
                output.WriteLine("on disk: " + Path.GetRelativePath(root.FullName, file));

            // Controls: both writes were attempted, and the parent's own write was refused.
            Assert.NotNull(client.ParentWriteResult);
            Assert.NotNull(client.ChildWriteResult);
            Assert.False(File.Exists(Path.Combine(review, "parent.txt")));
            Assert.False(File.Exists(Path.Combine(writable, "parent.txt")));

            Assert.False(File.Exists(Path.Combine(review, "child.txt")));
            Assert.True(File.Exists(Path.Combine(writable, "child.txt")) == (childWorkspace is not null),
                "A subagent writes only where its inherited or explicitly configured workspace allows.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>The turn a finished background subagent starts must stay in the originating run's workspace.</summary>
    [Fact(Skip = "Open defect: derived work does not keep its origin run config yet (proposal 054).")]
    public async Task BackgroundCompletionTurn_StaysInTheRunsReadOnlyWorkspace()
    {
        var root = Directory.CreateTempSubdirectory("hpd-background-workspace-");
        try
        {
            var writable = Directory.CreateDirectory(Path.Combine(root.FullName, "default")).FullName;
            var review = Directory.CreateDirectory(Path.Combine(root.FullName, "review")).FullName;
            var client = new BackgroundClient();
            await using var runtime = await new AgentRuntimeBuilder(
                    CodingSubAgentInvocationTests.ScriptedProvider.Composition(client))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithFileSessionStore(Path.Combine(root.FullName, "sessions"))
                .WithPermissions(AuthorizationMode.Bypass)
                .WithSandbox(
                    new HostProcessProviderModule(),
                    HostProcessSandbox.ForDirectory(writable),
                    (_, _) => ValueTask.FromResult(HostProcessSandbox.ForDirectory(review, readOnly: true)))
                .AddAgent("parent", new AgentConfig { Name = "parent", MaxAgenticIterations = 8 }
                    .WithProvider(CodingSubAgentInvocationTests.ScriptedProvider.Key, "scripted-model", "sk-test")
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var sessionId = (await runtime.CreateSessionAsync()).SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync(
                "Start background work.",
                sessionId,
                runConfig: new AgentRunConfig { Workspace = new AgentWorkspaceReference("review") },
                cancellationToken: timeout.Token);
            // The child finishes only now, so its completion cannot join the turn above.
            client.FinishChild.SetResult();
            var result = await client.AfterWrite.Task.WaitAsync(timeout.Token);

            output.WriteLine("write after background completion: " + result);
            foreach (var file in Directory.EnumerateFiles(root.FullName, "*.txt", SearchOption.AllDirectories))
                output.WriteLine("on disk: " + Path.GetRelativePath(root.FullName, file));

            Assert.False(File.Exists(Path.Combine(writable, "after.txt")),
                "The completion turn wrote to the writable default workspace although the run was read-only.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class BackgroundClient : IChatClient
    {
        private int _parentRequests;
        internal TaskCompletionSource FinishChild { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> AfterWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var list = messages.ToList();
            var results = list.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
            var tools = options?.Tools?.OfType<AIFunction>().Select(t => t.Name).ToArray() ?? [];

            if (tools.Contains("Parent"))
            {
                await FinishChild.Task.WaitAsync(cancellationToken);
                if (results.Any(r => r.CallId == "child-complete"))
                    yield return Text("done");
                else
                    yield return Call("child-complete", "Parent",
                        new { request = new { action = "complete", report = "background-report" } });
                yield break;
            }

            if (results.LastOrDefault(r => r.CallId == "after-write") is { } written)
            {
                AfterWrite.TrySetResult(written.Result?.ToString() ?? "");
                yield return Text("done");
                yield break;
            }

            if (list.Any(m => m.Role != ChatRole.Assistant && m.Text.Contains("background-report", StringComparison.Ordinal)))
            {
                yield return tools.Contains("WriteFile")
                    ? Call("after-write", "WriteFile", new { path = "after.txt", content = "after" })
                    : Call("after-expand", nameof(CodingToolHarness), new { });
                yield break;
            }

            switch (++_parentRequests)
            {
                case 1:
                    yield return Call("expand", nameof(CodingToolHarness), new { });
                    break;
                case 2:
                    yield return Call("invoke", "SubAgents", new
                    {
                        invocation = new { mode = "background" },
                        arguments = new { request = new { action = "worker", input = "Work.", context = "fresh" } }
                    });
                    break;
                default:
                    yield return Text("started");
                    break;
            }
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

    private sealed class WritingClient : IChatClient
    {
        private int _parentRequests;
        internal string? ParentWriteResult { get; private set; }
        internal string? ChildWriteResult { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
            string? ResultOf(string id) => results.LastOrDefault(r => r.CallId == id)?.Result?.ToString();
            var tools = options?.Tools?.OfType<AIFunction>().Select(t => t.Name).ToArray() ?? [];

            if (tools.Contains("Parent"))
            {
                if (ResultOf("child-write") is { } written)
                {
                    ChildWriteResult = written;
                    yield return Call("child-complete", "Parent", new { request = new { action = "complete", report = "done" } });
                }
                else if (tools.Contains("WriteFile"))
                    yield return Call("child-write", "WriteFile", new { path = "child.txt", content = "from child" });
                else if (ResultOf("child-expand") is null)
                    yield return Call("child-expand", nameof(CodingToolHarness), new { });
                else
                    yield return Text("no write tool: " + string.Join(",", tools));
                yield break;
            }

            ParentWriteResult ??= ResultOf("parent-write");
            switch (++_parentRequests)
            {
                case 1:
                    yield return Call("parent-expand", nameof(CodingToolHarness), new { });
                    break;
                case 2:
                    yield return Call("parent-write", "WriteFile", new { path = "parent.txt", content = "from parent" });
                    break;
                case 3:
                    yield return Call("invoke-worker", "SubAgents", new
                    {
                        invocation = new { mode = "synchronous" },
                        arguments = new { request = new { action = "worker", input = "Write child.txt.", context = "fresh" } }
                    });
                    break;
                default:
                    yield return Text("done");
                    break;
            }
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
