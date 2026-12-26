using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

/// <summary>Where the helper runs and what it is given.</summary>
/// <param name="HelperPath">hpd-computer-helper as the execution unit sees it (an image path, or a workspace path).</param>
/// <param name="Environment">
/// Variables the helper needs to find its desktop inside the unit (DISPLAY, WAYLAND_DISPLAY, XDG_RUNTIME_DIR,
/// DBUS_SESSION_BUS_ADDRESS...). Null values unset. The unit's own environment applies otherwise.
/// </param>
/// <param name="Diagnostics">Receives the helper's stderr.</param>
/// <param name="Isolation">The helper's process policy; the unit's own when null (see <see cref="SandboxDesktop.HostHelperIsolation"/>).</param>
internal sealed record SandboxComputerOptions(string HelperPath, IReadOnlyDictionary<string, string?>? Environment = null, Action<string>? Diagnostics = null,
    ProcessIsolationPolicy? Isolation = null);

/// <summary>
/// Starts hpd-computer-helper as a sidecar process in the session's execution unit, through the
/// <see cref="RuntimeProcessExecutionBinding"/> the sandbox published (the same route the Coding harness uses for
/// language servers), and connects to it. The returned <see cref="RemoteDesktop"/> owns the process: disposing it
/// closes the helper's stdin and stops it. The desktop driven is the unit's (a container's headless display, a VM
/// guest's), never the agent host's unless the unit is the host.
/// </summary>
internal static class SandboxComputer
{
    /// <summary>From the runtime's capability registry; null when the run has no sandbox process binding.</summary>
    public static async Task<RemoteDesktop?> TryStartAsync(IRuntimeCapabilityRegistry capabilities, SandboxComputerOptions options, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return capabilities.TryGet<RuntimeProcessExecutionBinding>(out var binding)
            ? await StartAsync(binding, options, deadline, ct).ConfigureAwait(false)
            : null;
    }

    public static async Task<RemoteDesktop> StartAsync(RuntimeProcessExecutionBinding execution, SandboxComputerOptions options, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(options);
        var process = await execution.ProcessProvider.StartAsync(
            new ProcessInvocationSpec
            {
                Target = execution.ExecutionTarget,
                Role = ProcessRole.Sidecar,
                Command = new ProcessCommandSpec
                {
                    FileName = options.HelperPath,
                    Environment = options.Environment ?? new Dictionary<string, string?>(),
                },
                Io = new ProcessIoSpec
                {
                    StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                    StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                    StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                    MergeStandardError = false, // stdout carries only frames
                },
                Policy = new ProcessInvocationPolicy { AllowBackground = true, StopProcessTree = true, StopOnRunCancellation = false },
                Isolation = options.Isolation ?? execution.Isolation,
                PersistResource = false,
                ObservationRetention = ObservationRetentionPolicy.None,
            },
            cancellationToken: ct).ConfigureAwait(false);
        var stdin = new ProcessStdin(process);
        var stdout = new ProcessStdout(process, options.Diagnostics);
        // One owner: a failed handshake may already have disposed it through the connection.
        var owner = new Owner(process, stdin, stdout);
        try
        {
            return await RemoteDesktop.ConnectAsync(stdout, stdin, deadline, ct, owner).ConfigureAwait(false);
        }
        catch
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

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
                    try { await process.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill, "computer session ended", TimeSpan.FromSeconds(2)), CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception e) when (e is IOException or InvalidOperationException) { }
                }
            }
            stdout.Dispose();
            await process.DisposeAsync().ConfigureAwait(false);
        }
    }
}
