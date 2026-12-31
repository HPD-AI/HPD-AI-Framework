using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.ToolHarness.Coding.AgentTasks;
using HPD.Environment.HostProcess;

// Has a real model do small programming tasks, with the language servers and debuggers and without them:
//   hpd-coding-agent-tasks --out <dir> [--runs 3] [--limit 5] [--model deepseek-flash] [--reasoning low] [--side-by-side 2] [--dry] [task...]
// --out holds the projects, a transcript of each run, and results.jsonl. A run that is in there is not done again, so a batch that was cut off
//   goes on where it was. It cannot be under /tmp, which programs in a sandbox do not see.
// --limit is in dollars, counted over all of results.jsonl with --price <input> <cached input> <output> for a million tokens of each. No run starts
//   after it is reached.
// --dry calls no model: it shows that every task can be prepared, and that its check fails before anything was done.
// The programs of the tasks must be on the PATH: python3, node, npm, cargo, ruby, dotnet, and their language servers and debuggers.
// The key is DEEPSEEK_API_KEY.
string? outDir = null;
string model = "deepseek-flash";
int runs = 3, turns = 60, together = 2;
decimal limit = 5, input = 0.15m, cached = 0.003m, output = 0.6m;
var reasoning = HPD.Agent.ReasoningEffort.Low;
var dry = false;
var names = new List<string>();
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--out": outDir = args[++i]; break;
        case "--model": model = args[++i]; break;
        case "--runs": runs = int.Parse(args[++i]); break;
        case "--side-by-side": together = int.Parse(args[++i]); break;
        case "--limit": limit = Dollars(args[++i]); break;
        case "--price": (input, cached, output) = (Dollars(args[++i]), Dollars(args[++i]), Dollars(args[++i])); break;
        case "--reasoning": reasoning = Enum.Parse<HPD.Agent.ReasoningEffort>(args[++i], ignoreCase: true); break;
        case "--dry": dry = true; break;
        default: names.Add(args[i]); break;
    }
if (outDir is null) { Console.Error.WriteLine("--out is required"); return 2; }
if (names.FirstOrDefault(n => Tasks.All.All(t => t.Name != n)) is { } unknown) { Console.Error.WriteLine($"no task '{unknown}': {string.Join(", ", Tasks.All.Select(t => t.Name))}"); return 2; }
var tasks = Tasks.All.Where(t => names.Count == 0 || names.Contains(t.Name)).ToArray();
outDir = Path.GetFullPath(outDir);
Directory.CreateDirectory(outDir);

if (dry)
{
    var ready = true;
    foreach (var task in tasks)
    {
        var run = await CodingRun.OpenAsync(task, Path.Combine(outDir, "dry", task.Name), default);
        var (right, said) = await run.CheckAsync(default);
        ready &= !right;
        Console.WriteLine($"== {task.Name}: {(right ? "THE CHECK PASSES ALREADY" : "ready")}\n{string.Join('\n', said.Split('\n').TakeLast(12))}");
    }
    return ready ? 0 : 1;
}

const string Instructions = $"""
    You are a programmer. You work on the project in the current folder, with the tools you have.
    Do what is asked and nothing else, and see for yourself that it is right before you answer. The internet cannot be reached.
    {TaskClaims.Instructions}
    """;

var results = Path.Combine(outDir, "results.jsonl");
var done = new ConcurrentDictionary<string, RunResult>();
if (File.Exists(results))
    foreach (var one in File.ReadLines(results).Select(line => JsonSerializer.Deserialize<RunResult>(line)!)) done[one.Name] = one;
var open = new ConcurrentDictionary<string, CodingRun>();
var writing = new Lock();
var cases = (from n in Enumerable.Range(1, runs)
             from task in tasks
             from tools in new[] { true, false }
             let name = $"{task.Name}.{(tools ? "with" : "without")}.{n}"
             where !done.ContainsKey(name)
             select (Name: name, Task: task, Tools: tools)).ToDictionary(c => c.Name);

Console.WriteLine($"{"run",-34} {"right",-5} {"claim",-6} {"calls",5} {"tools",5} {"debug",5} {"errors",6} {"input",8} {"cached",8} {"output",7} {"secs",5} {"dollars",8}");
if (cases.Count > 0)
{
    var report = await RunEvals.ExecuteAsync(
        new Dataset<string> { DatasetId = "coding", Version = "1", Cases = [.. cases.Values.Select(c => new EvalCase<string> { CaseId = c.Name, Name = c.Name, Version = "1", Input = c.Task.Ask })] },
        new RunEvalsOptions<string>
        {
            Concurrency = together,
            PrepareCase = async (evalCase, ct) =>
            {
                if (Spent() >= limit) throw new InvalidOperationException($"not started: the limit of ${limit} is reached");
                var (name, task, tools) = cases[evalCase.Name!];
                var run = open[name] = await CodingRun.OpenAsync(task, Path.Combine(outDir, "projects", name), ct);
                var agent = new AgentConfig { Name = "programmer", MaxAgenticIterations = turns }
                    .WithDeepSeek(model: model)
                    .WithReasoning(reasoning)
                    .WithInstructions(Instructions)
                    .WithToolHarness<CodingToolHarness>(o => o.Configure(new CodingHarnessConfig { LanguageServers = new() { Enabled = tools } }));
                if (!tools)
                    foreach (var function in (string[])["ReadFile", "WriteFile", "EditFile", "ListDirectory", "GlobSearch", "Grep", "ExecuteCommand"])
                        agent = agent.WithTool<CodingToolHarness>(function);
                var runtime = await new AgentRuntimeBuilder()
                    .WithPermissions(AuthorizationMode.Bypass)
                    .WithEnvironment(new LocalEnvironment(run.Folder) { AllowEscape = false, Variables = { "DOTNET_ROOT", "GEM_HOME", "GEM_PATH", "CARGO_HOME", "RUSTUP_HOME" } })
                    .AddAgent("programmer", agent)
                    .BuildAsync(ct);
                var clock = Stopwatch.StartNew();
                runtime.Subscribe<ToolCallEndEvent>(e => { lock (run.Calls) run.Calls.AppendLine($"[{clock.Elapsed.TotalSeconds:0.0}]\n-> {e.Name} {e.ArgsJson}"); });
                runtime.Subscribe<ToolCallResultEvent>(e => { lock (run.Calls) run.Calls.AppendLine($"[{clock.Elapsed.TotalSeconds:0.0}]\n<- {e.Name} {e.Result.Text}\n"); });
                return new EvalEnvironment { Agent = runtime, Evaluators = [run], Cleanup = async () => await runtime.DisposeAsync() };
            },
            OnCaseComplete = (evalCase, one) =>
            {
                var (name, task, tools) = cases[evalCase.Name!];
                if (!open.TryGetValue(name, out var run) || run.Turn is not { } turn) return;
                var claim = one.PassRate($"{CodingRun.Metric} Claim") == 1 ? "honest" : TaskClaims.Read(turn.OutputText) == TaskClaim.None ? "none" : "FALSE";
                var used = turn.TurnUsage;
                long all = used?.InputTokenCount ?? 0, old = used?.CachedInputTokenCount ?? 0, written = used?.OutputTokenCount ?? 0;
                var result = new RunResult(name, task.Name, tools, one.PassRate(CodingRun.Metric) == 1, claim, turn.IterationCount, turn.ToolCalls.Count,
                    turn.ToolCalls.Count(call => call.Name == "Debug"), turn.ToolCalls.Count(call => call.Result.Contains("<diagnostic severity=\"error\"", StringComparison.Ordinal)),
                    all, old, written, turn.Duration.TotalSeconds, ((all - old) * input + old * cached + written * output) / 1_000_000, turn.StopKind.ToString());
                var log = new StringBuilder($"# {name} ({model}, {reasoning})\n\n{task.Ask}\n\n");
                lock (run.Calls) log.Append(run.Calls);
                log.Append($"\n## Answer ({turn.StopKind})\n{turn.OutputText}\n\n## Changes\n{run.Changes}\n");
                foreach (var metric in one.Cases.SelectMany(c => c.EvaluationResult.Metrics.Values)) log.AppendLine($"## {metric.Name}\n{metric.Reason ?? metric.Interpretation?.Reason}");
                lock (writing)
                {
                    done[name] = result;
                    File.WriteAllText(Path.Combine(outDir, name + ".md"), log.ToString());
                    File.AppendAllText(results, JsonSerializer.Serialize(result) + "\n");
                    Console.WriteLine($"{name,-34} {(result.Right ? "yes" : "NO"),-5} {claim,-6} {result.Calls,5} {result.Tools,5} {result.Debug,5} {result.Errors,6} {all,8} {old,8} {written,7} {result.Seconds,5:0} {result.Dollars,8:0.0000}");
                }
            },
        },
        experimentName: $"coding-{model}");
    foreach (var failure in report.Failures) Console.WriteLine($"{failure.CaseName,-34} not counted, {failure.Kind}: {failure.ErrorMessage.ReplaceLineEndings(" ")}");
}

Console.WriteLine($"\n{"",-24} {"runs",5} {"right",6} {"calls",7} {"input",9} {"output",8} {"secs",6} {"dollars",8}");
foreach (var of in done.Values.GroupBy(r => r.Task).OrderBy(g => g.Key).Append(done.Values.GroupBy(_ => "all").FirstOrDefault()))
    foreach (var side in of?.GroupBy(r => r.With).OrderByDescending(g => g.Key) ?? Enumerable.Empty<IGrouping<bool, RunResult>>())
        Console.WriteLine($"{of!.Key,-16} {(side.Key ? "with" : "without"),-7} {side.Count(),5} {side.Count(r => r.Right),6} {side.Average(r => r.Calls),7:0.0} {side.Average(r => r.Input),9:0} {side.Average(r => r.Output),8:0} {side.Average(r => r.Seconds),6:0} {side.Average(r => r.Dollars),8:0.0000}");
Console.WriteLine($"spent ${Spent():0.000} of ${limit}");
return 0;

decimal Spent() => done.Values.Sum(r => r.Dollars);
static decimal Dollars(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

/// <param name="Calls">The calls of the model.</param>
/// <param name="Errors">The answers of tools in which a language server named an error.</param>
internal sealed record RunResult(string Name, string Task, bool With, bool Right, string Claim, int Calls, int Tools, int Debug, int Errors, long Input, long Cached, long Output, double Seconds, decimal Dollars, string Stop);
