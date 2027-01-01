using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

/// <summary>What a debugger does beyond its declaration: it changes the plan that the declaration gives.</summary>
public abstract class BuiltInBehavioralDebugAdapterFactory(StandardDebugAdapterFactory standardFactory) : IDebugAdapterFactory
{
    public ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
        => standardFactory.ProbeAsync(descriptor, context, cancellationToken);

    public virtual async ValueTask<DebugAdapterStartPlan> CreateLaunchPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugLaunchContext context,
        CancellationToken cancellationToken = default)
        => Configure(await standardFactory.CreateLaunchPlanAsync(descriptor, context, cancellationToken).ConfigureAwait(false));

    public async ValueTask<DebugAdapterStartPlan> CreateAttachPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugAttachContext context,
        CancellationToken cancellationToken = default)
        => Configure(await standardFactory.CreateAttachPlanAsync(descriptor, context, cancellationToken).ConfigureAwait(false));

    protected virtual DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan) => plan;
}

/// <summary>
/// The adapter runs in any Python that has the package, and the program always in the project's own: that is where its packages are.
/// </summary>
public sealed class DebugPyAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory)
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
/// </summary>
public sealed class GdbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory)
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

/// <summary>On Windows the program writes to CodeLLDB's own output, so CodeLLDB must not speak there (see <see cref="WindowsConsoleRelay"/>).</summary>
public sealed class CodeLldbAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan) =>
        plan.ProcessExecution is { } processes && EnvironmentPrograms.OnWindows(processes)
            ? plan with { Transport = WindowsConsoleRelay.Through(plan.Transport) }
            : plan;
}

/// <summary>
/// Asked to stop at the start, Delve stops before Go itself has started, where there is no goroutine to look at. The program stops at its
/// main function instead.
/// </summary>
public sealed class DelveAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
    {
        if (!plan.Arguments.TryGetProperty("stopOnEntry", out var stops) || stops.ValueKind != JsonValueKind.True)
            return plan;
        var arguments = JsonObject.Create(plan.Arguments)!;
        arguments["stopOnEntry"] = false;
        return plan with { EntryFunction = "main.main", Arguments = JsonDocument.Parse(arguments.ToJsonString()).RootElement.Clone() };
    }
}

/// <summary>It starts the program itself, and is asked to only by its own arguments.</summary>
public sealed class RubyDebugAdapterFactory(StandardDebugAdapterFactory standardFactory)
    : BuiltInBehavioralDebugAdapterFactory(standardFactory)
{
    protected override DebugAdapterStartPlan Configure(DebugAdapterStartPlan plan)
    {
        if (!plan.Arguments.TryGetProperty("program", out var program))
            return plan;
        IEnumerable<string> arguments = plan.Arguments.TryGetProperty("args", out var given) ? given.EnumerateArray().Select(static argument => argument.GetString()!) : [];
        return plan with
        {
            Transport = plan.Transport with { Arguments = [.. plan.Transport.Arguments, "--", program.GetString()!, .. arguments] },
            // rdbg has loaded the program by then, and holds it at its first line only for a client that attaches: "launch" always lets it run.
            AttachesToStart = plan.Arguments.TryGetProperty("stopOnEntry", out var stops) && stops.ValueKind == JsonValueKind.True
        };
    }
}
