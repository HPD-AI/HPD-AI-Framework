using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Temporary: what Firefox says when its tabs do not stay.</summary>
public sealed class Probe(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task Fox()
    {
        Skip.If(System.Environment.GetEnvironmentVariable("HPD_PROBE") is null);
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only("example.com") };
        environment.Services["b"] = new FirefoxBrowser { Path = System.Environment.GetEnvironmentVariable("HPD_TEST_FIREFOX") };
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
        var browser = (IBrowser)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["b"] })).Services).OpenAsync();
        var hub = await BrowserHub.ForAsync(browser);
        try { await using var c = await hub.OpenConversationAsync(); await c.OpenTabAsync(); output.WriteLine("PROBE a tab opened"); } catch (Exception e) { output.WriteLine("PROBE " + e.Message); }
        try { await hub.Client.SendAsync("browser.close", "{}"u8.ToArray()); } catch (Exception e) { output.WriteLine("PROBE close: " + e.Message); }
        output.WriteLine("PROBE said: " + (await browser.Ended.WaitAsync(TimeSpan.FromSeconds(20))).ReplaceLineEndings(" | "));
    }
}
