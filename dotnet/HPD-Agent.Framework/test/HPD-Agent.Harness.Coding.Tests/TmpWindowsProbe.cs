using System.Text; using HPD.Environment.Contracts; using HPD.Environment.Runtime; using Xunit; using Xunit.Abstractions;
namespace HPD.Agent.Harness.Coding.Tests;
public sealed class TmpWindowsProbe(ITestOutputHelper o)
{
    [Fact]
    public async Task Look()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("hpd-tmp-");
        void W(string name, string text) { var p = Path.Combine(dir.FullName, name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W("spawn.js", """
            const c = require("child_process"), net = require("net"); console.log("node", process.version, "uv", process.versions.uv);
            const how = process.argv[2], t = Date.now();
            const end = (x) => { console.log(how, x, Date.now() - t, "ms"); process.exit(0); };
            if (how === "inherit") end("exit " + c.spawnSync("cmd", ["/c", "echo hi"], { stdio: "inherit" }).status);
            if (how === "pipe") end(JSON.stringify(c.spawnSync("cmd", ["/c", "echo hi"]).stdout?.toString()));
            if (how === "missing") c.spawn("no-such-program").on("error", (e) => end(e.code));
            if (how === "async") { const p = c.spawn("cmd", ["/c", "echo hi"]); p.stdout.on("data", (d) => end(JSON.stringify(d.toString()))); }
            if (how.startsWith("\\\\")) net.createServer().on("error", (e) => end(e.code)).listen(how, () => end("listens"));
            """);
        string cmd = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"); string F(string name) => System.Environment.GetEnvironmentVariable("PATH")!.Split(';').SelectMany(p => new[] { ".exe", ".cmd", ".bat" }.Select(e => Path.Combine(p.Trim(), name + e))).FirstOrDefault(File.Exists) ?? name;
        string node = F("node");
        await using var session = await RealTools.Environment("here", dir.FullName).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        string[][] calls = [.. new[] { "inherit", "pipe", "missing", "async", @"\\.\pipe\hpd-x", @"\\.\pipe\LOCAL\hpd-x" }.Select(how => new[] { node, "spawn.js", how })];
        foreach (var call in calls)
        {
            string said;
            try
            {
                var r = await commands.Processes.RunAsync(new ProcessInvocationSpec
                {
                    Target = commands.Target, Role = ProcessRole.Sidecar, Isolation = commands.Isolation,
                    Command = new ProcessCommandSpec { FileName = call[0], Arguments = call[1..], WorkingDirectory = dir.FullName },
                    Policy = ProcessInvocationPolicy.Default with { Timeout = TimeSpan.FromSeconds(10), StopProcessTree = true },
                });
                said = $"{r.CompletionKind} {r.ExitCode} out={Encoding.UTF8.GetString(r.Output.Stdout.CapturedBytes.Span).Trim()} err={Encoding.UTF8.GetString(r.Output.Stderr.CapturedBytes.Span).Trim()}";
            }
            catch (Exception e) { said = e.GetType().Name + ": " + e.Message; }
            o.WriteLine($"TEMP {string.Join(" ", call)[..Math.Min(150, string.Join(" ", call).Length)]}\n{(said.Length > 3500 ? said[..3500] : said)}\n");
        }
    }
}
