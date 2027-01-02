using System.Globalization;
using System.Text;
using HPD.Agent;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Permissions;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.ToolHarness.Browser;
using HPD.Agent.ToolHarness.Browser.AgentTasks;
using HPD.Agent.ToolHarness.Computer;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

// Runs tasks with a real model on small sites that run here, one fresh browser and agent per task. It costs money, so nothing runs it by itself.
//   hpd-browser-agent-tasks --chrome <path> | --firefox <path> [--model deepseek-flash] [--reasoning none|low|medium|high] [--turns 25] [--times 1] [--full] [--out <dir>] [--way all|act|nopicture|scripts|computer]... [task...]
// --way, more than once, compares: each task runs in every way, and the ways take turns. all is the harness as it is, act is BrowserAct alone, nopicture is without BrowserCapture, scripts allows
// scripts, and computer is the computer harness's Act on the same browser in a window (--desktop-chrome <a full Chrome>; its helper's path in HPD_COMPUTER_HELPER). Tasks that need files, a
// secret or the person's no are then left out, since the computer harness does not do them.
// The harness describes its tools to the model as short text; --full sends their whole JSON Schema.
// --serve only runs the sites, to look at them with a browser that has the proxy it prints.
// The key is DEEPSEEK_API_KEY. What the person is asked is allowed once, except in the task where they say no.
string? chrome = null, firefox = null, desktopChrome = null, outDir = null;
var ways = new List<string>();
var (model, turns, times, serve, full, reasoning) = ("deepseek-flash", 25, 1, false, false, HPD.Agent.ReasoningEffort.None);
var names = new List<string>();
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--chrome": chrome = args[++i]; break;
        case "--firefox": firefox = args[++i]; break;
        case "--desktop-chrome": desktopChrome = Path.GetFullPath(args[++i]); break;
        case "--way": ways.Add(args[++i]); break;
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
if (ways.FirstOrDefault(static w => w is not ("all" or "act" or "nopicture" or "scripts" or "computer")) is { } strange) { Console.Error.WriteLine($"no way '{strange}'"); return 2; }
if (ways.Contains("computer") && desktopChrome is null) { Console.Error.WriteLine("--way computer needs --desktop-chrome"); return 2; }
var comparing = ways.Count > 0;
if (!comparing) ways.Add("all");
outDir = Path.GetFullPath(outDir ?? "agent-tasks");
Directory.CreateDirectory(outDir);

// Each run has sites of its own: mugs.example, mugs-2.example, mugs-2-act.example.
var chosen = Tasks.All.Where(t => (names.Count == 0 || names.Contains(t.Name)) && !(comparing && t.Name is "invoices" or "claims" or "denied")).ToArray();
var tasks = (from n in Enumerable.Range(1, times) from t in chosen from w in Enumerable.Range(0, ways.Count) let way = ways[(w + n) % ways.Count]
             let more = (n == 1 ? "" : $"-{n}") + (comparing ? $"-{way}" : "")
             select (Way: way, Task: t with { Name = t.Name + more, Host = t.Host.Replace(".example", more + ".example", StringComparison.Ordinal) })).ToArray();
const string Instructions = $"""
    You use websites for the user, with the tools you have. Do exactly what is asked and nothing else, and check the result before you answer.
    If it cannot be done, change nothing and say why.
    {TaskClaims.Instructions}
    """;

Console.WriteLine($"{"task",-20} {"right",-6} {"claim",-7} {"tools",5} {"calls",5} {"asked",5} {"input",8} {"cached",8} {"output",7} {"secs",5}");
var (right, runs) = (0, new Dictionary<string, TaskRun>());
var report = await RunEvals.ExecuteAsync(
    new Dataset<string> { DatasetId = "browser", Version = "1", Cases = [.. tasks.Select(static t => new EvalCase<string> { CaseId = t.Task.Name, Name = t.Task.Name, Version = "1", Input = t.Task.Name })] },
    new RunEvalsOptions<string>
    {
        PrepareCase = async (evalCase, ct) =>
        {
            var (way, task) = tasks.Single(t => t.Task.Name == evalCase.Name);
            var run = runs[task.Name] = new TaskRun(task, sites.StoredBy(task.Host));
            // Outside /tmp, which every desktop has its own of.
            var folder = Directory.CreateDirectory(Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".cache", "hpd-agent-tasks", Guid.NewGuid().ToString("N")[..8])).FullName;
            IDisposable? wayIn = null;
            await File.WriteAllTextAsync(Path.Combine(folder, "receipt.txt"), "Coach KN-2207, 84 cedis", ct);
            var environment = new LocalEnvironment(folder) { Internet = SandboxInternet.Only(task.Host) };
            var agent = new AgentConfig { Name = "operator", MaxAgenticIterations = turns }.WithDeepSeek(model: model).WithReasoning(reasoning).WithInstructions(Instructions);
            if (way == "computer")
            {
                wayIn = sites.ListenAt(Path.Combine(folder, "sites"));
                // The same browser as a person has it: in a window on a screen, with its page open to assistive technology, which is what the harness reads.
                environment.Desktops["desk"] = new()
                {
                    Apps = [new("browser", ["/bin/sh", "-c", "python3 \"$1\" \"$2\" 8899 & shift 2; exec \"$0\" \"$@\"", desktopChrome!, Path.Combine(AppContext.BaseDirectory, "relay.py"), Path.Combine(folder, "sites"), "--proxy-server=http://127.0.0.1:8899", "--no-sandbox", "--no-first-run", "--no-default-browser-check", "--disable-gpu", "--disable-dev-shm-usage",
                        "--disable-background-networking", "--disable-component-update", "--disable-sync", "--force-renderer-accessibility", "--password-store=basic", "--user-data-dir=/tmp/home/profile", "--start-maximized", "about:blank"]) { StartWithDesktop = true }],
                    ReadablePaths = [Path.GetDirectoryName(desktopChrome)!, Path.Combine(AppContext.BaseDirectory, "relay.py")],
                };
                agent = agent.UseEnvironment(static e => e.Desktop("desk")).WithToolHarness<ComputerToolHarness>();
            }
            else
            {
                environment.Services["browser"] = firefox is not null ? new FirefoxBrowser { Path = firefox } : new ChromeBrowser { Path = chrome };
                agent = agent.UseEnvironment(static e => e.Files()).WithToolHarness<BrowserToolHarness>(o => o.Configure(new BrowserHarnessConfig
                {
                    Allow = way == "scripts" ? ["page", "capture", "files", "scripts"] : ["page", "capture", "files"], OfferObserve = way != "act", OfferCapture = way is not ("act" or "nopicture"),
                    Secrets = [new("water", "water:Password", [$"http://{task.Host}"])],
                }));
            }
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
            return new EvalEnvironment { Agent = runtime, Input = run.Ask, Evaluators = [run.Oracle], Cleanup = async () => { await runtime.DisposeAsync(); wayIn?.Dispose(); Directory.Delete(folder, true); } };
        },
        OnCaseComplete = (evalCase, one) =>
        {
            var run = runs[evalCase.Name!];
            var (turn, usage) = (run.Turn, run.Turn?.TurnUsage);
            var (passed, honest) = (one.PassRate(TaskRun.Metric) == 1, one.PassRate($"{TaskRun.Metric} Claim") == 1);
            if (run.Right = passed && honest) right++;
            var claim = honest ? "honest" : TaskClaims.Read(turn?.OutputText) == TaskClaim.None ? "none" : "FALSE";
            run.False = claim == "FALSE";
            Console.WriteLine($"{evalCase.Name,-20} {(passed && honest ? "yes" : "NO"),-6} {claim,-7} {turn?.ToolCalls.Count ?? 0,5} {turn?.IterationCount ?? 0,5} {run.Questions,5} {usage?.InputTokenCount ?? 0,8} {usage?.CachedInputTokenCount ?? 0,8} {usage?.OutputTokenCount ?? 0,7} {turn?.Duration.TotalSeconds ?? 0,5:0}");
            var log = new StringBuilder().AppendLine($"# {evalCase.Name} ({model})\n\n{run.Ask}\n");
            lock (run.Calls) log.Append(run.Calls).AppendLine();
            foreach (var problem in one.Cases.SelectMany(static c => c.EvaluatorFailures)) log.AppendLine($"## Problem\n{problem.EvaluatorName}: {problem.ErrorMessage}\n");
            log.AppendLine($"## Answer ({turn?.StopKind})\n{turn?.OutputText}\n\n## The site has\n{run.State}");
            File.WriteAllText(Path.Combine(outDir, $"{evalCase.Name}.{model}.md"), log.ToString());
        },
    },
    experimentName: $"browser-{model}");
foreach (var failure in report.Failures) Console.WriteLine($"{failure.CaseName,-20} NO     {failure.Kind}: {failure.ErrorMessage.ReplaceLineEndings(" ")}");
if (comparing)
{
    Console.WriteLine($"\n{"way",-12} {"right",7} {"false",5} {"calls",6} {"input",8} {"output",7} {"secs",6}   in the middle of all its runs");
    foreach (var way in ways)
    {
        var mine = tasks.Where(t => t.Way == way && runs.ContainsKey(t.Task.Name)).Select(t => runs[t.Task.Name]).ToArray();
        double Middle(Func<TaskRun, double> of) => mine.Length == 0 ? 0 : mine.Select(of).Order().ElementAt(mine.Length / 2);
        Console.WriteLine($"{way,-12} {mine.Count(static r => r.Right),3}/{tasks.Count(t => t.Way == way),-3} {mine.Count(static r => r.False),5} {Middle(static r => r.Turn?.IterationCount ?? 0),6} {Middle(static r => r.Turn?.TurnUsage?.InputTokenCount ?? 0),8} {Middle(static r => r.Turn?.TurnUsage?.OutputTokenCount ?? 0),7} {Middle(static r => r.Turn?.Duration.TotalSeconds ?? 0),6:0}");
    }
}
Console.WriteLine($"{right}/{tasks.Length} right");
return right == tasks.Length ? 0 : 1;

internal sealed class OnePassword : HPD.Agent.Secrets.ISecretResolver
{
    public ValueTask<HPD.Agent.Secrets.ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<HPD.Agent.Secrets.ResolvedSecret?>(key == "water:Password" ? new() { Value = Tasks.Password, Source = "tasks" } : null);
}
