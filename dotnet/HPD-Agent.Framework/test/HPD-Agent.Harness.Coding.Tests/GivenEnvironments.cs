using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Coding.Tests;

/// <summary>Gives a context made by a test what a run is given of its environment: the files, the commands, or both, one after the other.</summary>
internal static class GivenEnvironments
{
    public static void Give(this IRuntimeCapabilityRegistry capabilities, EnvironmentFileAccess files)
    {
        var given = GivenEnvironment.Of(capabilities);
        capabilities.Set(new GivenEnvironment(new Access(given?.Access.Sandbox ?? "default", files, given?.Access.Commands), given?.Name!, given?.Id ?? "test"));
    }

    public static void Give(this IRuntimeCapabilityRegistry capabilities, EnvironmentExecution execution) =>
        capabilities.Set(new GivenEnvironment(
            new Access(execution.Sandbox!, GivenEnvironment.Of(capabilities)?.Access.Files, execution.Commands), execution.EnvironmentName!, execution.EnvironmentId));

    public static EnvironmentFileAccess Files(this IRuntimeCapabilityRegistry capabilities) => GivenEnvironment.Of(capabilities)!.Access.Files!;

    public static EnvironmentExecution Execution(this IRuntimeCapabilityRegistry capabilities)
    {
        var given = GivenEnvironment.Of(capabilities)!;
        return new() { EnvironmentId = given.Id, EnvironmentName = given.Name, Sandbox = given.Access.Sandbox, Commands = given.Access.Commands! };
    }

    /// <summary>Commands on this machine that no test starts.</summary>
    public static EnvironmentExecution OnThisMachine() => new()
    {
        EnvironmentId = "test",
        Commands = new EnvironmentCommandAccess
        {
            Processes = new ExecuteCommandTests.FakeProcessProvider(),
            Target = TestRuntimeWorkspace.Key("test").Target,
            Isolation = ProcessIsolationPolicy.Default,
            EnforcementLocation = SandboxEnforcementLocation.Host,
        },
    };

    private sealed record Access(string Sandbox, EnvironmentFileAccess? Files, EnvironmentCommandAccess? Commands) : IAgentEnvironmentAccess
    {
        public IAgentDesktop? Desktop => null;
        public IReadOnlyList<IAgentService> Services => [];
    }
}
