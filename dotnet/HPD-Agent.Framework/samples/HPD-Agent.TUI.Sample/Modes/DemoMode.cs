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
        await using var host = await CreateHostAsync(providers);
        await using var app = await ChatApp.CreateAsync(Settings(host, providers), new ConsoleTerminal());
        await app.RunAsync();
    }

    /// <summary>The runtime behind the demo, with one agent that has a tool needing permission and can ask questions.</summary>
    public static async Task<HPDAgentHost> CreateHostAsync(ProviderSetup providers)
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

        var runtime = await providers.CreateRuntimeBuilder()
            .WithInMemorySessionStore()
            .WithPermissions()
            .AddAgent(AgentId, config, isDefault: true)
            .BuildAsync();
        return new HPDAgentHost(runtime);
    }

    public static ChatSettings Settings(HPDAgentHost host, ProviderSetup providers)
        => new(
            HPDAgentHostingServices.Create(host),
            AgentId,
            ThreadTarget.Draft(AgentId),
            "demo",
            new SelectedModel(null, Model),
            providers);
}
