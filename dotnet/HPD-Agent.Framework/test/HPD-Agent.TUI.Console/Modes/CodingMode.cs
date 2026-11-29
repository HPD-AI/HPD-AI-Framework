using HPD.Agent.Sandbox;
using HPD.Environment.HostProcess;
using HPD.Environment.Contracts;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.TUI.Runtime;
using HPD.Agent.TUI.Composition;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Console.Modes;

internal static class CodingMode
{
    public static async Task RunAsync(string[] args)
    {
        var options = ModeOptions.Parse(args, "agent", "session", "thread", "model", "workspace", "list-tools");
        var agentId = options.Get("agent", "tui-coding-agent");
        var sessionId = options.Get("session", "local-session");
        var threadId = options.Get("thread", "main");
        var model = options.Get("model", "qwen/qwen3.7-plus");
        var workspacePath = Path.GetFullPath(options.Get("workspace", Directory.GetCurrentDirectory()));
        if (!Directory.Exists(workspacePath))
        {
            global::System.Console.Error.WriteLine($"Workspace does not exist: {workspacePath}");
            System.Environment.ExitCode = 2;
            return;
        }

        var providers = ConsoleProviderContext.Create();

        const string agentName = "TUI Coding Agent";
        await using var agent = await providers.CreateRuntimeBuilder()
            .WithSandbox(new HostProcessProviderModule(), new SandboxSessionRequest
            {
                Isolation = ProcessIsolationPolicy.Default,
                Workspaces = [SandboxWorkspaceRequest.HostDirectory(workspacePath)],
            })
            .WithPermissions()
            .AddAgent(agentId, new AgentConfig { Name = agentName }
                .WithInstructions("You are a coding agent. Be concise, inspect before editing, and explain code changes clearly.")
                .WithProvider("openrouter", model)
                .WithToolHarness<CodingToolHarness>())
            .BuildAsync();

        if (options.Has("list-tools"))
        {
            var tools = (await agent.InspectCapabilitiesAsync(agentId)).Functions
                .Select(tool => tool.Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();

            global::System.Console.WriteLine($"Agent: {agentName}");
            global::System.Console.WriteLine("Coding tools:");
            foreach (var tool in tools)
                global::System.Console.WriteLine($"- {tool}");

            return;
        }

        var scope = new AgentTuiRuntimeScope(agentId, sessionId, threadId);
        await using var runtime = new InMemoryAgentTuiRuntime(agent, scope);
        await using var app = HpdAgentTuiApp.Create(
            runtime,
            new DirectAgentTuiExecutionTarget(scope),
            tui => tui
                .AddAgentTuiDefaults()
                .AddConsoleBranding("coding")
                .AddConsoleModelsDevModelSelection(providers)
                .SetRunConfigComposer(_ => new AgentTuiInputRunConfig(
                    providers.ModelSelection.ToRunConfig() ?? new AgentRunConfig()))
                .AddConsoleProviderCommands(providers)
                .AddConsoleCodingAgent());
        await app.RunAsync();
    }
}
