using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Environment.Containers.Docker;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Coding.AgentTasks;

/// <summary>
/// One agent with one language server or debugger, in one place, at the small project that the tests with the real tools have for it. What the
/// tool answered is judged and not only what the agent says, so an agent that works the answer out by itself does not pass.
/// </summary>
internal sealed partial class ToolRun : TaskRun
{
    private static readonly JsonElement Servers = Load("language-servers.json"), Debuggers = Load("debuggers.json");
    private readonly JsonElement _case;

    private ToolRun(string tool, string place, string folder, JsonElement @case) : base(folder) => (Tool, Place, _case) = (tool, place, @case);

    public static IEnumerable<string> Names => Servers.EnumerateObject().Concat(Debuggers.EnumerateObject()).Select(static tool => tool.Name);
    public static bool IsDebugger(string tool) => Debuggers.TryGetProperty(tool, out _);

    public string Tool { get; }
    /// <summary><c>here</c>, or the image of a container.</summary>
    public string Place { get; }

    private string File => _case.GetProperty("file").GetString()!;

    public override string Ask => IsDebugger(Tool)
        ? $"""
            Find out with the debugger, and not by reading or running the program, what the variable "value" is when {File} is about to run line {_case.GetProperty("line")}.
            Debug this target: {_case.GetProperty("target")}. It is already built. Then let the program go on until it has ended.
            Answer with the value the debugger showed.
            """
        : $"""
            Make this mistake in {File} on purpose, with one edit: change
            {_case.GetProperty("right")}
            to
            {_case.GetProperty("wrong")}
            and read what the result of the edit says about errors. Then repair it, with one more edit, so that the file is as it was.
            Answer with every error that was reported after the mistake, word for word and with its line, or with "nothing was reported". Say also
            whether an error was still reported after the repair. The task is done when the mistake was reported and gone after the repair.
            """;

    public override string[] Functions => IsDebugger(Tool) ? ["ReadFile", "Debug"] : ["ReadFile", "EditFile"];

    public override CodingHarnessConfig Harness => IsDebugger(Tool)
        ? new() { LanguageServers = new() { Enabled = false }, Debuggers = new()
            {
                EnabledAdapters = [Tool], EnabledExperimentalAdapters = [Tool],
                DisabledAdapters = [.. Debuggers.EnumerateObject().Select(static d => d.Name).Where(name => name != Tool)]
            } }
        : new() { LanguageServers = new() { EnabledServers = [Server], DisabledServers = [.. Servers.EnumerateObject().Select(static s => s.Name).Where(name => name != Server && !name.Contains(' '))] } };

    // Two versions of a program can be the same server.
    private string Server => _case.TryGetProperty("server", out var server) ? server.GetString()! : Tool;

    public override ProvisionedEnvironment Environment => Place == "here"
        ? new LocalEnvironment(Folder) { AllowEscape = false }
        : new DockerEnvironment(Place, Folder);

    public static async Task<ToolRun> OpenAsync(string tool, string place, string folder, CancellationToken ct)
    {
        var @case = (IsDebugger(tool) ? Debuggers : Servers).GetProperty(tool);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        foreach (var file in @case.GetProperty("files").EnumerateObject())
        {
            var path = Path.Combine(folder, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await System.IO.File.WriteAllTextAsync(path, file.Value.GetString(), ct);
        }
        var run = new ToolRun(tool, place, folder, @case);
        foreach (var line in @case.TryGetProperty("prepare", out var prepare) ? prepare.EnumerateArray().Select(static line => line.GetString()!) : [])
            // A program is built where it is debugged, because what a compiler writes names the folder. Packages come from here: a container may
            // have no internet.
            await run.NeedsAsync(place != "here" && IsDebugger(tool) ? $"docker run --rm -v '{folder}:/workspace' -w /workspace '{place}' sh -c '{line}'" : line, ct);
        return run;
    }

    protected override Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct) =>
        Task.FromResult(IsDebugger(Tool) ? JudgeDebugger(turn) : JudgeServer(turn));

    private static OracleResult JudgeDebugger(TurnEvaluationContext ctx)
    {
        var said = string.Join('\n', ctx.ToolCalls.Where(static call => call.Name == "Debug").Select(static call => call.Result));
        return !Shown().IsMatch(said) ? OracleResult.Fail("the debugger never showed value=42")
            : !ctx.OutputText.Contains("42", StringComparison.Ordinal) ? OracleResult.Fail("the debugger showed 42, and the agent did not say so")
            : OracleResult.Pass();
    }

    private OracleResult JudgeServer(TurnEvaluationContext ctx)
    {
        var edits = ctx.ToolCalls.Where(static call => call.Name == "EditFile").Select(static call => call.Result).ToArray();
        var says = _case.GetProperty("says").GetString()!;
        var file = System.IO.File.ReadAllText(Path.Combine(Folder, File));
        return edits.Length == 0 ? OracleResult.Fail("nothing was edited")
            : !edits.Any(edit => edit.Contains("<diagnostic ", StringComparison.Ordinal) && Regex.IsMatch(WebUtility.HtmlDecode(edit), says))
                ? OracleResult.Fail($"no edit answered with '{says}'")
            : edits[^1].Contains("<diagnostic ", StringComparison.Ordinal) || !edits[^1].Contains("status=\"available\"", StringComparison.Ordinal)
                ? OracleResult.Fail("the last edit was not answered with a file without errors")
            : file.ReplaceLineEndings("\n") != _case.GetProperty("files").GetProperty(File).GetString()!.ReplaceLineEndings("\n") ? OracleResult.Fail("the file is not as it was")
            // An answer in Markdown may write \` for `.
            : !Regex.IsMatch(ctx.OutputText.Replace("\\`", "`", StringComparison.Ordinal), says) ? OracleResult.Fail("the error was reported, and the agent did not say so")
            : OracleResult.Pass();
    }

    private static JsonElement Load(string list) => JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RealTools", list))).RootElement;

    [GeneratedRegex(@"\bvalue=42\b")]
    private static partial Regex Shown();
}
