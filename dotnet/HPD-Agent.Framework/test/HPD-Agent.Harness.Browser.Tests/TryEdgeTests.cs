using System.Diagnostics;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>For now: which switch keeps Edge alive on Windows on ARM.</summary>
public sealed class TryEdgeTests(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task Which()
    {
        Skip.If(System.Environment.GetEnvironmentVariable("HPD_TRY_EDGE") != "1", "only where it ends by itself");
        await Task.WhenAll(new (string Name, string Features, string? Public)[] { ("nothing", "", null) }.Select(async one =>
        {
            ChromiumBrowser.Trying.Value = (one.Features, one.Public);
            var (session, browser) = await PageTests.OpenAsync("edge", SandboxInternet.Blocked);
            await using var _ = session;
            var hub = await BrowserHub.ForAsync(browser);
            await using var conversation = await hub.OpenConversationAsync();
            var tab = await conversation.OpenTabAsync(PageTests.Address("<title>.</title><p>x</p>"));
            var clock = Stopwatch.StartNew();
            try
            {
                for (; clock.Elapsed < TimeSpan.FromSeconds(100); await Task.Delay(2000)) await ActTests.ValueAsync(hub, conversation, tab, "1");
                output.WriteLine($"TRIED {one.Name}: lives");
            }
            catch (BrowserException e) { output.WriteLine($"TRIED {one.Name}: ended after {clock.Elapsed.TotalSeconds:0} s: {e.Message}"); }
        }));
    }
}
