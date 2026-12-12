using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Sample.Demo;
using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Terminal;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>
/// A real in-process agent runtime whose model is <see cref="DemoChatClient"/>: no API key, nothing stored on disk.
/// </summary>
internal static class DemoMode
{
    public const string AgentId = "demo-agent";
    private const string Model = "demo-script";

    public static async Task RunAsync(string[] args)
    {
        Options.Parse(args);
        var providers = ProviderSetup.Create();
        await using var backend = ChatBackend.InProcess(await CreateHostAsync(providers), providers, AgentId, "demo");
        await using var app = await ChatApp.CreateAsync(Settings(backend), new ConsoleTerminal());
        await app.RunAsync();
    }

    /// <summary>The runtime behind the demo, with one agent that has a tool needing permission and can ask questions.</summary>
    public static async Task<HPDAgentHost> CreateHostAsync(ProviderSetup providers)
    {
        var runtime = await Configure(providers.CreateRuntimeBuilder()).BuildAsync();
        return new HPDAgentHost(runtime);
    }

    /// <summary>The demo's runtime recipe: in memory, permissions, and the scripted agent. Shared with <c>serve</c>.</summary>
    public static AgentRuntimeBuilder Configure(AgentRuntimeBuilder builder)
    {
        var saveNote = HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("Saved."),
            new HPDAIFunctionFactoryOptions
            {
                Name = DemoChatClient.SaveNoteTool,
                Description = "Saves a note for the user.",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Save a note")
            });
        var config = new AgentConfig { Name = AgentId, AllowUserQuestions = true }
            .WithInstructions("You are the demo agent.")
            // The provider is only named so the definition is complete; the scripted client answers instead.
            .WithProvider("openrouter", Model)
            .WithChatClient(new DemoChatClient())
            .WithNativeFunction(saveNote);

        return builder
            .WithInMemorySessionStore()
            .WithPermissions()
            .AddAgent(AgentId, config, isDefault: true);
    }

    public static ChatSettings Settings(ChatBackend backend)
        => backend.Settings(ThreadTarget.Draft(AgentId), new SelectedModel(null, Model));
}
