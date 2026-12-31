using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

public abstract class BuiltInBehavioralDebugAdapterFactory(
    StandardDebugAdapterFactory standardFactory,
    IReadOnlyList<string> probeArguments,
    DebugAdapterTransportKind transportKind = DebugAdapterTransportKind.EnvironmentStdio,
    DebugDynamicEndpointMode dynamicEndpointMode = DebugDynamicEndpointMode.None)
    : IDebugAdapterFactory
{
    public ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
        => standardFactory.ProbeAsync(
            descriptor,
            context with { ProbeArgumentsOverride = probeArguments },
            cancellationToken);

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
/// <para>
/// The check asks for what it cannot work without: its Python, which speaks the protocol, and a <c>/proc</c> with the processes under the
/// numbers they have here. A sandbox in a container has the container's <c>/proc</c>, with other numbers: GDB would start the program, not find
/// its memory, and wait for ever.
/// </para>
/// </summary>
public sealed class GdbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--batch", "-nx", "-iex", Check])
{
    private const string Check =
        "python import os, gdb; gdb.execute('quit %d' % (os.path.exists('/proc/self') and os.readlink('/proc/self') != str(os.getpid())))";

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

public sealed class CodeLldbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["--version"],
        DebugAdapterTransportKind.EnvironmentTcpServer,
        DebugDynamicEndpointMode.AdapterReportsSelectedPort);

public sealed class DelveAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["version"],
        DebugAdapterTransportKind.EnvironmentTcpServer,
        DebugDynamicEndpointMode.AdapterReportsSelectedPort)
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
