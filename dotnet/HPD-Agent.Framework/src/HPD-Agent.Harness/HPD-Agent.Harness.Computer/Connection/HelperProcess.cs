using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Starts hpd-computer-helper on a desktop and connects to it. The returned <see cref="RemoteDesktop"/> owns the process: disposing it closes
/// the helper's input, which ends it.
/// </summary>
internal static class HelperProcess
{
    public static async Task<RemoteDesktop> StartAsync(IOpenDesktop desktop, ComputerHostOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(options);
        var path = options.HelperPath ?? HelperLocator.Find(desktop);
        var process = await desktop.StartClientAsync(new DesktopClient(path)
        {
            // It looks for a file an app saved nowhere else.
            Environment = new Dictionary<string, string?> { [DocumentScope.Variable] = DocumentScope.Write(desktop.Home is { } home ? [home, .. desktop.Folders] : desktop.Folders) },
            // Its own directory: an application need not think of it, and the apps do not see it.
            ReadablePaths = desktop.EnforcementLocation == SandboxEnforcementLocation.Host ? [Path.GetDirectoryName(Path.GetFullPath(path))!] : [],
        }, ct).ConfigureAwait(false);
        var stdin = new ProcessStdin(process);
        var stdout = new ProcessStdout(process, options.Diagnostics);
        // One owner: a failed handshake may already have disposed it through the connection.
        var owner = new Owner(process, stdin, stdout);
        try
        {
            return await RemoteDesktop.ConnectAsync(stdout, stdin, Deadline.After(options.StartTimeout), ct, owner).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // That it is missing is more use than that it gave no answer.
            ProcessInvocationResult? result = null;
            try { result = await process.WaitAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or InvalidOperationException) { }
            await owner.DisposeAsync().ConfigureAwait(false);
            if (result?.CompletionKind is ProcessCompletionKind.FailedToStart)
                throw new InvalidOperationException(WhyNotStarted(result), error);
            throw;
        }
        catch
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static string WhyNotStarted(ProcessInvocationResult result) =>
        result.Diagnostics.Select(static one => one.Message).FirstOrDefault(static one => one is not null) ?? "The program could not be started.";

    /// <summary>Closes the helper's stdin (it exits), then stops the process if it lingers.</summary>
    private sealed class Owner(IProcessInvocationHandle process, Stream stdin, Stream stdout) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            stdin.Dispose();
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                try { await process.WaitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try { await process.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill, "the desktop's connection ended", TimeSpan.FromSeconds(2)), CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception e) when (e is IOException or InvalidOperationException) { }
                }
            }
            stdout.Dispose();
            await process.DisposeAsync().ConfigureAwait(false);
        }
    }
}
