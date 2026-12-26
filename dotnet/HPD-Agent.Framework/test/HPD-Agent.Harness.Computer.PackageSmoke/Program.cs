using System.Runtime.CompilerServices;
using HPD.Agent;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;

// An app that has the computer harness from its packages and nothing else of this repository: an agent on a desktop of its
// own looks at an app and presses a button in it. The model is a script. Names no helper and no path: what the packages
// bring has to be enough.
if (args is not [var python, var fixture]) { Console.Error.WriteLine("usage: App <python> <gtk_fixture.py>"); return 2; }

var desktop = new SandboxSessionRequest
{
    Isolation = ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
    },
}.WithHostDesktop(new HostDesktopOptions(
    Apps: [new HostDesktopApp("fixture", [python, fixture])],
    ReadablePaths: [Path.GetDirectoryName(Path.GetFullPath(fixture))!]));

var results = new List<string>();
var model = new ScriptedModel();
var agent = new AgentConfig { Name = "operator", MaxAgenticIterations = 10 }
    .WithChatClient(model)
    .WithToolHarness<ComputerToolHarness>();
await using (var runtime = await new AgentRuntimeBuilder()
    .WithSandbox(new HostProcessProviderModule(), desktop)
    .AddAgent("operator", agent)
    .BuildAsync())
{
    runtime.Subscribe<ToolCallResultEvent>(e => { lock (results) results.Add(e.Result.Text ?? ""); });
    var session = (await runtime.CreateSessionAsync()).SessionId;
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    await runtime.RunAsync("Press the fixture's button.", session, runConfig: new AgentRunConfig
    {
        Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove },
    }, cancellationToken: limit.Token);
}

foreach (var result in results) Console.WriteLine("<- " + (result.Length > 600 ? result[..600] + "…" : result));
var ok = results.Any(r => r.Contains("HPD A11y Fixture", StringComparison.Ordinal))
    && results.Any(r => r.Contains("Fixture status: removed Item one", StringComparison.Ordinal))
    && model.Tools.Contains("Act") && !model.Tools.Contains("Observe") && !model.Tools.Contains("Capture");
Console.WriteLine("tools: " + string.Join(", ", model.Tools));
Console.WriteLine(ok ? "PACKAGE SMOKE OK" : "FAIL the agent did not see the app and press its button");
return ok ? 0 : 1;

/// <summary>Opens the harness, waits for the window and presses the button, whose answer shows what the app then says.</summary>
sealed class ScriptedModel : IChatClient
{
    private static readonly (string Tool, string Arguments)[] Script =
    [
        (nameof(ComputerToolHarness), "{}"),
        ("Act", """{"request":{"steps":[{"step":"wait","until":{"window":{"titleContains":"HPD A11y Fixture"}},"timeoutMs":15000}]}}"""),
        ("Act", """{"request":{"window":"w1","steps":[{"step":"press","find":{"role":"button","name":"Remove","nth":0}}]}}"""),
    ];
    private int _next;
    public IReadOnlyList<string> Tools { get; private set; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Next())));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        Tools = [.. (options?.Tools ?? []).Select(t => t.Name)];
        yield return new ChatResponseUpdate(ChatRole.Assistant, Next());
    }

    private IList<AIContent> Next()
    {
        var turn = _next++;
        if (turn >= Script.Length) return [new TextContent("done")];
        var (tool, arguments) = Script[turn];
        return [new FunctionCallContent($"call{turn}", tool, System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments))];
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
