using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

public abstract class BuiltInBehavioralDebugAdapterFactory(
    StandardDebugAdapterFactory standardFactory,
    IReadOnlyList<string> probeArguments,
    DebugAdapterTransportKind transportKind = DebugAdapterTransportKind.EnvironmentStdio,
    DebugDynamicEndpointMode dynamicEndpointMode = DebugDynamicEndpointMode.None,
    bool readsProcesses = false)
    : IDebugAdapterFactory
{
    /// <summary>The adapter reads its program through <c>/proc</c>, which has other process numbers here.</summary>
    internal const string CannotSeeProcesses = "ADAPTER_CANNOT_SEE_PROCESSES";

    // The shell itself opens the file, so that "self" is the shell. Without a /proc, as on macOS, there is nothing to get wrong.
    private const string SeesItself = "[ -e /proc/version ] || exit 0; read -r id rest </proc/self/stat && [ \"$id\" = \"$$\" ]";

    public async ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        var availability = await standardFactory.ProbeAsync(
            descriptor,
            context with { ProbeArgumentsOverride = probeArguments },
            cancellationToken).ConfigureAwait(false);
        return !readsProcesses || availability.Kind != DebugAdapterAvailabilityKind.Available ||
            context.ProcessExecution is not { } processes || EnvironmentPrograms.OnWindows(processes) ||
            await SeesProcessesAsync(processes, context, cancellationToken).ConfigureAwait(false)
                ? availability
                : new(DebugAdapterAvailabilityKind.Unavailable, SafeReasonCode: CannotSeeProcesses);
    }

    /// <summary>
    /// Whether <c>/proc</c> has the processes under the numbers they have here. In a container on Linux before 6.12 a sandbox has the
    /// container's, with other numbers: a debugger would start the program and not find its memory.
    /// </summary>
    private static async ValueTask<bool> SeesProcessesAsync(
        RuntimeProcessExecutionBinding processes, DebugAdapterResolutionContext context, CancellationToken cancellationToken) =>
        (await processes.ProcessProvider.RunAsync(new ProcessInvocationSpec
        {
            Target = processes.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = "sh", Arguments = ["-c", SeesItself], WorkingDirectory = context.WorkspaceRoot },
            Policy = ProcessInvocationPolicy.Default with { Timeout = TimeSpan.FromSeconds(3) },
            Isolation = context.ProcessSandbox,
        }, cancellationToken: cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    public virtual async ValueTask<DebugAdapterStartPlan> CreateLaunchPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugLaunchContext context,
        CancellationToken cancellationToken = default)
        => Configure(await standardFactory.CreateLaunchPlanAsync(
            descriptor,
            context with { Resolution = context.Resolution with { ProbeArgumentsOverride = probeArguments } },
            cancellationToken).ConfigureAwait(false));

    public async ValueTask<DebugAdapterStartPlan> CreateAttachPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugAttachContext context,
        CancellationToken cancellationToken = default)
        => Configure(await standardFactory.CreateAttachPlanAsync(
            descriptor,
            context with { Resolution = context.Resolution with { ProbeArgumentsOverride = probeArguments } },
            cancellationToken).ConfigureAwait(false));

    protected virtual DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
        => transportKind == DebugAdapterTransportKind.EnvironmentStdio
            ? plan
            : plan with
            {
                Transport = plan.Transport with
                {
                    Kind = transportKind,
                    AllocatesDynamicLoopbackEndpoint = true,
                    DynamicEndpointMode = dynamicEndpointMode
                }
            };
}

/// <summary>
/// The adapter runs in any Python that has the package, and the program always in the project's own: that is where its packages are.
/// </summary>
public sealed class DebugPyAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["-I", "-c", "import debugpy; import debugpy.adapter; print(debugpy.__version__)"])
{
    public override async ValueTask<DebugAdapterStartPlan> CreateLaunchPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugLaunchContext context,
        CancellationToken cancellationToken = default)
    {
        var plan = await base.CreateLaunchPlanAsync(descriptor, context, cancellationToken).ConfigureAwait(false);
        if (context.Resolution is not { ProcessExecution: { } processes, Workspace: { } workspace } resolution ||
            await EnvironmentPrograms.FindPythonEnvironmentAsync(
                processes, workspace, resolution.ProjectDirectory ?? resolution.WorkspaceRoot, cancellationToken).ConfigureAwait(false) is not { } python)
            return plan;
        var arguments = JsonObject.Create(plan.Arguments)!;
        arguments["python"] = python.Python;
        return plan with { Arguments = JsonDocument.Parse(arguments.ToJsonString()).RootElement.Clone() };
    }
}

/// <summary>
/// GDB before version 16 runs the program when it is asked to start it, and refuses breakpoints while it runs. Later versions wait until they
/// are configured, and take breakpoints before the start too. The program is named when GDB itself starts, so that it already knows the
/// program's lines when the breakpoints are set.
/// The check asks for its Python, which speaks the protocol.
/// </summary>
public sealed class GdbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--batch", "-nx", "-iex", "python import gdb; gdb.execute('quit 0')"], readsProcesses: true)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
    {
        var arguments = plan.Arguments.TryGetProperty("program", out var program) && program.GetString() is { } path
            ? plan.CommandArguments.Append(path).ToArray()
            : plan.CommandArguments;
        return plan with
        {
            StartsAtOnce = true,
            CommandArguments = arguments,
            Transport = plan.Transport with { Arguments = arguments }
        };
    }
}

/// <summary>Reads the program through <c>/proc</c>: with other process numbers there it crashes when the program starts.</summary>
public sealed class NetCoreDbgAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--version"], readsProcesses: true);

public sealed class LldbDapAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--version"], readsProcesses: true);

public sealed class CodeLldbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["--version"],
        DebugAdapterTransportKind.EnvironmentTcpServer,
        DebugDynamicEndpointMode.AdapterReportsSelectedPort,
        readsProcesses: true);

public sealed class DelveAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["version"],
        DebugAdapterTransportKind.EnvironmentTcpServer,
        DebugDynamicEndpointMode.AdapterReportsSelectedPort,
        readsProcesses: true)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
    {
        var arguments = plan.CommandArguments.Concat(["--listen=127.0.0.1:0"]).ToArray();
        var configured = base.Configure(plan);
        return configured with
        {
            CommandArguments = arguments,
            Transport = configured.Transport with { Arguments = arguments }
        };
    }
}

public sealed class JavaScriptDebugAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["--help"],
        DebugAdapterTransportKind.EnvironmentTcpServer,
        DebugDynamicEndpointMode.AppendSelectedPortAndLoopbackHost);
