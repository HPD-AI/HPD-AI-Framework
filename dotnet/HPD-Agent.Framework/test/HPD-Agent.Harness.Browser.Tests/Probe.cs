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
        IBrowser browser;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { browser = (IBrowser)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["b"] })).Services).OpenAsync(); }
        catch (Exception e) { output.WriteLine($"PROBE start after {clock.ElapsedMilliseconds} ms: " + e.Message.ReplaceLineEndings(" | ")); return; }
        output.WriteLine($"PROBE started after {clock.ElapsedMilliseconds} ms");
        try
        {
            var hub = await BrowserHub.ForAsync(browser);
            output.WriteLine("PROBE tree " + await hub.Client.SendAsync("browsingContext.getTree", "{}"u8.ToArray()));
            for (var i = 0; i < 3; i++)
                try { output.WriteLine("PROBE tab " + await hub.Client.SendAsync("browsingContext.create", """{"type":"tab"}"""u8.ToArray())); } catch (Exception e) { output.WriteLine("PROBE tab " + e.Message.ReplaceLineEndings(" | ")); }
            _ = hub.Client.SendAsync("browser.close", "{}"u8.ToArray()).ContinueWith(static t => t.Exception);
            output.WriteLine("PROBE said: " + (await browser.Ended.WaitAsync(TimeSpan.FromSeconds(25))).ReplaceLineEndings(" | "));
        }
        catch (Exception e) { output.WriteLine("PROBE " + e.Message.ReplaceLineEndings(" | ")); }
    }
}
