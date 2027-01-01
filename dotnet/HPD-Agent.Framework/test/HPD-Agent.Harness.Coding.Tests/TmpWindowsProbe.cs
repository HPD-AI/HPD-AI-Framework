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
        W("app/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"); W("app/Program.cs", "var value = 42;\nSystem.Console.WriteLine(value);\n");
        W("main.py", "def run():\n    value = 42\n    print(value)\n\nrun()\n");
        W("loop.py", "import socket,sys\na=socket.socket(); a.bind(('127.0.0.1',0)); a.listen(); print('listens', a.getsockname()); sys.stdout.flush()\nb=socket.socket(); b.settimeout(5)\ntry: b.connect(a.getsockname()); print('connected')\nexcept Exception as e: print(repr(e))\n");
        W("dap.py", """
            import json, subprocess, sys, threading, time, queue, os, glob
            name, source, line, launch, command = sys.argv[1], sys.argv[2], int(sys.argv[3]), json.loads(sys.argv[4]), sys.argv[5:]
            p = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE); said = queue.Queue(); n = 0; t0 = time.time()
            def read():
                while True:
                    size = 0
                    while (l := p.stdout.readline().strip()):
                        if l.lower().startswith(b'content-length'): size = int(l.split(b':')[1])
                    if not size: return said.put(None)
                    said.put(json.loads(p.stdout.read(size)))
            threading.Thread(target=read, daemon=True).start()
            def ask(what, **arguments):
                global n; n += 1; b = json.dumps({"seq": n, "type": "request", "command": what, "arguments": arguments}).encode()
                p.stdin.write(b"Content-Length: %d\r\n\r\n" % len(b) + b); p.stdin.flush()
            ask("initialize", adapterID=name, clientID="t", linesStartAt1=True, columnsStartAt1=True, pathFormat="path")
            while time.time() - t0 < 17:
                try: m = said.get(timeout=1)
                except queue.Empty: continue
                if m is None: print("ended", p.wait(), p.stderr.read().decode()[-900:]); break
                if m.get("event") in ("module", "output"): continue
                print(f"{time.time()-t0:.1f}", json.dumps(m)[:260]); sys.stdout.flush()
                if m["type"] == "response" and m["command"] == "initialize": ask("launch", **launch)
                elif m.get("event") == "initialized": ask("setBreakpoints", source={"path": source}, breakpoints=[{"line": line}]); ask("configurationDone")
                elif m.get("event") == "stopped": print("STOPPED"); ask("threads") if sys.argv[1] == "x" else ask("continue", threadId=m["body"]["threadId"])
                elif m.get("event") == "terminated": ask("disconnect", terminateDebuggee=True)
            p.kill()
            for f in glob.glob(os.environ.get("DEBUGPY_LOG_DIR", "nothing") + "/*.log"):
                print("==", os.path.basename(f)); print("\n".join(l for l in open(f).read().splitlines() if l[:1] in "EW" or "rror" in l)[-900:])
            """.Replace("\r", ""));
        string cmd = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"); string F(string name) => System.Environment.GetEnvironmentVariable("PATH")!.Split(';').SelectMany(p => new[] { ".exe", ".cmd", ".bat" }.Select(e => Path.Combine(p.Trim(), name + e))).FirstOrDefault(File.Exists) ?? name;
        string python = F("python3"), main = Path.Combine(dir.FullName, "main.py"), j = JSON(main);
        string JSON(string program) => $"{{\"program\":\"{program.Replace("\\", "\\\\")}\",\"cwd\":\"{dir.FullName.Replace("\\", "\\\\")}\",\"console\":\"internalConsole\"}}";
        string c = Path.Combine(dir.FullName, "main.c"), exe = Path.Combine(dir.FullName, "main.exe"); File.WriteAllText(c, "#include <stdio.h>\n\nint main(void)\n{\n    int value = 42;\n    printf(\"%d\\n\", value);\n    return 0;\n}\n");
        using (var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(F("clang"), ["-g", "-O0", c, "-o", exe]) { RedirectStandardError = true })!) { o.WriteLine("clang: " + (await make.StandardError.ReadToEndAsync())); await make.WaitForExitAsync(); }
        string logs = Path.Combine(dir.FullName, "logs"); Directory.CreateDirectory(logs);
        await using var session = await RealTools.Environment("here", dir.FullName).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        string[][] calls = [[python, "dap.py", "codelldb", c, "6", JSON(exe), F("codelldb")], [python, "dap.py", "codelldb", c, "6", JSON(exe).Replace("}", ",\"terminal\":\"console\"}"), F("codelldb")]];
        foreach (var call in calls)
        {
            var start = new System.Diagnostics.ProcessStartInfo(call[0], call[1..]) { RedirectStandardOutput = true, WorkingDirectory = dir.FullName };
            using var outside = System.Diagnostics.Process.Start(start)!; o.WriteLine("TEMP OUTSIDE\n" + await outside.StandardOutput.ReadToEndAsync());
        }
        foreach (var call in calls)
        {
            string said;
            try
            {
                var r = await commands.Processes.RunAsync(new ProcessInvocationSpec
                {
                    Target = commands.Target, Role = ProcessRole.Sidecar, Isolation = commands.Isolation,
                    Command = new ProcessCommandSpec { FileName = call[0], Arguments = call[1..], WorkingDirectory = dir.FullName, Environment = new Dictionary<string, string?> { ["DEBUGPY_LOG_DIR"] = logs } },
                    Policy = ProcessInvocationPolicy.Default with { Timeout = TimeSpan.FromSeconds(30), StopProcessTree = true },
                });
                said = $"{r.CompletionKind} {r.ExitCode} out={Encoding.UTF8.GetString(r.Output.Stdout.CapturedBytes.Span).Trim()} err={Encoding.UTF8.GetString(r.Output.Stderr.CapturedBytes.Span).Trim()}";
            }
            catch (Exception e) { said = e.GetType().Name + ": " + e.Message; }
            o.WriteLine($"TEMP {string.Join(" ", call)[..Math.Min(150, string.Join(" ", call).Length)]}\n{(said.Length > 3500 ? said[..3500] : said)}\n");
        }
    }
}
