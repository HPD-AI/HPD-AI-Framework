namespace HPD.Environment.Sandboxing.Tests;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Commands with different rules at the same time, each through its own internet filter.</summary>
public sealed class SandboxIsolationManagerTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [SkippableFact]
    public async Task A_command_with_other_rules_does_not_cut_off_a_running_download()
    {
        RequireLinuxTools();
        await using var origin = new Origin();
        await using var manager = new SandboxIsolationManager();
        using var time = new CancellationTokenSource(Limit);
        var download = Run(await manager.WrapCommandAsync(Curl(origin.Url("slow")), Plan("127.0.0.1"), null, time.Token), time.Token);
        await origin.SlowStarted.WaitAsync(time.Token);

        await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("other.example"), null, time.Token);
        origin.FinishSlow();

        (await download).Should().Be("first second");
    }

    [SkippableFact]
    public async Task Each_command_is_held_to_its_own_rules()
    {
        RequireLinuxTools();
        await using var origin = new Origin();
        await using var manager = new SandboxIsolationManager();
        using var time = new CancellationTokenSource(Limit);
        var allowed = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), null, time.Token);
        var refused = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("other.example"), null, time.Token);

        string[] output = await Task.WhenAll(Run(allowed, time.Token), Run(refused, time.Token), Run(allowed, time.Token));

        output[0].Should().Be("fast");
        output[1].Should().NotContain("fast");
        output[2].Should().Be("fast");
    }

    [SkippableFact]
    public async Task Cancelling_the_first_command_leaves_the_filter_to_the_others()
    {
        RequireLinuxTools();
        await using var origin = new Origin();
        await using var manager = new SandboxIsolationManager();
        using var time = new CancellationTokenSource(Limit);
        using (var first = new CancellationTokenSource())
        {
            await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), null, first.Token);
            await first.CancelAsync();
        }

        var second = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), null, time.Token);

        (await Run(second, time.Token)).Should().Be("fast");
    }

    [SkippableFact]
    public async Task Commands_that_start_together_share_one_filter()
    {
        RequireLinuxTools();
        await using var manager = new SandboxIsolationManager();
        using var time = new CancellationTokenSource(Limit);

        var commands = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => manager.WrapCommandAsync(Curl("http://127.0.0.1/"), Plan("127.0.0.1"), null, time.Token))));

        string proxy = commands.Select(command => command.Environment["HTTP_PROXY"]).Distinct().Should().ContainSingle().Subject;
        BridgesTo(new Uri(proxy).Port).Should().Be(1);
    }

    [SkippableFact]
    public async Task A_filter_stays_until_its_last_sandbox_closes()
    {
        RequireLinuxTools();
        await using var origin = new Origin();
        await using var manager = new SandboxIsolationManager();
        using var time = new CancellationTokenSource(Limit);
        var first = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), "first", time.Token);
        var second = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), "second", time.Token);
        await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("other.example"), "second", time.Token);
        int port = new Uri(first.Environment["HTTP_PROXY"]).Port;
        manager.ActiveCount.Should().Be(2);

        await manager.CloseSandboxAsync("first");

        (await Run(second, time.Token)).Should().Be("fast");
        manager.ActiveCount.Should().Be(2);

        await manager.CloseSandboxAsync("second");

        manager.ActiveCount.Should().Be(0);
        BridgesTo(port).Should().Be(0);
        var again = await manager.WrapCommandAsync(Curl(origin.Url("fast")), Plan("127.0.0.1"), "third", time.Token);
        (await Run(again, time.Token)).Should().Be("fast");
    }

    /// <summary>The running bridge processes that lead to this port.</summary>
    private static int BridgesTo(int port) => Process.GetProcessesByName("socat").Count(process =>
    {
        using (process)
        {
            try { return File.ReadAllText($"/proc/{process.Id}/cmdline").Contains($":{port}"); }
            catch (IOException) { return false; }
        }
    });

    private static void RequireLinuxTools() => Skip.IfNot(
        OperatingSystem.IsLinux() && new[] { "bwrap", "socat", "curl" }.All(tool => File.Exists($"/usr/bin/{tool}")),
        "Needs bubblewrap, socat and curl.");

    // curl does not use a proxy for a local address unless it is told to.
    private static CommandInvocation Curl(string url) => CommandInvocation.From("curl", ["-sS", "-N", "--noproxy", "", url], "/");

    private static SandboxIsolationPlan Plan(string domain) => SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Network = new NetworkEgressPolicy
        {
            Mode = NetworkEgressMode.Filtered,
            AllowedDomains = [new DomainRule { Pattern = domain }],
            RequireProxyMediation = true,
        },
    });

    private static async Task<string> Run(PreparedSandboxCommand command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(command.FileName, command.ArgumentList)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        foreach (var (name, value) in command.Environment)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        string output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return output.Length > 0 ? output : $"[{process.ExitCode}] {await error}";
    }

    /// <summary>A web server whose <c>/slow</c> sends the second half of its answer when it is told to.</summary>
    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource _slowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finishSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Origin()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public Task SlowStarted => _slowStarted.Task;

        public void FinishSlow() => _finishSlow.TrySetResult();

        public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

        public ValueTask DisposeAsync()
        {
            _finishSlow.TrySetResult();
            _listener.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = AnswerAsync(await _listener.AcceptTcpClientAsync());
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var request = new byte[4096];
            int length = await stream.ReadAsync(request);
            if (!Encoding.ASCII.GetString(request, 0, length).Contains("/slow"))
            {
                await Send("fast", 4);
                return;
            }

            await Send("first ", 12);
            _slowStarted.TrySetResult();
            await _finishSlow.Task;
            await stream.WriteAsync("second"u8.ToArray());

            ValueTask Send(string body, int total) => stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {total}\r\nConnection: close\r\n\r\n{body}"));
        }
    }
}
