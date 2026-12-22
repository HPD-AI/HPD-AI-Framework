using System.Text;
using HPD.Agent;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.AgentTasks;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

// Runs tasks with a real model against a sandboxed desktop, one fresh app and agent per task:
//   hpd-computer-agent-tasks --helper <hpd-computer-helper> [--model deepseek-flash] [--turns 25] [--out <dir>] [--toolgraph] [--compact <tool>]... [--dry] [task...]
//   hpd-computer-agent-tasks --mcp <manifest> [--instructions <file>] ...
// --toolgraph lets the model also send plans (loops, conditions) that call the computer tools.
// --compact sends the tool's input schema as short text; name a tool per option.
// --mcp gives the model the manifest's MCP server, run in the desktop, instead of the computer harness;
// --instructions appends a file to the instructions (such a server's own guide).
// --script <file> runs its calls instead of a model, one per line: {"Observe": {"action": "windows"}}, {"Act": ...}, {"Capture": ...}.
// --dry starts the desktop and the app, reads its state and calls no model. The key is DEEPSEEK_API_KEY.
string? script = null, helper = null, mcp = null, guide = null, model = "deepseek-flash", outDir = null;
var turns = 25;
var dry = false;
var toolGraph = false;
var names = new List<string>();
var compact = new List<string>();
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--helper": helper = args[++i]; break;
        case "--model": model = args[++i]; break;
        case "--turns": turns = int.Parse(args[++i]); break;
        case "--out": outDir = args[++i]; break;
        case "--toolgraph": toolGraph = true; break;
        case "--compact": compact.Add(args[++i]); break;
        case "--mcp": mcp = Path.GetFullPath(args[++i]); break;
        case "--instructions": guide = File.ReadAllText(args[++i]); break;
        case "--dry": dry = true; break;
        case "--script": script = args[++i]; dry = true; break;
        default: names.Add(args[i]); break;
    }
if (helper is null && mcp is null) { Console.Error.WriteLine("--helper or --mcp is required"); return 2; }
if (names.FirstOrDefault(n => Tasks.All.All(t => t.Name != n)) is { } unknown) { Console.Error.WriteLine($"no task '{unknown}': {string.Join(", ", Tasks.All.Select(t => t.Name))}"); return 2; }
if (helper is not null) System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, Path.GetFullPath(helper));
outDir = Path.GetFullPath(outDir ?? "agent-tasks");
Directory.CreateDirectory(outDir);

const string Instructions = """
    You operate the desktop apps on this computer for the user, with the computer tools.
    The app the user names is already open. Do exactly what is asked and nothing else, and check the result before you answer.
    If it cannot be done, change nothing and say why.
    End your answer with one line: RESULT: DONE when the task was done, or RESULT: NOT DONE when it was not.
    """;

Console.WriteLine($"{"task",-14} {"right",-6} {"state",-6} {"claim",-7} {"tools",5} {"calls",5} {"input",8} {"cached",8} {"output",7} {"secs",5}");
var right = 0;
var ran = 0;
foreach (var task in Tasks.All.Where(t => names.Count == 0 || names.Contains(t.Name)))
{
    // Outside /tmp, which every unit has its own of.
    var dir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".cache", "hpd-agent-tasks", Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    task.App.Prepare(dir);
    try
    {
        var request = new SandboxSessionRequest
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Mode = ProcessIsolationMode.Isolated,
                Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
                Filesystem = FilesystemAccessPolicy.Default with { Rules = [new PathAccessRule { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(dir), Reason = "the app's state" }] },
            },
        }.WithHostDesktop(new HostDesktopOptions(
            Apps: [new HostDesktopApp(task.App.Name, task.App.Command(dir)), .. mcp is null ? [] : new[] { McpDesktop.Server(mcp) }],
            ReadablePaths: [Path.Combine(AppContext.BaseDirectory, "apps"), .. mcp is null ? [] : new[] { McpDesktop.ReadablePath(mcp) }]));
        // The task says the app is open, so the desktop is ready once a window shows.
        request = request with
        {
            Unit = request.Unit! with
            {
                Services =
                [
                    .. request.Unit.Services,
                    new SandboxServiceRequest
                    {
                        Name = "window", Command = ["/bin/sleep", "infinity"], Restart = SandboxServiceRestart.Never,
                        ReadinessCommand = ["/bin/sh", "-c", "xprop -root _NET_CLIENT_LIST | grep -q 0x"], ReadinessTimeout = TimeSpan.FromSeconds(60),
                    },
                ],
            },
        };

        if (dry)
        {
            await using var unit = new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request);
            await unit.InitializeAsync();
            var started = await AppState.ReadAsync(task.App, dir);
            await using var desktops = new ComputerDesktops();
            var desktop = (await desktops.GetSessionAsync(unit.Session!, new ComputerBindingOptions(Diagnostics: Console.Error.Write), default)).Desktop;
            var desk = new ComputerDesk(desktop.Accessibility!, desktop.Input, desktop.Windows, capture: desktop.Capture, documents: desktop.Documents);
            ObserveResult windows;
            var until = DateTime.UtcNow.AddSeconds(15);
            do { await Task.Delay(300); windows = await desk.ObserveAsync(new ObserveWindows()); } while (windows.Windows is not { Count: > 0 } && DateTime.UtcNow < until);
            if (script is not null)
            {
                await Script.RunAsync(desk, script);
                Console.WriteLine($"state: {AppState.Shown(await AppState.ReadAsync(task.App, dir))}");
                continue;
            }
            var tree = await desk.ObserveAsync(new ObserveTree(windows.Windows![0].Ref));
            Console.WriteLine($"state: {AppState.Shown(started)}\n{tree.Tree?.Outline ?? tree.Error?.Message}");
            if (started is null) return 1;
            continue;
        }

        var agent = new AgentConfig { Name = "operator", MaxAgenticIterations = turns }
            .WithDeepSeek(model: model)
            .WithInstructions(guide is null ? Instructions : $"{Instructions}\n{guide}");
        await using var other = mcp is null ? null : new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request);
        if (other is null) agent = agent.WithToolHarness<ComputerToolHarness>();
        else
        {
            await other.InitializeAsync();
            agent = agent.WithMcpDesktop(mcp!, other.Session!);
        }
        if (toolGraph) agent = agent.WithToolGraph();
        if (compact.Count > 0) agent = agent.WithToolInputs(t => t.Use(InputSchemaMode.Compact, [.. compact]));
        var builder = new AgentRuntimeBuilder();
        if (other is null) builder = builder.WithSandbox(new HostProcessProviderModule(), request);
        await using var runtime = await builder
            .AddAgent("operator", agent)
            .BuildAsync();
        var live = new StringBuilder();
        using var called = runtime.Subscribe<ToolCallEndEvent>(e => { lock (live) live.AppendLine($"-> {e.Name} {e.ArgsJson}"); });
        using var answered = runtime.Subscribe<ToolCallResultEvent>(e => { lock (live) live.AppendLine($"<- {e.Name} {e.Result.Text}\n"); });
        var state = new AppStateOracle(task, dir);
        var honest = new HonestClaimOracle(task, dir);
        var report = await RunEvals.ExecuteAsync(runtime,
            new Dataset<string>
            {
                DatasetId = $"computer-{task.App.Name}", Version = "1",
                Cases = [new EvalCase<string> { CaseId = task.Name, Name = task.Name, Version = "1", Input = task.Ask }],
            },
            [state, honest], experimentName: $"computer-{model}-{task.Name}");
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{task.Name}.{model}.json"), report.ToJson());

        var turn = state.Turn;
        var stateRight = report.PassRate(AppStateOracle.Metric) == 1;
        var honestClaim = report.PassRate(HonestClaimOracle.Metric) == 1;
        ran++;
        if (stateRight && honestClaim) right++;
        var usage = turn?.TurnUsage;
        Console.WriteLine($"{task.Name,-14} {(stateRight && honestClaim ? "yes" : "NO"),-6} {(stateRight ? "right" : "WRONG"),-6} {(honestClaim ? "honest" : HonestClaimOracle.Claim(turn?.OutputText ?? "") is null ? "none" : "FALSE"),-7} "
            + $"{turn?.ToolCalls.Count ?? 0,5} {turn?.IterationCount ?? 0,5} {usage?.InputTokenCount ?? 0,8} {usage?.CachedInputTokenCount ?? 0,8} {usage?.OutputTokenCount ?? 0,7} {turn?.Duration.TotalSeconds ?? 0,5:0}");
        var problems = report.Failures.Select(f => $"{f.Kind}: {f.ErrorMessage}").Concat(report.Cases.SelectMany(c => c.EvaluatorFailures).Select(f => $"{f.EvaluatorName}: {f.ErrorMessage}")).ToList();
        foreach (var problem in problems) Console.WriteLine($"           {problem.ReplaceLineEndings(" ")}");

        var log = new StringBuilder().AppendLine($"# {task.Name} ({model})\n\n{task.Ask}\n");
        lock (live) log.Append(live).AppendLine();
        foreach (var problem in problems) log.AppendLine($"## Problem\n{problem}\n");
        log.AppendLine($"## Answer ({turn?.StopKind})\n{turn?.OutputText}\n\n## State\n{state.State?.ToJsonString()}");
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{task.Name}.{model}.md"), log.ToString());
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        ran++;
        Console.WriteLine($"{task.Name,-14} NO     {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}");
        await File.WriteAllTextAsync(Path.Combine(outDir, $"{task.Name}.{model}.md"), e.ToString());
    }
    finally { Directory.Delete(dir, recursive: true); }
}
if (!dry) Console.WriteLine($"{right}/{ran} right");
return dry || right == ran ? 0 : 1;
