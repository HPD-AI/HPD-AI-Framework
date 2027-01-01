using System.Text.RegularExpressions;
using System.Xml.Linq;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Runtime;
using HPDOS.ToolHarnesses.Middleware;
using HPDOS.ToolHarnesses.Middleware.Generated;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>Every declared language server: an agent edits a file of a small project, and learns from the server what it broke.</summary>
[Collection(DebugRealAdapterCollection.Name)]
public sealed class RealLanguageServerTests : IDisposable
{
    private const string List = "language-servers.json";
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-language-");

    public void Dispose() => _project.Delete(recursive: true);

    [Fact]
    public void EveryDeclaredServer_IsInTheList() =>
        Assert.Equal(Definitions.Select(static server => server.Id).Order(StringComparer.Ordinal), Cases.Select(static test => test.Value.Server ?? test.Key).Distinct().Order(StringComparer.Ordinal));

    [RealToolTheory(List)]
    [RealToolData(List)]
    public async Task AnErrorTheAgentMakes_ReachesIt_AndIsGoneAfterTheFix(string server, string place)
    {
        var test = Prepare(server, place);

        await EditAsync(server, test, RealTools.Environment(place, _project.FullName));
    }

    [RealToolTheory(List)]
    [RealToolData(List)]
    public async Task AServerOfTheProject_IsUsedBeforeTheOneOnThePath(string server, string place)
    {
        var test = Prepare(server, place);
        var program = test.Program;
        if (Directory.Exists(Path.Combine(_project.FullName, "node_modules", ".bin")) &&
            Directory.EnumerateFiles(Path.Combine(_project.FullName, "node_modules", ".bin"), program + "*").Any())
            return; // the project already brings it, and the other test used that
        // The project's own notes that it was started, then does what the installed one does.
        if (OperatingSystem.IsWindows() && place == "here")
            Write($"bin/{program}.cmd", $"@echo off\r\necho used> \"%~dp0used\"\r\n{program} %*\r\n");
        else if (Write($"bin/{program}", $"#!/bin/sh\necho used > \"${{0%/*}}/used\"\nexec {program} \"$@\"\n") is var script && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(script,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await EditAsync(server, test, RealTools.Environment(place, _project.FullName));

        Assert.True(File.Exists(Path.Combine(_project.FullName, "bin", "used")));
    }

    private async Task EditAsync(string server, Case test, ProvisionedEnvironment environment)
    {
        server = test.Server ?? server;
        var model = new ScriptedCoder(
            new("ReadFile", new { path = test.File }),
            new("EditFile", new { path = test.File, edits = new[] { new { oldString = test.Right, newString = test.Wrong } } }),
            new("EditFile", new { path = test.File, edits = new[] { new { oldString = test.Wrong, newString = test.Right } } }));
        await using (var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(environment)
            .AddAgent("coder", new AgentConfig { Name = "coder", MaxAgenticIterations = 20 }
                .WithToolHarness<CodingToolHarness>(options => options.Configure(new CodingHarnessConfig
                {
                    LanguageServers = new()
                    {
                        EnabledServers = [server],
                        DisabledServers = [.. Definitions.Select(static definition => definition.Id).Where(id => id != server)],
                    },
                }))
                .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test"))
            .BuildAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        }

        var all = string.Join("\n\n", model.Results);
        Assert.True(model.Results.Count == 3, all);
        var line = test.Line ?? test.Files[test.File][..test.Files[test.File].IndexOf(test.Right, StringComparison.Ordinal)].Count(static c => c == '\n') + 1;
        var errors = Errors(model.Results[1], server);
        Assert.True(errors.Any(error => error.Line == line && Regex.IsMatch(error.Message, test.Says) && error.Path.EndsWith(test.File, StringComparison.Ordinal)),
            $"Expected '{test.Says}' in line {line}.\n{all}");
        // Said to be checked, and not only silent.
        Assert.True(model.Results[2].Contains("status=\"available\"", StringComparison.Ordinal) && !Errors(model.Results[2], server).Any(), all);

        await RealTools.AssertNothingLeftAsync(_project.FullName);
    }

    private static IEnumerable<(string Path, int Line, string Message)> Errors(string result, string server) =>
        from Match block in Regex.Matches(result, "<language_server_diagnostics.*?</language_server_diagnostics>", RegexOptions.Singleline)
        from diagnostics in XElement.Parse(block.Value).Elements("diagnostics")
        where diagnostics.Attribute("server")!.Value == server
        from diagnostic in diagnostics.Elements("diagnostic")
        select (diagnostics.Attribute("path")!.Value, int.Parse(diagnostic.Attribute("line")!.Value), diagnostic.Value);

    private Case Prepare(string server, string place)
    {
        var test = Cases[server];
        foreach (var (name, text) in test.Files)
            Write(name, text);
        foreach (var line in test.Prepare ?? [])
            RealTools.Run(line, _project.FullName, place);
        return test;
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_project.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static IReadOnlyDictionary<string, Case> Cases { get; } = RealTools.Load<Case>(List);

    private static IReadOnlyList<LanguageServerDefinition> Definitions { get; } = [.. new GeneratedLanguageServerRegistryProvider().GetAll()];

    /// <param name="Files">The project, by name.</param>
    /// <param name="File">The one that is edited: <paramref name="Right"/> becomes <paramref name="Wrong"/> and back.</param>
    /// <param name="Says">A pattern of the error's text.</param>
    /// <param name="Line">Where the error is, when it is not where the edit is.</param>
    /// <param name="Program">The program's name.</param>
    /// <param name="Server">The declared server, when the name in the list is not its own.</param>
    /// <param name="Prepare">What has to run in the project first, such as a package manager.</param>
    internal sealed record Case(
        IReadOnlyDictionary<string, string> Files, string File, string Right, string Wrong, string Says, string Program, string? Server, int? Line, IReadOnlyList<string>? Prepare);
}
