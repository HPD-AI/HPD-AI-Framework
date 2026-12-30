using HPD.Agent.Sandbox;
using HPD.Environment.Contracts;

namespace HPD.Agent.Sandbox.Desktop;

/// <summary>
/// Starting things on a sandbox's desktop, for harness authors: an app (a browser, the app under test) under the
/// unit's own policy, or a desktop client (the computer harness's helper, a recorder) under
/// <see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>. The desktop itself comes from the sandbox request
/// (<see cref="SandboxDesktop"/>); the session comes from the run (<c>RuntimeCapabilities.TryGet&lt;ISandboxSession&gt;</c>).
/// </summary>
public static class SandboxDesktopProcesses
{
    /// <summary>
    /// Starts an app on the desktop, in the sandbox's unit under its own (sandboxed) policy, in the background; its
    /// output is streamed. The caller owns the handle (disposing it stops the app); the unit's end stops it too.
    /// </summary>
    public static ValueTask<IProcessInvocationHandle> StartAppAsync(ISandboxSession session, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return StartAsync(session, command, environment, session.Execution.Isolation, cancellationToken);
    }

    /// <summary>Starts a desktop client: code the host trusts, nothing the model chose.</summary>
    public static ValueTask<IProcessInvocationHandle> StartClientAsync(ISandboxSession session, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return StartAsync(session, command, environment, SandboxDesktop.ClientIsolation(session), cancellationToken);
    }

    private static ValueTask<IProcessInvocationHandle> StartAsync(ISandboxSession session, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment, ProcessIsolationPolicy isolation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0) throw new ArgumentException("An app needs a command.", nameof(command));
        var execution = session.Execution;
        return execution.ProcessProvider.StartAsync(new ProcessInvocationSpec
        {
            Target = execution.ExecutionTarget,
            Role = ProcessRole.Sidecar,
            Command = new ProcessCommandSpec
            {
                FileName = command[0],
                Arguments = command.Skip(1).ToArray(),
                Environment = environment ?? new Dictionary<string, string?>(),
            },
            // Streamed, not captured: an app runs for as long as the desktop and its output is nobody's record.
            Io = new ProcessIoSpec
            {
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
            },
            Policy = new ProcessInvocationPolicy { AllowBackground = true, StopProcessTree = true, StopOnRunCancellation = false },
            Isolation = isolation,
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.None,
        }, cancellationToken: cancellationToken);
    }
}
