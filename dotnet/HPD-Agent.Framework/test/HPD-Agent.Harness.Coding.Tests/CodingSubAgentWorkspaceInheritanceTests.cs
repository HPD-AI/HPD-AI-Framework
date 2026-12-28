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
    /// <summary>The turn a finished background subagent starts must keep the originating run's limits.</summary>
    [Fact(Skip = "Open defect: derived work does not keep its origin run config yet (proposal 054).")]
    public async Task BackgroundCompletionTurn_KeepsTheRunsLimits()
    {
        var root = Directory.CreateTempSubdirectory("hpd-background-workspace-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
            var client = new BackgroundClient();
            await using var runtime = await new AgentRuntimeBuilder(
                    CodingSubAgentInvocationTests.ScriptedProvider.Composition(client))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithFileSessionStore(Path.Combine(root.FullName, "sessions"))
                .WithPermissions(AuthorizationMode.Bypass)
                .WithEnvironment(new LocalEnvironment(project))
                .AddAgent("parent", new AgentConfig { Name = "parent", MaxAgenticIterations = 8 }
                    .WithProvider(CodingSubAgentInvocationTests.ScriptedProvider.Key, "scripted-model", "sk-test")
                    .WithToolHarness<CodingToolHarness>())
                .BuildAsync();

            var sessionId = (await runtime.CreateSessionAsync()).SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync(
                "Start background work.",
                sessionId,
                runConfig: new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } },
                cancellationToken: timeout.Token);
            // The child finishes only now, so its completion cannot join the turn above.
            client.FinishChild.SetResult();
            var result = await client.AfterWrite.Task.WaitAsync(timeout.Token);

            output.WriteLine("write after background completion: " + result);
            foreach (var file in Directory.EnumerateFiles(root.FullName, "*.txt", SearchOption.AllDirectories))
                output.WriteLine("on disk: " + Path.GetRelativePath(root.FullName, file));

            Assert.False(File.Exists(Path.Combine(project, "after.txt")),
                "The completion turn wrote although the run was read-only.");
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
}
