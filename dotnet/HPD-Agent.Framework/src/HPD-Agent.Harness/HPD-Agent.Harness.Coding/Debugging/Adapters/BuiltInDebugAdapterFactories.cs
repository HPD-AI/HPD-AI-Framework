using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

public abstract class BuiltInBehavioralDebugAdapterFactory(
    StandardDebugAdapterFactory standardFactory,
    IReadOnlyList<string> probeArguments,
    bool readsProcesses = false,
    bool listensOnAPort = false)
    : IDebugAdapterFactory
{
    /// <summary>The adapter listens on a port, and other programs of the machine could connect to it and run code as the agent.</summary>
    internal const string OpenToOthers = "ADAPTER_PORT_OPEN_TO_OTHERS";

    // A container has a network of its own. On the application's own machine only a sandbox on Linux has, and only without all of the internet.
    private static bool SharesItsNetwork(RuntimeProcessExecutionBinding processes, ProcessIsolationPolicy isolation) =>
        processes.ProcessProvider.ProviderId.Value == EnvironmentPrograms.HostProcesses &&
        (!OperatingSystem.IsLinux() || isolation.Mode != ProcessIsolationMode.Isolated || isolation.Network.Mode == NetworkEgressMode.Unrestricted);

    /// <summary>The adapter reads its program through <c>/proc</c>, which has other process numbers here.</summary>
    internal const string CannotSeeProcesses = "ADAPTER_CANNOT_SEE_PROCESSES";

    // Whether /proc has the processes under the numbers they have here. A sandbox in a container has the container's, with other numbers: a debugger
    // would start the program and not find its memory. The shell itself opens the file, so that "self" is the shell. Without a /proc, as on macOS, there is nothing to get wrong.
    private const string SeesItself = "[ -e /proc/version ] || exit 0; read -r id rest </proc/self/stat && [ \"$id\" = \"$$\" ]";

    public virtual async ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        var availability = await standardFactory.ProbeAsync(
            descriptor,
            context with { ProbeArgumentsOverride = probeArguments },
            cancellationToken).ConfigureAwait(false);
        if (listensOnAPort && availability.Kind == DebugAdapterAvailabilityKind.Available &&
            context.ProcessExecution is { } execution && SharesItsNetwork(execution, context.ProcessSandbox))
            return new(DebugAdapterAvailabilityKind.Unavailable, SafeReasonCode: OpenToOthers);
        return !readsProcesses || availability.Kind != DebugAdapterAvailabilityKind.Available ||
            context.ProcessExecution is not { } processes || EnvironmentPrograms.OnWindows(processes) ||
            await SucceedsAsync(processes, context, "sh", SeesItself, cancellationToken).ConfigureAwait(false)
                ? availability
                : new(DebugAdapterAvailabilityKind.Unavailable, SafeReasonCode: CannotSeeProcesses);
    }

    /// <summary>Whether a script succeeds where the adapter will run. <c>sh</c> and <c>node</c> both take one after <c>-c</c> or <c>-e</c>.</summary>
    private protected static async ValueTask<bool> SucceedsAsync(
        RuntimeProcessExecutionBinding processes, DebugAdapterResolutionContext context, string program, string script, CancellationToken cancellationToken) =>
        (await processes.ProcessProvider.RunAsync(new ProcessInvocationSpec
        {
            Target = processes.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = program, Arguments = [program == "node" ? "-e" : "-c", script], WorkingDirectory = context.WorkspaceRoot },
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

    protected virtual DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan) => plan;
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

public sealed class CodeLldbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(
        standardFactory,
        ["--help"],
        readsProcesses: true);

/// <summary>Not every version knows <c>--version</c>: some wait for a client then.</summary>
public sealed class LldbDapAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--help"], readsProcesses: true);

/// <summary>It has no other way than a port, and picks a free one.</summary>
public sealed class DelveAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["version"], readsProcesses: true, listensOnAPort: true)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan) =>
        plan with { Transport = DebugPortRelay.Shell(plan.Transport with { Arguments = [.. plan.CommandArguments, "--listen=127.0.0.1:0"] }) };
}

/// <summary>Its parts find each other over a socket in the temporary directory, and without one it waits for ever.</summary>
public sealed class JavaScriptDebugAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--help"], listensOnAPort: true)
{
    /// <summary>Programs may not use Unix sockets among each other here.</summary>
    internal const string CannotUseSockets = "ADAPTER_CANNOT_USE_SOCKETS";

    private const string UsesSocket = """
        const path = require("path").join(require("os").tmpdir(), `hpd-${process.pid}.sock`);
        require("net").createServer().on("error", () => process.exit(1)).listen(path, () => process.exit(0));
        """;

    public override async ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor, DebugAdapterResolutionContext context, CancellationToken cancellationToken = default)
    {
        var availability = await base.ProbeAsync(descriptor, context, cancellationToken).ConfigureAwait(false);
        return availability.Kind != DebugAdapterAvailabilityKind.Available || context.ProcessExecution is not { } processes ||
            await SucceedsAsync(processes, context, "node", UsesSocket, cancellationToken).ConfigureAwait(false)
                ? availability
                : new(DebugAdapterAvailabilityKind.Unavailable, SafeReasonCode: CannotUseSockets);
    }

    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan) =>
        plan with { Transport = DebugPortRelay.JavaScript(plan.Transport with { Arguments = [.. plan.CommandArguments, "0", "127.0.0.1"] }) };
}

/// <summary>It starts the program itself, and is asked to only by its own arguments.</summary>
public sealed class RubyDebugAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory, ["--version"], listensOnAPort: true)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
    {
        if (!plan.Arguments.TryGetProperty("program", out var program))
            return plan;
        IEnumerable<string> arguments = plan.Arguments.TryGetProperty("args", out var given) ? given.EnumerateArray().Select(static argument => argument.GetString()!) : [];
        return plan with
        {
            Transport = DebugPortRelay.Ruby(plan.Transport with { Arguments = [.. plan.CommandArguments, "--port", "0", "--", program.GetString()!, .. arguments] })
        };
    }
}
