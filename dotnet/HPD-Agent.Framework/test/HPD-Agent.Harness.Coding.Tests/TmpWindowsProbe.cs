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
        W("main.py", "def double(value: int) -> int:\n    return value * 2\n\nprint(double(\"x\"))\n"); W("pyproject.toml", "[project]\nname = \"example\"\nversion = \"1\"\n");
        W("main.ts", "const value: number = \"x\";\nconsole.log(value);\n"); W("tsconfig.json", "{}"); W("run.sh", "#!/bin/bash\nif [ 1 = 1 ]; then\necho x\n"); W("README.md", "# A\n\n[b](#nothing)\n"); W(".marksman.toml", "");
        W("lsp.py", """
            import subprocess,json,sys,threading,time,os,pathlib
            file,lang,cmd=pathlib.Path(sys.argv[1]),sys.argv[2],sys.argv[3:]
            p=subprocess.Popen(cmd,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,cwd=str(file.parent)); t=time.time()
            def send(m):
                b=json.dumps({"jsonrpc":"2.0",**m}).encode(); p.stdin.write(b"Content-Length: %d\r\n\r\n"%len(b)+b); p.stdin.flush()
            uri="file:///"+str(file).replace("\\","/"); root="file:///"+str(file.parent).replace("\\","/")
            def read():
                while True:
                    n=0
                    while (l:=p.stdout.readline().strip()):
                        if l.lower().startswith(b'content-length'): n=int(l.split(b':')[1])
                    if not n: print("closed"); return
                    m=json.loads(p.stdout.read(n))
                    print(f"{time.time()-t:.1f}", m.get("method") or "answer", json.dumps(m.get("params") or m.get("error") or m.get("result"))[:230]); sys.stdout.flush()
                    if 'method' in m and 'id' in m: send({"id":m['id'],"result":[{}]*len(m['params']['items']) if m['method']=='workspace/configuration' else None})
                    elif m.get('id')==1:
                        send({"method":"initialized","params":{}}); send({"method":"textDocument/didOpen","params":{"textDocument":{"uri":uri,"languageId":lang,"version":1,"text":file.read_text()}}})
            def errors():
                for l in p.stderr: print("ERR", l.decode(errors="replace").rstrip()[:300]); sys.stdout.flush()
            threading.Thread(target=read,daemon=True).start(); threading.Thread(target=errors,daemon=True).start()
            send({"id":1,"method":"initialize","params":{"processId":None,"rootUri":root,"workspaceFolders":[{"uri":root,"name":"x"}],"capabilities":{"window":{"workDoneProgress":True},"workspace":{"configuration":True,"workspaceFolders":True},"textDocument":{"publishDiagnostics":{},"diagnostic":{}}}}})
            time.sleep(14); print("still runs" if p.poll() is None else f"exit {p.poll()}"); sys.stdout.flush(); os._exit(0)
            """.Replace("\r", ""));
        string cmd = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"); string F(string name) => System.Environment.GetEnvironmentVariable("PATH")!.Split(';').SelectMany(p => new[] { ".exe", ".cmd", ".bat" }.Select(e => Path.Combine(p.Trim(), name + e))).FirstOrDefault(File.Exists) ?? name;
        string python = F("python3"), logs = dir.FullName;
        string[] L(string file, string language, params string[] server) => [python, "lsp.py", Path.Combine(dir.FullName, file), language, cmd, "/d", "/c", "call", F(server[0]), .. server[1..]];
        await using var session = await RealTools.Environment("here", dir.FullName).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        string[][] calls = [L("main.py", "python", "pyright-langserver", "--stdio"), L("run.sh", "shellscript", "bash-language-server", "start"), L("main.ts", "typescript", "typescript-language-server", "--stdio"), L("README.md", "markdown", "marksman", "server")];
        foreach (var call in calls)
        {
            var start = new System.Diagnostics.ProcessStartInfo(call[0], call[1..]) { RedirectStandardOutput = true, WorkingDirectory = dir.FullName };
            using var outside = System.Diagnostics.Process.Start(start)!; o.WriteLine($"TEMP OUTSIDE {call[8]}\n" + await outside.StandardOutput.ReadToEndAsync());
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
