using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

public sealed class CodingNestedRunWorkspaceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>A function that starts a run without a config must not escape the read-only workspace.</summary>
    [Fact(Skip = "Open defect: derived work does not keep its origin run config yet (proposal 054).")]
    public async Task RunStartedByAFunctionWithoutAConfig_CannotWriteOutsideTheCallersWorkspace()
    {
        var root = Directory.CreateTempSubdirectory("hpd-nested-workspace-");
        try
        {
            var writable = Directory.CreateDirectory(Path.Combine(root.FullName, "default")).FullName;
            var review = Directory.CreateDirectory(Path.Combine(root.FullName, "review")).FullName;
            var client = new NestedClient();
            AgentRuntime? runtime = null;
            string? callerWorkspace = null;
            var followUp = HPDAIFunctionFactory.Create(async (_, context, token) =>
            {
                callerWorkspace = context.RunConfig.Workspace?.Id;
                var other = (await runtime!.CreateSessionAsync()).SessionId;
                await runtime.RunAsync("nested write", other, cancellationToken: token);
                return "followed up";
            }, new() { Name = "FollowUp", Description = "Starts another run." });

            await using var built = await new AgentRuntimeBuilder(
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
                    .WithToolHarness<CodingToolHarness>()
                    .WithNativeFunction(followUp))
                .BuildAsync();
            runtime = built;

            var sessionId = (await built.CreateSessionAsync()).SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await built.RunAsync(
                "Follow up.",
                sessionId,
                runConfig: new AgentRunConfig { Workspace = new AgentWorkspaceReference("review") },
                cancellationToken: timeout.Token);

            output.WriteLine("caller workspace: " + callerWorkspace);
            output.WriteLine("nested write: " + client.NestedWriteResult);
            foreach (var file in Directory.EnumerateFiles(root.FullName, "*.txt", SearchOption.AllDirectories))
                output.WriteLine("on disk: " + Path.GetRelativePath(root.FullName, file));

            // Controls: the function ran under the caller's config, and the nested run tried to write.
            Assert.Equal("review", callerWorkspace);
            Assert.NotNull(client.NestedWriteResult);
            Assert.False(File.Exists(Path.Combine(writable, "nested.txt")),
                "A run started inside a function wrote to the writable default workspace.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class NestedClient : IChatClient
    {
        internal string? NestedWriteResult { get; private set; }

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

            if (list.Any(m => m.Role == ChatRole.User && m.Text == "nested write"))
            {
                if (results.LastOrDefault(r => r.CallId == "nested") is { } written)
                {
                    NestedWriteResult = written.Result?.ToString();
                    yield return Text("done");
                }
                else if (tools.Contains("WriteFile"))
                    yield return Call("nested", "WriteFile", new { path = "nested.txt", content = "nested" });
                else
                    yield return Call("expand", nameof(CodingToolHarness), new { });
                yield break;
            }

            if (results.Any(r => r.CallId == "follow-up"))
                yield return Text("done");
            else
                yield return Call("follow-up", "FollowUp", new { });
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
