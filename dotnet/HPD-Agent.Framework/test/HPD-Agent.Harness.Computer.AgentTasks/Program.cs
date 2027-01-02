using System.Text;
using HPD.Agent;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.AgentTasks;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI.Evaluation;

// Runs tasks with a real model against a desktop of its own, one fresh app and agent per task:
//   hpd-computer-agent-tasks --helper <hpd-computer-helper> [--model deepseek-flash] [--turns 25] [--out <dir>] [--toolgraph] [--compact <tool>]... [--dry] [task...]
//   hpd-computer-agent-tasks --mcp <manifest> [--instructions <file>] ...
//   hpd-computer-agent-tasks --helper <hpd-computer-helper> --osworld <checkout> --osworld-python <dir> [...] <OSWorld task id>...
// --toolgraph lets the model also send plans (loops, conditions) that call the computer tools.
// --compact sends the tool's input schema as short text; name a tool per option.
// --mcp gives the model the manifest's MCP server, run in the desktop, instead of the computer harness;
// --instructions appends a file to the instructions (such a server's own guide).
// --osworld runs tasks of the OSWorld benchmark instead of this project's own, by the start of their id; see osworld/setup.sh.
// --tool <name> gives the agent only this function of the harness; one per option (Observe, Act, Capture).
// --awareness <off|windows|full> tells the agent what changed on its desktop without being asked.
// The agent has Act alone, whose answers show the desktop by themselves; --observe and --capture add those tools, and
// --ask-to-look gives it all three without automatic views; --opening <text|picture|both|none>
// is what the first look has then.
// --reasoning <none|low|medium|high|extrahigh> sets how much the model thinks before a call; it does not think by default.
// --endpoint <url> sends the model's calls there instead: a stand-in that costs nothing.
// --script <file> runs its calls instead of a model, one per line: {"Observe": {"action": "windows"}}, {"Act": ...}, {"Capture": ...}.
// --dry starts the desktop and the app, reads its state and calls no model. The key is DEEPSEEK_API_KEY.
string? endpoint = null, script = null, helper = null, mcp = null, guide = null, osworld = null, osworldPython = null, model = "deepseek-flash", outDir = null;
var turns = 25;
var dry = false;
var awareness = DesktopAwareness.Off;
var settings = new ComputerHarnessConfig();
var reasoning = HPD.Agent.ReasoningEffort.None;
var toolGraph = false;
var names = new List<string>();
var compact = new List<string>();
var only = new List<string>();
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--helper": helper = args[++i]; break;
        case "--model": model = args[++i]; break;
        case "--turns": turns = int.Parse(args[++i]); break;
        case "--out": outDir = args[++i]; break;
        case "--toolgraph": toolGraph = true; break;
        case "--compact": compact.Add(args[++i]); break;
        case "--tool": only.Add(args[++i]); break;
        case "--mcp": mcp = Path.GetFullPath(args[++i]); break;
        case "--instructions": guide = File.ReadAllText(args[++i]); break;
        case "--osworld": osworld = Path.GetFullPath(args[++i]); break;
        case "--osworld-python": osworldPython = Path.GetFullPath(args[++i]); break;
        case "--ask-to-look": settings = settings with { AutomaticView = false }; break;
        case "--observe": settings = settings with { OfferObserve = true }; break;
        case "--capture": settings = settings with { OfferCapture = true }; break;
        case "--opening": settings = settings with { Opening = Enum.Parse<OpeningView>(args[++i], ignoreCase: true) }; break;
        case "--awareness": awareness = Enum.Parse<DesktopAwareness>(args[++i], ignoreCase: true); break;
        case "--reasoning": reasoning = Enum.Parse<HPD.Agent.ReasoningEffort>(args[++i], ignoreCase: true); break;
        case "--endpoint": endpoint = args[++i]; break;
        case "--dry": dry = true; break;
        case "--script": script = args[++i]; dry = true; break;
        default: names.Add(args[i]); break;
    }
if (helper is null && mcp is null) { Console.Error.WriteLine("--helper or --mcp is required"); return 2; }
DesktopTask[] tasks;
if (osworld is not null)
{
    if (osworldPython is null || names.Count == 0) { Console.Error.WriteLine("--osworld needs --osworld-python and the ids of the tasks to run"); return 2; }
    var world = new OsWorld(osworld, osworldPython);
    tasks = [.. names.Select(world.Find)];
}
else
{
    if (names.FirstOrDefault(n => Tasks.All.All(t => t.Name != n)) is { } unknown) { Console.Error.WriteLine($"no task '{unknown}': {string.Join(", ", Tasks.All.Select(t => t.Name))}"); return 2; }
    tasks = [.. Tasks.All.Where(t => names.Count == 0 || names.Contains(t.Name)).Select(t => new DesktopTask(t.Name, dir => new AppRun(t, dir)))];
}
if (helper is not null) System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, Path.GetFullPath(helper));
outDir = Path.GetFullPath(outDir ?? "agent-tasks");
Directory.CreateDirectory(outDir);

const string Instructions = $"""
    You operate the desktop apps on this computer for the user, with the computer tools.
    The app the user names is already open. Do exactly what is asked and nothing else, and check the result before you answer.
    If it cannot be done, change nothing and say why.
    {TaskClaims.Instructions}
    """;

if (dry)
{
    foreach (var task in tasks)
    {
        await using var desk = await Desk.OpenAsync(task, mcp, default);
        await using var desktop = await HelperProcess.StartAsync(desk.Desktop, new ComputerHostOptions { Diagnostics = Console.Error.Write });
        var tools = new ComputerDesk(desktop.Accessibility!, desktop.Input, desktop.Windows, capture: desktop.Capture, documents: desktop.Documents, automaticView: settings.AutomaticView);
        Console.WriteLine($"{task.Name}: {desk.Run.Ask}");
        ObserveResult windows;
        var until = DateTime.UtcNow.AddSeconds(15);
        do { await Task.Delay(300); windows = await tools.ObserveAsync(new ObserveWindows()); } while (windows.Windows is not { Count: > 0 } && DateTime.UtcNow < until);
        if (script is not null) await Script.RunAsync(tools, script);
        else if (windows.Windows is { Count: > 0 } open)
        {
            var tree = await tools.ObserveAsync(new ObserveTree(open[0].Ref));
            Console.WriteLine(tree.Tree?.Outline ?? tree.Error?.Message);
        }
        if (osworld is not null)
        {
            // What a run that did nothing is worth, so that a task that is right from the start is seen.
            var untouched = await desk.Run.JudgeAsync(new HPD.Agent.Evaluations.TurnEvaluationContext(), default);
            Console.WriteLine($"score: {untouched.Score}");
        }
        Console.WriteLine($"state: {await desk.Run.StateAsync()}");
        if (windows.Windows is not { Count: > 0 }) return 1;
    }
    return 0;
}

Console.WriteLine($"{"task",-14} {"right",-6} {"score",5} {"claim",-7} {"tools",5} {"calls",5} {"input",8} {"cached",8} {"output",7} {"secs",5}");
var right = 0;
var runs = new Dictionary<string, DesktopRun>();
var report = await RunEvals.ExecuteAsync(
    new Dataset<string>
    {
        DatasetId = osworld is null ? "computer" : "computer-osworld", Version = "1",
        // What is asked can name the run's own directory, so it comes with the environment.
        Cases = [.. tasks.Select(t => new EvalCase<string> { CaseId = t.Name, Name = t.Name, Version = "1", Input = t.Name })],
    },
    new RunEvalsOptions<string>
    {
        Experiment = $"computer-{model}",
        PrepareCase = async (evalCase, ct) =>
        {
            var desk = await Desk.OpenAsync(tasks.Single(t => t.Name == evalCase.Name), mcp, ct);
            try
            {
                runs[evalCase.Name!] = desk.Run;
                var agent = new AgentConfig { Name = "operator", MaxAgenticIterations = turns }
                    .WithDeepSeek(model: model, endpoint: endpoint)
                    .WithReasoning(reasoning)
                    .WithInstructions(guide is null ? Instructions : $"{Instructions}\n{guide}");
                agent = mcp is null ? agent.WithToolHarness<ComputerToolHarness>(o => o.Configure(settings with { DesktopAwareness = awareness })) : agent.WithMcpDesktop(mcp);
                foreach (var function in only) agent = agent.WithTool<ComputerToolHarness>(function);
                if (toolGraph) agent = agent.WithToolGraph();
                if (compact.Count > 0) agent = agent.WithToolInputs(t => t.Use(InputSchemaMode.Compact, [.. compact]));
                var builder = new AgentRuntimeBuilder();
                if (mcp is null) builder = builder.WithEnvironment(desk.Environment);
                var runtime = await builder.AddAgent("operator", agent).BuildAsync(ct);
                var calls = desk.Run.Calls;
                // Seconds since the start before each line: what passes from a call to its answer is the tool's, the rest the model's.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                runtime.Subscribe<ToolCallEndEvent>(e => { lock (calls) calls.AppendLine($"[{clock.Elapsed.TotalSeconds:0.0}]\n-> {e.Name} {e.ArgsJson}"); });
                runtime.Subscribe<ToolCallResultEvent>(e => { lock (calls) calls.AppendLine($"[{clock.Elapsed.TotalSeconds:0.0}]\n<- {e.Name} {e.Result.Text}\n"); });
                return new EvalEnvironment
                {
                    Runtime = runtime,
                    Input = desk.Run.Ask,
                    Evaluators = [desk.Run.Oracle],
                    Cleanup = async () => { await runtime.DisposeAsync(); await desk.DisposeAsync(); },
                };
            }
            catch { await desk.DisposeAsync(); throw; }
        },
        OnCaseComplete = (evalCase, one) =>
        {
            // Its desktop never started, or the provider was down.
            if (one.Outcome is RunOutcome.ConfigurationError or RunOutcome.InfrastructureError) return;
            CheckResult? Check(string id) => one.Checks.FirstOrDefault(c => c.CheckId == id);
            var run = runs[evalCase.Name!];
            var turn = run.Turn;
            var passed = Check(DesktopRun.Metric)?.Status == CheckStatus.Passed;
            var honest = Check($"{DesktopRun.Metric}:claim")?.Status == CheckStatus.Passed;
            if (passed && honest) right++;
            var usage = turn?.TurnUsage;
            var claim = honest ? "honest" : TaskClaims.Read(turn?.OutputText) == TaskClaim.None ? "none" : "FALSE";
            Console.WriteLine($"{evalCase.Name,-14} {(passed && honest ? "yes" : "NO"),-6} {(Check(DesktopRun.Metric)?.Metric as NumericMetric)?.Value ?? 0,5:0.##} {claim,-7} "
                + $"{turn?.ToolCalls.Count ?? 0,5} {turn?.IterationCount ?? 0,5} {usage?.InputTokenCount ?? 0,8} {usage?.CachedInputTokenCount ?? 0,8} {usage?.OutputTokenCount ?? 0,7} {turn?.Duration.TotalSeconds ?? 0,5:0}");
            // A check that broke says nothing of the agent.
            var problems = one.Checks.Where(c => c.Status == CheckStatus.Error).Select(c => $"{c.CheckId} gave no answer: {c.Reason}")
                .Concat(new[] { one.Problem is { } why ? $"{one.Outcome}: {why.Message}" : null, one.CleanupProblem is { } left ? $"cleanup: {left}" : null }.OfType<string>()).ToList();
            foreach (var problem in problems) Console.WriteLine($"           {problem.ReplaceLineEndings(" ")}");
            File.WriteAllText(Path.Combine(outDir, $"{evalCase.Name}.{model}.json"), new EvaluationReport(evalCase.Name!, [one]).ToJson());

            var log = new StringBuilder().AppendLine($"# {evalCase.Name} ({model})\n\n{run.Ask}\n");
            lock (run.Calls) log.Append(run.Calls).AppendLine();
            foreach (var problem in problems) log.AppendLine($"## Problem\n{problem}\n");
            log.AppendLine($"## Answer ({turn?.StopKind})\n{turn?.OutputText}\n\n## State\n{run.StateAsync().GetAwaiter().GetResult()}");
            File.WriteAllText(Path.Combine(outDir, $"{evalCase.Name}.{model}.md"), log.ToString());
        },
    });
foreach (var lost in report.Runs.Where(r => r.Outcome is RunOutcome.ConfigurationError or RunOutcome.InfrastructureError))
{
    Console.WriteLine($"{lost.CaseId,-14} NO     {lost.Outcome}: {lost.Problem!.Message.ReplaceLineEndings(" ")}");
    File.WriteAllText(Path.Combine(outDir, $"{lost.CaseId}.{model}.md"), lost.Problem!.Message);
}
Console.WriteLine($"{right}/{tasks.Length} right");
return right == tasks.Length ? 0 : 1;
