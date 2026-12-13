using HPD.Agent.AspNetCore;
using HPD.Agent.Secrets;
using HPD.Agent.TUI.Sample.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>
/// Hosts the sample's agents over HTTP, so another copy of the app can <c>connect</c> to them. The demo agent (scripted
/// model, no key needed) is the default; an OpenRouter agent named <c>assistant</c> sits beside it. Sessions live in memory.
/// </summary>
internal static class ServeMode
{
    private const string DefaultUrls = "http://localhost:5100";
    private const string AssistantId = "assistant";

    /// <summary>The agents <c>serve</c> hosts: the runtime, its secrets from this app's configuration, and the two agents.</summary>
    public static void AddAgents(IServiceCollection services)
    {
        var configuration = ProviderSetup.BuildConfiguration();
        services.AddHPDAgentRuntime(runtime =>
        {
            runtime.AddSecretResolver(new ConfigurationSecretResolver(configuration));
            DemoMode.Configure(runtime)
                .AddAgent(AssistantId, DirectMode.AssistantConfig(AssistantId, DirectMode.DefaultModel));
        });
    }

    public static async Task RunAsync(string[] args)
    {
        var options = Options.Parse(args, "urls");
        var urls = options.Get("urls", DefaultUrls);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(urls);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        AddAgents(builder.Services);

        await using var app = builder.Build();
        app.MapHPDAgent();
        await app.StartAsync();

        foreach (var address in app.Urls)
        {
            Console.WriteLine($"Serving the demo agent ('{DemoMode.AgentId}') and '{AssistantId}' at {address}");
            Console.WriteLine($"  connect with:  dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- connect {address}");
        }

        Console.WriteLine("Ctrl+C stops the server.");
        await app.WaitForShutdownAsync();
    }
}
