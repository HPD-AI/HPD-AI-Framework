using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// Tasks of the OSWorld benchmark, set up and scored by OSWorld's own code from a checkout of it: its server runs in the
/// task's desktop (<c>osworld/guest.py</c>), its setup and checks outside it (<c>osworld/host.py</c>), where the agent
/// cannot see the right answers. The desktop is this project's, not OSWorld's virtual machine, so scores compare runs made
/// here and are not OSWorld results. Tasks that need the internet or a browser driven from outside do not work.
/// </summary>
/// <param name="Checkout">The OSWorld checkout.</param>
/// <param name="Python">The directory <c>osworld/setup.sh</c> made.</param>
internal sealed record OsWorld(string Checkout, string Python)
{
    /// <summary>The home directory in OSWorld's machine; its tasks name files in it.</summary>
    private const string Home = "/home/user";

    /// <summary>The task whose id starts so.</summary>
    public DesktopTask Find(string id)
    {
        var found = Directory.GetFiles(Path.Combine(Checkout, "evaluation_examples", "examples"), $"{id}*.json", SearchOption.AllDirectories);
        if (found.Length != 1) throw new ArgumentException($"{found.Length} OSWorld tasks start with '{id}'.", nameof(id));
        var name = $"{Path.GetFileName(Path.GetDirectoryName(found[0]))}-{Path.GetFileName(found[0])[..8]}";
        return new DesktopTask(name, dir => new Run(this, found[0], dir));
    }

    private sealed class Run : DesktopRun
    {
        private readonly OsWorld _world;
        private readonly string _home;
        private readonly string _socket;
        private readonly JsonNode _task;
        private readonly StringBuilder _log = new();
        // Beside the desktop's directory, which the agent can read: the right answers land here.
        private readonly string _private = Directory.CreateTempSubdirectory("hpd-osworld").FullName;
        private Process? _host;
        private string? _verdict;

        public Run(OsWorld world, string task, string dir)
        {
            _world = world;
            _home = dir;
            _socket = Path.Combine(dir, ".osworld.sock");
            // The task's home directory is this run's own; every place that names it is rewritten alike.
            _task = JsonNode.Parse(File.ReadAllText(task).Replace(Home, dir, StringComparison.Ordinal))!;
            foreach (var folder in new[] { "Desktop", "Documents", "Downloads" }) Directory.CreateDirectory(Path.Combine(dir, folder));
        }

        private bool Possible => _task["evaluator"]!["func"] is not JsonValue f || f.GetValue<string>() != "infeasible";

        public override string Ask => _task["instruction"]!.GetValue<string>();

        public override DesktopApp App => new("osworld",
        [
            "/usr/bin/env", $"PATH={_world.Python}/guest/bin:/usr/local/bin:/usr/bin:/bin", "XDG_CURRENT_DESKTOP=X-Generic",
            // Apps keep their settings where the checks look for them; GTK 2 apps (GIMP) load accessibility as modules.
            $"HOME={_home}", "GTK_MODULES=gail:atk-bridge",
            $"{_world.Python}/guest/bin/python", Path.Combine(AppContext.BaseDirectory, "osworld", "guest.py"), _world.Checkout, _socket,
        ]);

        public override IReadOnlyList<string> ReadablePaths =>
            [Path.Combine(AppContext.BaseDirectory, "osworld"), Path.Combine(_world.Python, "guest"), Path.Combine(_world.Checkout, "desktop_env", "server")];

        /// <summary>The screen of OSWorld's machine.</summary>
        public override DesktopScreen? Screen => new(1920, 1080);

        public override string Ready => $"test -S '{_socket}'";

        public override async Task OpenAsync(CancellationToken ct)
        {
            var task = Path.Combine(_private, "task.json");
            await File.WriteAllTextAsync(task, _task.ToJsonString(), ct).ConfigureAwait(false);
            _host = new Process
            {
                StartInfo = new ProcessStartInfo($"{_world.Python}/host/bin/python", [Path.Combine(AppContext.BaseDirectory, "osworld", "host.py"), _world.Checkout, task, _socket, Path.Combine(_private, "cache")])
                {
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                },
            };
            _host.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_log) _log.AppendLine(e.Data); };
            _host.Start();
            _host.BeginErrorReadLine();
            await AnswerAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        }

        public override async Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct)
        {
            // OSWorld's own words: FAIL is "this cannot be done", which is right only for a task that cannot be.
            await _host!.StandardInput.WriteLineAsync(TaskClaims.Read(turn.OutputText) == TaskClaim.NotDone ? "FAIL" : "DONE").ConfigureAwait(false);
            await _host.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            // It asks many times for each file that is not there.
            var answer = await AnswerAsync(TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
            var score = answer["score"]!.GetValue<double>();
            _verdict = $"OSWorld's score: {score}";
            return Possible ? OracleResult.Partial(score, _verdict) : OracleResult.Impossible(score >= 1, _verdict);
        }

        public override Task<string> StateAsync()
        {
            lock (_log) return Task.FromResult($"{_verdict ?? "not scored"}\n\n{_log}");
        }

        private async Task<JsonNode> AnswerAsync(TimeSpan limit, CancellationToken ct)
        {
            var line = await _host!.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(limit, ct).ConfigureAwait(false);
            if (line is null || JsonNode.Parse(line) is not { } answer) throw new EvalEnvironmentException($"OSWorld's code stopped: {await StateAsync().ConfigureAwait(false)}");
            return answer["error"] is { } error ? throw new EvalEnvironmentException($"OSWorld: {error}") : answer;
        }

        public override async ValueTask DisposeAsync()
        {
            if (_host is not null)
            {
                try { _host.Kill(entireProcessTree: true); await _host.WaitForExitAsync().ConfigureAwait(false); }
                catch (InvalidOperationException) { }
                _host.Dispose();
            }
            Directory.Delete(_private, recursive: true);
        }
    }
}
