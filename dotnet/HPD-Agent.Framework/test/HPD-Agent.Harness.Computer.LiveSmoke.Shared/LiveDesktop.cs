using System.Text;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The one desktop of an environment, opened as an agent granted it opens it, with the computer harness's own connection to it. No agent runs:
/// the smoke is what uses it.
/// </summary>
internal sealed class LiveDesktop : IAsyncDisposable
{
    /// <summary>The name the desktop has in its environment.</summary>
    public const string Name = "smoke";

    /// <summary>Where a Linux fixture writes its process id, in the desktop's private /tmp.</summary>
    private const string PidFile = "/tmp/hpd-fixture.pid";

    private readonly IEnvironmentSession _session;

    private LiveDesktop(IEnvironmentSession session, IOpenDesktop desktop, DesktopConnection connection) =>
        (_session, Desktop, Connection) = (session, desktop, connection);

    public IOpenDesktop Desktop { get; }

    public DesktopConnection Connection { get; }

    /// <param name="helper">The helper as the desktop sees it; null lets the harness find it.</param>
    public static async Task<LiveDesktop> OpenAsync(IAgentEnvironment environment, string? helper = null, TimeSpan? startTimeout = null)
    {
        var session = await environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "computer-smoke" });
        try
        {
            var access = await session.ForAgentAsync(new AgentEnvironmentSettings { Commands = false, Desktop = AgentDesktopChoice.Named(Name) });
            var desktop = await access.Desktop!.OpenAsync();
            var options = new ComputerHostOptions { HelperPath = helper, StartTimeout = startTimeout ?? TimeSpan.FromSeconds(20), Diagnostics = line => Console.Error.Write(line) };
            return new LiveDesktop(session, desktop, await DesktopConnection.OfAsync(desktop, new Services(options), default));
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public Task<RemoteDesktop> HelperAsync() => Connection.HelperAsync();

    /// <summary>The fixture's window, by its title; null when it does not appear in time.</summary>
    public static async Task<WindowInfo?> WindowAsync(IAccessibilityBackend accessibility, TimeSpan limit)
    {
        for (var until = DateTime.UtcNow + limit; DateTime.UtcNow < until; await Task.Delay(250))
            if ((await accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .FirstOrDefault(w => w.Title.IsKnown && w.Title.Value == FixtureSpec.WindowTitle) is { } window)
                return window;
        return null;
    }

    /// <summary>The fixture's command on Linux, which also writes down its process id as the desktop counts it: the one AT-SPI and its windows report.</summary>
    public static IReadOnlyList<string> WithPid(params string[] command) => ["/bin/sh", "-c", $"echo $$ > {PidFile}; exec \"$@\"", "sh", .. command];

    public async Task<int> FixturePidAsync()
    {
        for (var until = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < until; await Task.Delay(100))
            if (int.TryParse((await ShAsync($"cat {PidFile} 2>/dev/null")).Output, out var pid))
                return pid;
        throw new InvalidOperationException("the fixture never wrote its process id");
    }

    /// <summary>A shell command of a client, which has the limits of the apps only where clients are confined.</summary>
    public async Task<(int? Exit, string Output)> ShAsync(string script)
    {
        await using var process = await Desktop.StartClientAsync(new DesktopClient("/bin/sh") { Arguments = ["-c", script] });
        await process.CloseStdinAsync();
        return await ReadAsync(process);
    }

    /// <summary>One of the desktop's apps, under the limits of an app, until it ends.</summary>
    public async Task<(int? Exit, string Output)> AppAsync(string name)
    {
        await using var process = await Desktop.StartAppAsync(name);
        return await ReadAsync(process);
    }

    private static async Task<(int? Exit, string Output)> ReadAsync(IProcessInvocationHandle process)
    {
        var output = new StringBuilder();
        await foreach (var chunk in process.ReadOutputAsync())
            if (chunk.Stream == ProcessOutputStream.Stdout) output.Append(Encoding.UTF8.GetString(chunk.Bytes.Span));
        return ((await process.WaitAsync()).ExitCode, output.ToString().Trim());
    }

    public ValueTask DisposeAsync() => _session.DisposeAsync(); // ends the helper, then the desktop

    private sealed class Services(ComputerHostOptions options) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ComputerHostOptions) ? options : null;
    }
}
