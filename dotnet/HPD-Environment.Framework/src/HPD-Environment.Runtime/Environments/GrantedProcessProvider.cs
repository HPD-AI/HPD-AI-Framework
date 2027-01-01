namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// Starts processes for one agent, in its working directory. A process that names no policy gets the agent's. One that names another filesystem,
/// network or socket policy is refused unless the environment allows a client to approve going past the limit.
/// </summary>
internal sealed class GrantedProcessProvider(
    IProcessProvider inner,
    TargetHandle<ExecutionUnit> target,
    ProcessIsolationPolicy granted,
    string? workingDirectory,
    bool escapeAllowed) : IProcessProvider
{
    public ProviderId ProviderId => inner.ProviderId;

    public ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) =>
        inner.StartAsync(Check(spec), output, cancellationToken);

    public ValueTask<ProcessInvocationResult> RunAsync(
        ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) =>
        inner.RunAsync(Check(spec), output, cancellationToken);

    public ValueTask SignalAsync(
        TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) =>
        inner.SignalAsync(process, signal, cancellationToken);

    public ValueTask ResizeTerminalAsync(
        TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) =>
        inner.ResizeTerminalAsync(process, size, cancellationToken);

    public ValueTask<ProcessInvocationResult> WaitAsync(
        TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) =>
        inner.WaitAsync(process, cancellationToken);

    public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) =>
        inner.ReadOutputAsync(process, cancellationToken);

    private ProcessInvocationSpec Check(ProcessInvocationSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.Target.Equals(target))
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.EscapeNotAllowed, "The process asks for a sandbox the agent was not given.");
        if (spec.Ports.Count > 0)
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "Only a service that starts with a sandbox can offer ports.");
        if (spec.Command.WorkingDirectory is null && workingDirectory is not null)
            spec = spec with { Command = spec.Command with { WorkingDirectory = workingDirectory } };
        if (ReferenceEquals(spec.Isolation, ProcessIsolationPolicy.Default))
            return spec with { Isolation = granted };
        if (escapeAllowed || SameLimits(spec.Isolation))
            return spec;
        throw new AgentEnvironmentException(
            EnvironmentErrorCodes.EscapeNotAllowed, "The process asks for other limits than its agent was given.");
    }

    // Lists in a policy compare by reference, which is what `granted with { ... }` keeps.
    private bool SameLimits(ProcessIsolationPolicy asked) =>
        asked.Mode == granted.Mode &&
        asked.Filesystem == granted.Filesystem &&
        asked.Network == granted.Network &&
        asked.UnixSockets == granted.UnixSockets &&
        asked.TlsTrust == granted.TlsTrust &&
        asked.Environment == granted.Environment &&
        asked.Interactive.AllowLocalBinding == granted.Interactive.AllowLocalBinding &&
        asked.Interactive.AllowedMachLookups == granted.Interactive.AllowedMachLookups &&
        asked.Interactive.OwnMachNames == granted.Interactive.OwnMachNames &&
        asked.Interactive.Apps == granted.Interactive.Apps &&
        asked.Interactive.OwnPorts == granted.Interactive.OwnPorts &&
        asked.Interactive.SessionAccount == granted.Interactive.SessionAccount &&
        asked.Interactive.PrivateDesktop == granted.Interactive.PrivateDesktop &&
        asked.Degradation == granted.Degradation;
}
