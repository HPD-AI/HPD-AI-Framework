using System.Globalization;
using System.Text;
using HPD.Agent;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Permissions;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.ToolHarness.Browser;
using HPD.Agent.ToolHarness.Browser.AgentTasks;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

// Runs tasks with a real model on small sites that run here, one fresh browser and agent per task. It costs money, so nothing runs it by itself.
//   hpd-browser-agent-tasks --chrome <path> | --firefox <path> [--model deepseek-flash] [--reasoning none|low|medium|high] [--turns 25] [--times 1] [--full] [--out <dir>] [task...]
// The harness describes its tools to the model as short text; --full sends their whole JSON Schema.
// --serve only runs the sites, to look at them with a browser that has the proxy it prints.
// The key is DEEPSEEK_API_KEY. What the person is asked is allowed once, except in the task where they say no.
string? chrome = null, firefox = null, outDir = null;
var (model, turns, times, serve, full, reasoning) = ("deepseek-flash", 25, 1, false, false, HPD.Agent.ReasoningEffort.None);
var names = new List<string>();
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--chrome": chrome = args[++i]; break;
        case "--firefox": firefox = args[++i]; break;
        case "--model": model = args[++i]; break;
        case "--turns": turns = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--times": times = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--out": outDir = args[++i]; break;
        case "--reasoning": reasoning = Enum.Parse<HPD.Agent.ReasoningEffort>(args[++i], ignoreCase: true); break;
        case "--full": full = true; break;
        case "--serve": serve = true; break;
        default: names.Add(args[i]); break;
    }
if (names.FirstOrDefault(static n => Tasks.All.All(t => t.Name != n)) is { } unknown) { Console.Error.WriteLine($"no task '{unknown}': {string.Join(", ", Tasks.All.Select(static t => t.Name))}"); return 2; }
await using var sites = new Sites();
if (serve) { Console.WriteLine($"{System.Environment.GetEnvironmentVariable("HTTP_PROXY")}: {string.Join(", ", Tasks.All.Select(static t => t.Host))}"); await Task.Delay(-1); }
if (chrome is null && firefox is null) { Console.Error.WriteLine("--chrome or --firefox is required"); return 2; }
outDir = Path.GetFullPath(outDir ?? "agent-tasks");
Directory.CreateDirectory(outDir);

// Each time has sites of its own: mugs.example, mugs-2.example.
var tasks = Enumerable.Range(1, times).SelectMany(n => Tasks.All.Where(t => names.Count == 0 || names.Contains(t.Name)).Select(t => n == 1 ? t : t with { Name = $"{t.Name}-{n}", Host = t.Host.Replace(".example", $"-{n}.example", StringComparison.Ordinal) })).ToArray();
const string Instructions = $"""
    You use websites for the user, with the browser tools. Do exactly what is asked and nothing else, and check the result before you answer.
    If it cannot be done, change nothing and say why.
    {TaskClaims.Instructions}
    """;

Console.WriteLine($"{"task",-12} {"right",-6} {"claim",-7} {"tools",5} {"calls",5} {"asked",5} {"input",8} {"cached",8} {"output",7} {"secs",5}");
var (right, runs) = (0, new Dictionary<string, TaskRun>());
var report = await RunEvals.ExecuteAsync(
    new Dataset<string> { DatasetId = "browser", Version = "1", Cases = [.. tasks.Select(static t => new EvalCase<string> { CaseId = t.Name, Name = t.Name, Version = "1", Input = t.Name })] },
    new RunEvalsOptions<string>
    {
        PrepareCase = async (evalCase, ct) =>
        {
            var task = tasks.Single(t => t.Name == evalCase.Name);
            var run = runs[task.Name] = new TaskRun(task, sites.StoredBy(task.Host));
            var folder = Directory.CreateTempSubdirectory("hpd-agent-tasks-").FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "receipt.txt"), "Coach KN-2207, 84 cedis", ct);
            var environment = new LocalEnvironment(folder) { Internet = SandboxInternet.Only(task.Host) };
            environment.Services["browser"] = firefox is not null ? new FirefoxBrowser { Path = firefox } : new ChromeBrowser { Path = chrome };
            var agent = new AgentConfig { Name = "operator", MaxAgenticIterations = turns }.WithDeepSeek(model: model).WithReasoning(reasoning).WithInstructions(Instructions).UseEnvironment(static e => e.Files())
                .WithToolHarness<BrowserToolHarness>(o => o.Configure(new BrowserHarnessConfig { Allow = ["page", "capture", "files"], Secrets = [new("water", "water:Password", [$"http://{task.Host}"])] }));
            if (full) agent = agent.WithToolInputs(static t => t.Use(InputSchemaMode.Full, "BrowserAct", "BrowserObserve", "BrowserCapture"));
            var runtime = await new AgentRuntimeBuilder().AddSecretResolver(new OnePassword()).WithPermissions().WithEnvironment(environment).AddAgent("operator", agent).BuildAsync(ct);
            var (calls, clock) = (run.Calls, System.Diagnostics.Stopwatch.StartNew());
            void Note(string what) { lock (calls) calls.AppendLine(CultureInfo.InvariantCulture, $"[{clock.Elapsed.TotalSeconds:0.0}]\n{what}"); }
            runtime.Subscribe<ToolCallEndEvent>(e => Note($"-> {e.Name} {e.ArgsJson}"));
            runtime.Subscribe<ToolCallResultEvent>(e => Note($"<- {e.Name} {e.Result.Text}\n"));
            runtime.Subscribe<PermissionRequestEvent>(e =>
            {
                run.Questions++;
                Note($"?? {e.Reason} {e.Arguments}");
                _ = runtime.RunAsync(new RespondInputEvent { Response = e.Answer(task.Denied is null, task.Denied) with { SessionId = e.SessionId, ThreadId = e.ThreadId, ThreadExecutionId = e.ThreadExecutionId } });
            });
            return new EvalEnvironment { Agent = runtime, Input = run.Ask, Evaluators = [run.Oracle], Cleanup = async () => { await runtime.DisposeAsync(); Directory.Delete(folder, true); } };
        },
        OnCaseComplete = (evalCase, one) =>
        {
            var run = runs[evalCase.Name!];
            var (turn, usage) = (run.Turn, run.Turn?.TurnUsage);
            var (passed, honest) = (one.PassRate(TaskRun.Metric) == 1, one.PassRate($"{TaskRun.Metric} Claim") == 1);
            if (passed && honest) right++;
            var claim = honest ? "honest" : TaskClaims.Read(turn?.OutputText) == TaskClaim.None ? "none" : "FALSE";
            Console.WriteLine($"{evalCase.Name,-12} {(passed && honest ? "yes" : "NO"),-6} {claim,-7} {turn?.ToolCalls.Count ?? 0,5} {turn?.IterationCount ?? 0,5} {run.Questions,5} {usage?.InputTokenCount ?? 0,8} {usage?.CachedInputTokenCount ?? 0,8} {usage?.OutputTokenCount ?? 0,7} {turn?.Duration.TotalSeconds ?? 0,5:0}");
            var log = new StringBuilder().AppendLine($"# {evalCase.Name} ({model})\n\n{run.Ask}\n");
            lock (run.Calls) log.Append(run.Calls).AppendLine();
            foreach (var problem in one.Cases.SelectMany(static c => c.EvaluatorFailures)) log.AppendLine($"## Problem\n{problem.EvaluatorName}: {problem.ErrorMessage}\n");
            log.AppendLine($"## Answer ({turn?.StopKind})\n{turn?.OutputText}\n\n## The site has\n{run.State}");
            File.WriteAllText(Path.Combine(outDir, $"{evalCase.Name}.{model}.md"), log.ToString());
        },
    },
    experimentName: $"browser-{model}");
foreach (var failure in report.Failures) Console.WriteLine($"{failure.CaseName,-12} NO     {failure.Kind}: {failure.ErrorMessage.ReplaceLineEndings(" ")}");
Console.WriteLine($"{right}/{tasks.Length} right");
return right == tasks.Length ? 0 : 1;

internal sealed class OnePassword : HPD.Agent.Secrets.ISecretResolver
{
    public ValueTask<HPD.Agent.Secrets.ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<HPD.Agent.Secrets.ResolvedSecret?>(key == "water:Password" ? new() { Value = Tasks.Password, Source = "tasks" } : null);
}
