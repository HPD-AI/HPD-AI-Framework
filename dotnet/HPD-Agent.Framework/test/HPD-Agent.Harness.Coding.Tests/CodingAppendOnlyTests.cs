using System.Runtime.CompilerServices;
using HPD.Agent.Permissions;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>
/// The system prompt and the tools come before every message, so a change in them makes the provider read the whole request
/// again (067). While the harness is open neither may change.
/// </summary>
public sealed class CodingAppendOnlyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileTheHarnessIsOpen_EachRequestStartsWithTheOneBefore(bool collapsed)
    {
        var root = Directory.CreateTempSubdirectory("hpd-append-only-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "a.txt"), "hello\n");
            var client = new Client();
            var config = new AgentConfig { Name = "coder", MaxAgenticIterations = 8 }
                .WithProvider(CodingSubAgentInvocationTests.ScriptedProvider.Key, "scripted-model", "sk-test")
                .WithToolHarness<CodingToolHarness>()
                .ConfigureHarnessCollapsing(settings => settings with { Enabled = collapsed });
            await using var runtime = await new AgentRuntimeBuilder(CodingSubAgentInvocationTests.ScriptedProvider.Composition(client))
                .WithEventComposition(CodingEventTestCodec.Composition)
                .WithSessionStore(new InMemorySessionStore(CodingEventTestCodec.Codec))
                .WithPermissions(AuthorizationMode.Bypass)
                .WithSandbox(new HostProcessProviderModule(), HostProcessSandbox.ForDirectory(root.FullName))
                .AddAgent("coder", config)
                .BuildAsync();
            var session = (await runtime.CreateSessionAsync()).SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            await runtime.RunAsync("read it", session, cancellationToken: timeout.Token);
            await runtime.RunAsync("and again", session, cancellationToken: timeout.Token);

            var open = client.Requests.Where(static request => request.Tools.Contains(nameof(CodingToolHarness.ReadFile))).ToList();
            Assert.Equal(4, open.Count);
            Assert.All(open, request => Assert.Equal(open[0].Instructions, request.Instructions));
            Assert.All(open, request => Assert.Equal(open[0].Tools, request.Tools));
            if (collapsed)
                Assert.Contains("<environment_context>", open[0].Instructions);
            // Within a turn. A new turn starts with the harness closed, which changes the tools and so the whole request.
            foreach (var (before, after) in new[] { (open[0], open[1]), (open[2], open[3]) })
                Assert.Equal(before.Messages, after.Messages.Take(before.Messages.Count));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed record Request(string? Instructions, IReadOnlyList<string> Tools, IReadOnlyList<string> Messages);

    /// <summary>Opens the harness when it is closed, reads the file once a turn, and answers.</summary>
    private sealed class Client : IChatClient
    {
        internal List<Request> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var tools = options?.Tools?.Select(static tool => tool.Name).ToList() ?? [];
            Requests.Add(new Request(options?.Instructions, tools, messages.Select(static message => message.Role + ": " + string.Join(" | ",
                message.Contents.Select(static content => content switch
                {
                    TextContent text => text.Text,
                    FunctionCallContent call => "call " + call.CallId,
                    FunctionResultContent result => "result " + result.CallId + " " + result.Result,
                    _ => content.GetType().Name
                }))).ToList()));
            var turn = messages.Reverse().TakeWhile(static message => message.Role != ChatRole.User).ToList();
            var id = "call-" + Requests.Count;
            AIContent content = !tools.Contains(nameof(CodingToolHarness.ReadFile))
                ? new FunctionCallContent(id, nameof(CodingToolHarness), new Dictionary<string, object?>())
                : turn.SelectMany(static message => message.Contents).OfType<FunctionCallContent>().Any(static call => call.Name == nameof(CodingToolHarness.ReadFile))
                    ? new TextContent("done")
                    : new FunctionCallContent(id, nameof(CodingToolHarness.ReadFile), new Dictionary<string, object?> { ["path"] = "a.txt" });
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content])
            {
                FinishReason = content is TextContent ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls
            };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
