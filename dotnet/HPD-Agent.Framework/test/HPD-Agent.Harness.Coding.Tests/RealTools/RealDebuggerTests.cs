using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPD.Agent.ToolHarness.Coding.Tests;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>Every declared debugger: an agent stops a small program at a line, reads its variable, lets it go on, and sees it end.</summary>
[Collection(DebugRealAdapterCollection.Name)]
public sealed class RealDebuggerTests : IDisposable
{
    private const string List = "debuggers.json";
    private static readonly IReadOnlyDictionary<string, Case> Cases = RealTools.Load<Case>(List);
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-debugger-");

    public void Dispose() => _project.Delete(recursive: true);

    [Fact]
    public void EveryDeclaredDebugger_IsInTheList() =>
        Assert.Equal(BuiltInDebugAdapterCatalog.Entries.Select(static entry => entry.Descriptor.Id).Order(StringComparer.Ordinal), Cases.Keys.Order(StringComparer.Ordinal));

    [RealToolTheory(List)]
    [RealToolData(List)]
    public async Task AProgram_StopsAtALine_ShowsItsVariable_AndEnds(string debugger, string place)
    {
        var test = Cases[debugger];
        foreach (var (name, text) in test.Files)
            await File.WriteAllTextAsync(Path.Combine(_project.FullName, name), text);
        foreach (var line in test.Prepare ?? [])
            RealTools.Run(line, _project.FullName, place);
        var model = await DebugAsync(debugger, RealTools.Environment(place, _project.FullName), StopAtTheLine(debugger, test, place));

        var all = string.Join("\n\n", model.Results);
        Assert.True(model.Stop is not null && System.Text.RegularExpressions.Regex.IsMatch(model.Stop, @"\bvalue=42\b"), all);
        Assert.True(model.Finished, all);
        Assert.False(model.ToldAgain, all);
        await RealTools.AssertNothingLeftAsync(_project.FullName);
    }

    /// <summary>Asked for by <c>stopOnEntry</c>. There it can be looked at, it has not run yet, and a breakpoint can be set.</summary>
    [RealToolTheory(List)]
    [RealToolData(List)]
    public async Task AProgram_StopsAtItsStart_AndAtABreakpointThatIsSetThere(string debugger, string place)
    {
        var test = Cases[debugger];
        foreach (var (name, text) in test.Files)
            await File.WriteAllTextAsync(Path.Combine(_project.FullName, name), text);
        foreach (var line in test.Prepare ?? [])
            RealTools.Run(line, _project.FullName, place);

        var model = await DebugAsync(debugger, RealTools.Environment(place, _project.FullName),
            new { action = "launch", target = Target(test, place), adapterId = debugger, stopOnEntry = true }, new { path = test.File, line = test.Line });

        var all = string.Join("\n\n", model.Results);
        Assert.True(model.Start is not null && !System.Text.RegularExpressions.Regex.IsMatch(model.Start, @"\bvalue=42\b"), all);
        Assert.True(model.Stop is not null && System.Text.RegularExpressions.Regex.IsMatch(model.Stop, @"\bvalue=42\b"), all);
        Assert.True(model.Finished, all);
        await RealTools.AssertNothingLeftAsync(_project.FullName);
    }

    /// <summary>With all of the internet a sandbox shares the machine's network, and any program there could run code through the debugger.</summary>
    [RealToolTheory(List)]
    [RealToolData(List)]
    public async Task ADebuggerThatListensOnAPort_IsRefused_WithTheMachinesNetwork(string debugger, string place)
    {
        if (place != "here" || BuiltInDebugAdapterCatalog.Entries.Single(entry => entry.Descriptor.Id == debugger).Descriptor.Port is null || OperatingSystem.IsWindows())
            return; // only these listen, and only here the network can be the machine's
        var test = Cases[debugger];
        foreach (var (name, text) in test.Files)
            await File.WriteAllTextAsync(Path.Combine(_project.FullName, name), text);

        var model = await DebugAsync(debugger, new LocalEnvironment(_project.FullName) { AllowEscape = false, Internet = SandboxInternet.All }, StopAtTheLine(debugger, test, place));

        Assert.Null(model.Stop);
        Assert.Contains(model.Results, static result => result.Contains("other programs of this machine could use it", StringComparison.Ordinal));
        await RealTools.AssertNothingLeftAsync(_project.FullName);
    }

    /// <summary>What a compiler makes is called <c>.exe</c> on Windows.</summary>
    private static object Target(Case test, string place) =>
        OperatingSystem.IsWindows() && place == "here" && test.Target.GetProperty("targetKind").GetString() == "executable" && test.Target.GetProperty("path").GetString()! is var path && !Path.HasExtension(path)
            ? new { targetKind = "executable", path = path + ".exe" }
            : test.Target;

    private static object StopAtTheLine(string debugger, Case test, string place) => new
    {
        action = "launch", target = Target(test, place), adapterId = debugger,
        initialConfiguration = new { sourceBreakpoints = new[] { new { path = test.File, line = test.Line } } }
    };

    private static async Task<ScriptedDebugger> DebugAsync(string debugger, ProvisionedEnvironment environment, object launch, object? breakpoint = null)
    {
        var model = new ScriptedDebugger(launch, breakpoint);

        await using (var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(environment)
            .AddAgent("coder", new AgentConfig { Name = "coder", MaxAgenticIterations = 60 }
                .WithToolHarness<CodingToolHarness>(options => options.Configure(new CodingHarnessConfig
                {
                    Debuggers = new() { EnabledAdapters = [debugger], EnabledExperimentalAdapters = [debugger] },
                }))
                .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test"))
            .BuildAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        }
        return model;
    }

    /// <param name="Files">The project, by name.</param>
    /// <param name="Target">What is debugged, as the agent names it.</param>
    /// <param name="File">Where the breakpoint is; there the variable <c>value</c> is 42.</param>
    /// <param name="Line">The breakpoint's line.</param>
    /// <param name="Prepare">What has to run in the project first, such as a compiler.</param>
    internal sealed record Case(
        IReadOnlyDictionary<string, string> Files, JsonElement Target, string File, int Line, IReadOnlyList<string>? Prepare);
}
