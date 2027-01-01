using HPD.Environment.Contracts;
using HPD.Agent.ToolHarness.Coding.Debugging;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Protocol;

/// <summary>Starts the adapter where the agent works, and speaks with it over its input and output.</summary>
public sealed class DebugProtocolTransportFactory
{
    private readonly DebugProtocolTransportLimits _limits;

    public DebugProtocolTransportFactory(DebugProtocolTransportLimits? limits = null)
    {
        _limits = limits ?? new();
        _limits.Validate();
    }

    public async ValueTask<IDebugProtocolTransport> CreateAsync(
        DebugAdapterStartPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var binding = plan.ProcessExecution
            ?? throw new InvalidOperationException("An Environment transport requires the captured runtime process binding.");
        if (plan.ExecutionTarget is not { } target || target != binding.ExecutionTarget)
            throw new InvalidOperationException("The adapter start plan execution target does not match its captured process binding.");
        if (!string.Equals(plan.EnvironmentId, binding.EnvironmentId, StringComparison.Ordinal) ||
            plan.EnvironmentRevision != binding.EnvironmentRevision)
            throw new InvalidOperationException("The adapter start plan Environment binding is stale or mismatched.");
        if (string.IsNullOrWhiteSpace(plan.Transport.Command))
            throw new InvalidOperationException("An Environment transport requires a direct executable.");
        if (!string.IsNullOrWhiteSpace(plan.ProcessProviderId) &&
            !string.Equals(plan.ProcessProviderId, binding.ProcessProvider.ProviderId.Value, StringComparison.Ordinal))
            throw new InvalidOperationException("The adapter start plan process provider does not match its captured binding.");

        var environment = new Dictionary<string, string?>(plan.FilteredEnvironment, StringComparer.Ordinal);
        foreach (var (name, value) in await EnvironmentPrograms.GoCacheVariablesAsync(binding, plan.CanonicalWorkingDirectory, cancellationToken).ConfigureAwait(false))
            environment.TryAdd(name, value);

        var spec = new ProcessInvocationSpec
        {
            Target = binding.ExecutionTarget,
            Role = ProcessRole.Sidecar,
            Command = new ProcessCommandSpec
            {
                FileName = plan.Transport.Command,
                Arguments = plan.Transport.Arguments.ToArray(),
                WorkingDirectory = plan.CanonicalWorkingDirectory,
                Environment = environment
            },
            Io = new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                MergeStandardError = false,
                LogPolicy = new ProcessLogPolicy { RetainOutputEvents = false }
            },
            Policy = new ProcessInvocationPolicy
            {
                AllowBackground = true,
                StopProcessTree = true,
                StopOnRunCancellation = false,
                OutputDrainTimeout = TimeSpan.FromSeconds(2)
            },
            Isolation = DebugRuntimeBinding.Limits(plan.ProcessSandbox),
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.ResultAndDiagnostics
        };
        var handle = await binding.ProcessProvider.StartAsync(spec, output: null, cancellationToken).ConfigureAwait(false);
        return new DebugEnvironmentProcessTransport(handle, _limits);
    }
}
