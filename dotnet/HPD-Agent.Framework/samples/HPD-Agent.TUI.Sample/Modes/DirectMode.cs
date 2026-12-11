using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Terminal;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>
/// An in-process agent runtime that talks to OpenRouter (or any provider picked with /model). Sessions and agents are
/// stored under <c>.hpd-tui-sample</c> in the current directory.
/// </summary>
internal static class DirectMode
{
    private const string DataFolder = ".hpd-tui-sample";
    private const string Provider = "openrouter";

    public static async Task RunAsync(string[] args)
    {
        var options = Options.Parse(args, "agent", "session", "thread", "model");
        var agentId = options.Get("agent", "assistant");
        var model = options.Get("model", "qwen/qwen3.7-plus");
        var providers = ProviderSetup.Create();
        var data = Path.Combine(Directory.GetCurrentDirectory(), DataFolder);

        var runtime = await providers.CreateRuntimeBuilder()
            .WithFileSessionStore(Path.Combine(data, "sessions"))
            .WithAgentStore(Path.Combine(data, "agents"))
            .WithPermissions()
            .AddAgent(agentId, new AgentConfig { Name = agentId, AllowUserQuestions = true }
                .WithInstructions("You are a direct in-process HPD Agent. Be concise and helpful.")
                .WithProvider(Provider, model), isDefault: true)
            .BuildAsync();
        await using var host = new HPDAgentHost(runtime);

        // --session opens that session's first thread unless --thread names another; without it the first message
        // starts a new session.
        var target = options.Get("session") is { } session
            ? ThreadTarget.Existing(
                session,
                options.Get("thread") ?? (await runtime.OpenSessionAsync(session)).ThreadId,
                agentId)
            : ThreadTarget.Draft(agentId);
        var settings = new ChatSettings(
            HPDAgentHostingServices.Create(host),
            agentId,
            target,
            "direct",
            new SelectedModel(Provider, model),
            providers);

        ChatApp app;
        try
        {
            app = await ChatApp.CreateAsync(settings, new ConsoleTerminal());
        }
        catch (InvalidOperationException exception) when (!target.IsDraft)
        {
            Console.Error.WriteLine($"Could not open session {target.SessionId}, thread {target.ThreadId}: {exception.Message}");
            System.Environment.ExitCode = 1;
            return;
        }

        await using (app)
            await app.RunAsync();
    }
}
