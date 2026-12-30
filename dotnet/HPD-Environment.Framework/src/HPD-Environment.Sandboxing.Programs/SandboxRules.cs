namespace HPD.Environment.Sandboxing.Programs;

using System.Text.Json;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Container;

/// <summary>The rules of a sandbox that shares a container or virtual machine with others.</summary>
internal static class SandboxRules
{
    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Adds what the sandbox may do with each of the place's folders: nothing, unless a workspace names it. Throws for a workspace at a folder
    /// the place does not have.
    /// </summary>
    public static ProcessIsolationPolicy WithFolders(
        ProcessIsolationPolicy isolation, IEnumerable<string> folders, IReadOnlyList<SandboxWorkspaceRequest> workspaces, string place)
    {
        var rules = new List<PathAccessRule>(isolation.Filesystem.Rules);
        var asked = workspaces.ToDictionary(workspace => workspace.ExecutionPath.Value, StringComparer.Ordinal);
        foreach (string folder in folders)
        {
            var access = asked.Remove(folder, out var workspace) ? workspace.Root.Access : (AccessMode?)null;
            rules.Add(Rule(access is null ? PathAccessRuleKind.DenyRead : PathAccessRuleKind.AllowRead));
            rules.Add(Rule(access == AccessMode.ReadWrite ? PathAccessRuleKind.AllowWrite : PathAccessRuleKind.DenyWrite));

            PathAccessRule Rule(PathAccessRuleKind kind) => new() { Kind = kind, Path = new HostPath(folder) };
        }

        if (asked.Count > 0)
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid, $"The {place} has no folder at {string.Join(", ", asked.Keys)}. Its folders are set when it starts.");
        return isolation with { Filesystem = isolation.Filesystem with { Rules = rules } };
    }

    /// <summary>
    /// The rules for one process. The sandbox's hold for it whatever it asks for; it may only choose its own environment variables.
    /// </summary>
    public static SandboxIsolationPlan ForProcess(SandboxIsolationPlan sandbox, SandboxIsolationPlan? asked)
    {
        if (asked is null)
            return sandbox;
        if (!SameLimits(asked, sandbox))
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, "The process asks for other limits than its sandbox has. Those are set when it is opened.");
        return sandbox with { Environment = asked.Environment };
    }

    /// <summary>How long a process may take to end by itself: null for as long as it wants, zero to end it at once.</summary>
    public static TimeSpan? Grace(StopKind kind, TimeSpan? grace) => kind switch
    {
        StopKind.Kill => TimeSpan.Zero,
        StopKind.GracefulThenKill => grace ?? DefaultGrace,
        _ => null,
    };

    private static bool SameLimits(SandboxIsolationPlan asked, SandboxIsolationPlan rules)
    {
        // Lists compare by reference, so what they hold is compared as text.
        byte[] Text(SandboxIsolationPlan plan) => JsonSerializer.SerializeToUtf8Bytes(
            rules with { Filesystem = plan.Filesystem, Network = plan.Network, UnixSockets = plan.UnixSockets, Tls = plan.Tls },
            ContainerSandboxJson.Default.SandboxIsolationPlan);
        return asked.Interactive.AllowLocalBinding == rules.Interactive.AllowLocalBinding && Text(asked).AsSpan().SequenceEqual(Text(rules));
    }
}
