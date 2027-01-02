namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Threading.Channels;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Network;
using Microsoft.Extensions.Logging;

/// <summary>
/// Windows Host Process execution in an AppContainer. What that cannot enforce runs
/// without confinement when the caller explicitly permits provider degradation;
/// otherwise dependency validation fails closed.
/// </summary>
internal sealed class WindowsProcessIsolationBackend(
    SandboxIsolationPlan plan,
    IHttpProxyServer? httpProxy = null,
    ILogger? logger = null)
    : ISandboxBackend
{
    private const string NetworkUnavailable =
        "On Windows, blocked or filtered network egress needs an AppContainer, which cannot enforce the other limits that were asked for. Ask for fewer, or use a provider that enforces them.";

    private static int s_looked;
    private bool _warningLogged;

    public ChannelReader<ProcessIsolationViolation>? Violations =>
        null;

    public Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation command,
        SandboxIsolationPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        if (CanUseAppContainer(plan))
        {
            SayWhatIsMissing();
            return Task.FromResult(new PreparedSandboxCommand(command.FileName, command.ArgumentList)
            {
                UseWindowsAppContainer = true,
                WindowsFilterPort = httpProxy?.Port,
            });
        }

        RequireDegradedExecution(plan);
        LogDegradation();
        return Task.FromResult(new PreparedSandboxCommand(command.FileName, command.ArgumentList));
    }

    public Task<ProcessIsolationDependencyCheck>
        GetDependencyCheckAsync(
            CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CanUseAppContainer(plan))
            return Task.FromResult(ProcessIsolationDependencyCheck.FromIssues([]));
        if (RequiresNetworkEnforcement(plan))
        {
            return Task.FromResult(ProcessIsolationDependencyCheck.FromIssues(
            [
                ProcessIsolationDependencyIssue.Error(
                    "windows.network-enforcement.unavailable",
                    "windows-host-process",
                    NetworkUnavailable),
            ]));
        }

        if (!AllowsDegradedExecution(plan))
        {
            return Task.FromResult(
                ProcessIsolationDependencyCheck.FromIssues(
                [
                    ProcessIsolationDependencyIssue.Error(
                        "windows.isolation.unsupported",
                        "windows-host-process",
                        "Windows Host Process has no accepted OS confinement backend. Select Docker Containers or explicitly allow provider degradation."),
                ]));
        }
        return Task.FromResult(
            ProcessIsolationDependencyCheck.FromIssues(
            [
                ProcessIsolationDependencyIssue.Warning(
                    "windows.isolation.degraded",
                    "windows-host-process",
                    "Windows Host Process runs without OS filesystem, network, or process-tree confinement."),
            ]));
    }

    public ValueTask DisposeAsync() =>
        ValueTask.CompletedTask;

    private static bool AllowsDegradedExecution(
        SandboxIsolationPlan plan) =>
        plan.Degradation.Mode is
            ProcessIsolationDegradationMode.AllowProviderDegraded or
            ProcessIsolationDegradationMode.ObserveOnly;

    private static bool RequiresNetworkEnforcement(SandboxIsolationPlan plan) =>
        plan.Network.Mode != NetworkEgressMode.Unrestricted;

    internal static bool CanUseAppContainer(SandboxIsolationPlan plan) =>
        OperatingSystem.IsWindows() &&
        plan.Network.Mode is NetworkEgressMode.Blocked or NetworkEgressMode.Filtered &&
        plan.Filesystem.Rules.Count == 0 &&
        plan.AuthorityBindings.Count == 0 &&
        plan.Tls.Mode == TlsTrustMode.None &&
        plan.Violations.Action == ProcessViolationAction.ObserveOnly &&
        !plan.Interactive.AllowPty &&
        !plan.Interactive.AllowLocalBinding &&
        !plan.UnixSockets.AllowAll &&
        plan.UnixSockets.AllowedSockets.Count == 0;

    private static void RequireDegradedExecution(SandboxIsolationPlan plan)
    {
        if (RequiresNetworkEnforcement(plan))
            throw new PlatformNotSupportedException(NetworkUnavailable);

        if (!AllowsDegradedExecution(plan))
        {
            throw new PlatformNotSupportedException(
                "Windows Host Process confinement is unavailable and provider degradation was not explicitly allowed. Select Docker Containers or set the degradation policy.");
        }
    }

    /// <summary>Once for the application, and not as a fault: the sandbox holds, and what needs none of it works.</summary>
    private void SayWhatIsMissing()
    {
        if (!OperatingSystem.IsWindows() || logger is null || WindowsContainer.IsAvailable || Interlocked.Exchange(ref s_looked, 1) != 0)
            return;
        var missing = WindowsSandboxReadiness.Missing();
        if (missing.Count > 0)
        {
            logger.LogWarning(
                "Sandboxes on this machine cannot use {Missing}. An administrator opens them once: run {Command} in PowerShell, or the script of WindowsSandboxSetup.",
                string.Join(", nor ", missing), WindowsSandboxReadiness.Command);
        }
    }

    private void LogDegradation()
    {
        if (_warningLogged)
        {
            return;
        }
        _warningLogged = true;
        logger?.LogWarning(
            "Windows Host Process execution is degraded and has no OS-level filesystem or network confinement.");
    }
}
