// Temporary: how long Firefox takes to hear that a site is refused.
using System.Diagnostics;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

public sealed class FirefoxFetch(ITestOutputHelper output)
{
    private sealed class Steps(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
    {
        public async Task<string?> EvaluateAsync(string code)
        {
            var values = new StepValues { ["code"] = code };
            await RunAsync(BrowserAction.Evaluate, values, default);
            return values.Last.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : null;
        }

        public override bool Holds(StepCondition condition, StepValues values) => condition is not (StepCondition.FrameInsideTab or StepCondition.FrameInsideTabSilent) && base.Holds(condition, values);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Times(bool window)
    {
        Skip.If(System.Environment.GetEnvironmentVariable("HPD_FETCH") is null);
        for (int round = 0; round < 3; round++)
        {
            var environment = new LocalEnvironment { Internet = SandboxInternet.Only("example.com") };
            environment.Services["browser"] = new FirefoxBrowser { Path = System.Environment.GetEnvironmentVariable("HPD_TEST_FIREFOX"), Window = window };
            await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
            var service = Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services);
            var hub = await BrowserHub.ForAsync((IBrowser)await service.OpenAsync());
            await using var conversation = await hub.OpenConversationAsync();
            foreach (var url in new[] { "https://example.com/", "http://example.com/" })
            {
                var page = new Steps(hub, conversation, await conversation.OpenTabAsync());
                var clock = Stopwatch.StartNew();
                try { await page.RunAsync(BrowserAction.Navigate, new() { ["url"] = url }, default); } catch (BrowserException e) { output.WriteLine($"RESULT navigate: {e.Message}"); }
                for (int i = 0; i < 100 && await page.EvaluateAsync("document.title") != "Example Domain"; i++) await Task.Delay(30);
                string said = $"RESULT window {window} round {round} {url} loaded {clock.ElapsedMilliseconds}";
                // The page keeps the answers, so that none has to be waited for.
                await page.EvaluateAsync("globalThis.done = {}; for (const [n, u] of [['iana', 'https://www.iana.org/'], ['plain', 'http://www.iana.org/'], ['allowed', location.href], ['iana2', 'https://www.iana.org/2']]) { const t = performance.now(); fetch(u, { mode: 'no-cors' }).then(() => 'reached', e => 'refused').then(r => done[n] = r + ' ' + Math.round(performance.now() - t)); } 1");
                string? last = null;
                for (clock.Restart(); clock.Elapsed < TimeSpan.FromSeconds(50); await Task.Delay(100)) { last = await page.EvaluateAsync("Object.keys(done).length + ' ' + JSON.stringify(done)"); if (last!.StartsWith('4')) break; }
                output.WriteLine($"{said}, {last} at {clock.ElapsedMilliseconds}");
            }
        }
    }
}
