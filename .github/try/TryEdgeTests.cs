using System.Diagnostics;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>For now: which of Edge's switches keeps it alive on Windows 11.</summary>
public sealed class TryEdgeTests
{
    private static async Task<bool> LivesAsync(string[] names)
    {
        ChromiumBrowser.Trying.Value = (string.Concat(names.Select(static n => "," + n)), null);
        try
        {
            var (session, browser) = await PageTests.OpenAsync("edge", SandboxInternet.Blocked);
            await using var _ = session;
            var hub = await BrowserHub.ForAsync(browser);
            await using var conversation = await hub.OpenConversationAsync();
            var tab = await conversation.OpenTabAsync(PageTests.Address("<title>.</title><p>x</p>"));
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(75); await Task.Delay(2000)) await ActTests.ValueAsync(hub, conversation, tab, "1");
            return true;
        }
        catch (Exception e) when (e is BrowserException or HPD.Environment.Contracts.AgentEnvironmentException) { Console.WriteLine($"TRIED   {names.Length} from {names.FirstOrDefault()}: {e.Message[..Math.Min(260, e.Message.Length)].ReplaceLineEndings(" ")}"); return false; }
    }

    [SkippableFact]
    public async Task Which()
    {
        Skip.If(System.Environment.GetEnvironmentVariable("HPD_TRY_EDGE") is not { Length: > 1 }, "only where it ends by itself");
        var all = File.ReadAllLines(System.Environment.GetEnvironmentVariable("HPD_TRY_EDGE")!).Distinct().ToArray();
        // Those that sound like it first.
        string[] likely = [.. all.Where(static n => System.Text.RegularExpressions.Regex.IsMatch(n, "SignIn|Oobe|OOBE|FirstRun|FRE|NewDevice|NewPC|Startup|Recommended"))];
        List<string[]> groups = [[], likely];
        var (group, size) = (new List<string>(), 0);
        foreach (var name in all)
        {
            if (size + name.Length > 24_000) { groups.Add([.. group]); group.Clear(); size = 0; }
            group.Add(name);
            size += name.Length + 1;
        }
        groups.Add([.. group]);
        Console.WriteLine($"TRIED {all.Length} names, {likely.Length} likely, {groups.Count} groups");
        for (var round = 1; round <= 8 && groups.Count > 0; round++)
        {
            List<string[]> alive = [];
            foreach (var some in groups.Chunk(5))
            {
                var lives = await Task.WhenAll(some.Select(LivesAsync));
                alive.AddRange(some.Where((_, i) => lives[i]));
            }
            foreach (var a in alive) Console.WriteLine($"TRIED round {round}, alive without {a.Length}: {string.Join(',', a.Take(12))}");
            if (alive.Count == 0) break;
            var best = alive.MinBy(static a => a.Length)!;
            if (best.Length <= 1) break;
            groups = [.. best.Chunk(Math.Max(1, (best.Length + 4) / 5))];
        }
    }
}
