using HPD.Agent.TUI.Runtime;

namespace HPD.Agent.TUI.Console.Modes;

internal static class DirectMode
{
    public static async Task RunAsync(string[] args)
    {
        var options = ModeOptions.Parse(args, "agent", "session", "thread", "model");
        var agentId = options.Get("agent", "tui-direct-agent");
        var sessionId = options.Get("session", "local-session");
        var threadId = options.Get("thread", "main");
        var model = options.Get("model", "qwen/qwen3.7-plus");
        var providers = ConsoleProviderContext.Create();

        await using var agent = await providers.CreateRuntimeBuilder()
            .AddAgent(agentId, new AgentConfig()
                .WithInstructions("You are a direct in-process HPD Agent. Be concise and helpful.")
                .WithProvider("openrouter", model))
            .BuildAsync();

        var scope = new AgentTuiRuntimeScope(agentId, sessionId, threadId);
        await using var runtime = new InMemoryAgentTuiRuntime(agent, scope);
        await using var app = HpdAgentTuiApp.Create(
            runtime,
            new DirectAgentTuiExecutionTarget(scope),
            tui => tui
                .AddAgentTuiDefaults()
                .AddConsoleBranding("direct")
                .AddConsoleModelsDevModelSelection(providers)
                .AddConsoleProviderCommands(providers)
                .AddConsoleAgentChat());
        await app.RunAsync();
    }
}
