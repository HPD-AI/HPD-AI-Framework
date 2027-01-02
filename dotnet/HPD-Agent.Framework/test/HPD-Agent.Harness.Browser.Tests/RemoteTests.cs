using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A browser that runs elsewhere, which here is a program of this machine that nobody of ours started.</summary>
public sealed class RemoteTests
{
    private static async Task<(IEnvironmentSession Session, IBrowser Browser)> OpenAsync(RemoteBrowser remote)
    {
        var environment = new LocalEnvironment();
        environment.Services["browser"] = remote;
        var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
        try { return (session, (IBrowser)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services).OpenAsync()); }
        catch { await session.DisposeAsync(); throw; }
    }

    [SkippableFact]
    public async Task One_that_runs_elsewhere_is_used_by_its_address()
    {
        var path = System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME_HEADLESS_SHELL");
        Skip.If(string.IsNullOrEmpty(path), "HPD_TEST_CHROME_HEADLESS_SHELL names a browser.");
        var (profile, port) = (Directory.CreateTempSubdirectory("hpd-remote-").FullName, Free());
        using var program = Process.Start(new ProcessStartInfo(path, [$"--remote-debugging-port={port}", "--remote-allow-origins=*", $"--user-data-dir={profile}", "--no-sandbox", "--disable-gpu", "about:blank"]) { RedirectStandardError = true })!;
        try
        {
            for (var until = System.Environment.TickCount64 + 20_000; System.Environment.TickCount64 < until; await Task.Delay(50)) if (File.Exists(Path.Combine(profile, "DevToolsActivePort"))) break;
            var (session, browser) = await OpenAsync(new($"http://127.0.0.1:{port}"));
            await using (session)
            {
                var hub = await BrowserHub.ForAsync(browser);
                await using var conversation = await hub.OpenConversationAsync();
                // Longer than what is read at once.
                var page = PageTests.Address("<title>.</title><button onclick=\"this.textContent='Done'\">Go</button>" + new string(' ', 200_000));
                var result = await new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps($$"""{"step":"navigate","to":"{{page}}"},{"step":"click","on":{"name":"Go"} }"""), default);
                result.Ok.Should().BeTrue();
                result.View.Should().Contain("Done");
                browser.Files.Should().BeNull();
                // When it goes, that is said, and the next run gets a new connection.
                program.Kill(true);
                (await browser.Ended.WaitAsync(TimeSpan.FromSeconds(10))).Should().Contain("remote browser ended");
            }
        }
        finally
        {
            if (!program.HasExited) program.Kill(true);
            await program.WaitForExitAsync();
            for (var i = 0; i < 20; i++) try { Directory.Delete(profile, true); break; } catch (IOException) { await Task.Delay(100); }
        }
    }

    [Fact]
    public async Task What_cannot_be_reached_is_said_without_the_key_in_its_address()
    {
        foreach (var address in new[] { $"ws://127.0.0.1:{Free()}/?token=s3cr3t", $"http://127.0.0.1:{Free()}/?token=s3cr3t", "nowhere?token=s3cr3t" })
        {
            var remote = new RemoteBrowser(address);
            remote.ToString().Should().NotContain("s3cr3t");
            (await FluentActions.Awaiting(() => OpenAsync(remote)).Should().ThrowAsync<AgentEnvironmentException>()).Which.ToString().Should().NotContain("s3cr3t").And.Contain("remote browser");
        }
    }

    private static int Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
