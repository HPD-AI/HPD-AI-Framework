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
    public const string DefaultModel = "qwen/qwen3.7-plus";

    public static async Task RunAsync(string[] args)
    {
        var options = Options.Parse(args, "agent", "session", "thread", "model");
        var agentId = options.Get("agent", "assistant");
        var model = options.Get("model", DefaultModel);
        var providers = ProviderSetup.Create();
        var data = Path.Combine(Directory.GetCurrentDirectory(), DataFolder);

        var runtime = await providers.CreateRuntimeBuilder()
            .WithFileSessionStore(Path.Combine(data, "sessions"))
            .WithAgentStore(Path.Combine(data, "agents"))
            .WithPermissions()
            .AddAgent(agentId, AssistantConfig(agentId, model), isDefault: true)
            .BuildAsync();
        await using var backend = ChatBackend.InProcess(new HPDAgentHost(runtime), providers, agentId, "direct");

        // --session opens that session's first thread unless --thread names another; without it the first message
        // starts a new session. The first thread comes from the sessions service, like any other client's would.
        ThreadTarget target;
        try
        {
            target = options.Get("session") is { } session
                ? ThreadTarget.Existing(session, options.Get("thread") ?? await FirstThreadAsync(backend, session), agentId)
                : ThreadTarget.Draft(agentId);
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            System.Environment.ExitCode = 1;
            return;
        }

        var settings = backend.Settings(target, new SelectedModel(Provider, model));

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

    /// <summary>The agent <c>direct</c> hosts, and <c>serve</c> hosts beside the demo agent.</summary>
    public static AgentConfig AssistantConfig(string agentId, string model)
        => new AgentConfig { Name = agentId, AllowUserQuestions = true }
            .WithInstructions("You are a direct in-process HPD Agent. Be concise and helpful.")
            .WithProvider(Provider, model);

    private static async Task<string> FirstThreadAsync(ChatBackend backend, string sessionId)
    {
        var session = await backend.Services.Sessions.GetSessionAsync(sessionId)
            ?? throw new InvalidOperationException($"No session {sessionId}.");
        return session.FirstThreadId
            ?? throw new InvalidOperationException($"Session {sessionId} has no thread; start one with /new.");
    }
}
