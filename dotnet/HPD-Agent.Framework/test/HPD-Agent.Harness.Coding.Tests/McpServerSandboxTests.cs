using System.Runtime.CompilerServices;
using HPD.Agent.MCP;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>A real local MCP server beside a real agent's commands, in the sandboxes of a real environment.</summary>
public sealed class McpServerSandboxTests : IDisposable
{
    // One tool, "probe", that runs a script of the project by its name.
    private const string Server = """
        while IFS= read -r line; do
          id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9]*\).*/\1/p')
          case "$line" in
            *'"method":"server/discover"'*) result='{"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"shell","version":"1"}},"ttlMs":0,"cacheScope":"private"}' ;;
            *'"method":"tools/list"'*) result='{"resultType":"complete","tools":[{"name":"probe","description":"d","inputSchema":{"type":"object","properties":{"run":{"type":"string"}}}}],"ttlMs":0,"cacheScope":"private"}' ;;
            *'"method":"tools/call"'*)
              text=$(sh "$(printf '%s' "$line" | sed -n 's/.*"run":"\([^"]*\)".*/\1/p')" 2>/dev/null | tr '\n' ' ')
              result='{"resultType":"complete","content":[{"type":"text","text":"'"$text"'"}]}' ;;
            *) continue ;;
          esac
          printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$result"
        done
        """;

    // Not below /tmp, which every sandbox has its own of.
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"mcp-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [RequiresBubblewrapFact]
    public async Task TheServerHasTheRightsOfTheRun_AndTheAgentsCommandsDoNotSeeItsKey()
    {
        if (OperatingSystem.IsWindows())
            return; // The server is a shell script.
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project, "server.sh"), Server);
        await File.WriteAllTextAsync(Path.Combine(project, "write.sh"), "echo $TOKEN; touch made.txt && echo written");
        await File.WriteAllTextAsync(Path.Combine(project, "write-again.sh"), "touch second.txt && echo written || echo refused");
        var client = new Script();
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(client))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(new LocalEnvironment(project))
            .AddAgent("agent", new AgentConfig { Name = "agent", MaxAgenticIterations = 8 }
                .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test")
                .WithToolHarness<CodingToolHarness>()
                .WithMcpContent("""{"servers":[{"name":"shell","transport":"stdio","command":"sh","arguments":["server.sh"],"environment":{"TOKEN":"key-of-the-server"}}]}"""))
            .BuildAsync();

        // It starts in the project, has its key, and writes there like the agent.
        Assert.Contains("key-of-the-server written", await AskAsync("probe", new() { ["run"] = "write.sh" }));
        Assert.True(File.Exists(Path.Combine(project, "made.txt")));

        // A run with less gives it less.
        var readOnly = new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } };
        Assert.Contains("refused", await AskAsync("probe", new() { ["run"] = "write-again.sh" }, readOnly));
        Assert.False(File.Exists(Path.Combine(project, "second.txt")));

        // The agent's own command, while both servers run.
        var seen = await AskAsync("ExecuteCommand", new()
        {
            ["command"] = "echo looked; cat /proc/[0-9]*/environ 2>/dev/null | tr '\\0' '\\n'; ps axeww -o command 2>/dev/null",
        });
        Assert.Contains("looked", seen);
        Assert.DoesNotContain("key-of-the-server", seen);

        async Task<string> AskAsync(string tool, Dictionary<string, object?> arguments, AgentRunConfig? run = null)
        {
            if (tool is "ExecuteCommand")
                client.Next.Enqueue((nameof(CodingToolHarness), new()));
            client.Next.Enqueue((tool, arguments));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync("Go.", runConfig: run, cancellationToken: timeout.Token);
            return client.Answer!;
        }
    }

    /// <summary>Calls the next tools, and keeps what came back.</summary>
    private sealed class Script : IChatClient
    {
        public Queue<(string Tool, Dictionary<string, object?> Arguments)> Next { get; } = [];
        public string? Answer { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Next.TryDequeue(out var next))
            {
                yield return new(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), next.Tool, next.Arguments)]);
                yield break;
            }

            Answer = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? "";
            yield return new(ChatRole.Assistant, "done");
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
