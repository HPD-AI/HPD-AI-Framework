// Temporary: what works in the sandbox of Windows, and under an account of its own.
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Sandboxing.Platforms.Windows;

const string Tools = @"C:\Program Files\probe";
switch (args[0])
{
    case "fence":
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        WindowsNetworkFence.Install(args[1], a, b, c, int.Parse(args[2]));
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync("github.com", 443).WaitAsync(TimeSpan.FromSeconds(8));
            Console.WriteLine($"RESULT fence {args[1]}: this machine still reaches the internet");
            return 0;
        }
        catch (Exception e)
        {
            WindowsNetworkFence.Remove(a, b, c);
            Console.WriteLine($"RESULT fence {args[1]}: BLOCKED THE WHOLE MACHINE, removed again: {e.Message}");
            return 1;
        }
    }

    case "container":
    {
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only("registry.npmjs.org", "github.com", "pypi.org", "files.pythonhosted.org") };
        var names = Directory.GetFiles(Tools, "*.cmd").Select(f => Path.GetFileNameWithoutExtension(f)!).Order().ToArray();
        foreach (var name in names) environment.Services[name] = new Tool { Sandbox = new() { Folders = [], Programs = [] }, Command = ["cmd.exe", "/d", "/c", $@"{Tools}\run.bat", name] };
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
        var services = (await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = [.. names] })).Services;
        foreach (var pair in names.Chunk(3))
            await Task.WhenAll(pair.Select(async name =>
            {
                var text = new System.Text.StringBuilder(); var clock = Stopwatch.StartNew(); var end = "";
                try
                {
                    var sandbox = (IServiceSandbox)await services.Single(s => s.Name == name).OpenAsync();
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    using var reader = new StreamReader(sandbox.OpenPipe("app"));
                    var buffer = new char[4096];
                    for (int n; (n = await reader.ReadAsync(buffer, limit.Token).AsTask().WaitAsync(limit.Token)) > 0;) text.Append(buffer, 0, n);
                }
                catch (OperationCanceledException) { end = " HANGS"; }
                catch (Exception e) { end = " " + e.GetType().Name + ": " + e.Message; }
                Report("container", name, text.ToString(), end, clock);
            }));
        return 0;
    }

    case "as": // account password folder token program arguments...: from outside, as the account
    {
        var start = new ProcessStartInfo(System.Environment.ProcessPath!) { UserName = args[1], UseShellExecute = false, WorkingDirectory = args[3], LoadUserProfile = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        var password = new SecureString(); foreach (var c in args[2]) password.AppendChar(c); start.Password = password;
        foreach (var a in args[3..].Prepend("inside")) start.ArgumentList.Add(a);
        Process? child = null;
        for (var i = 0; child is null; i++)
            try { child = Process.Start(start); } catch (Exception e) when (i < 5) { Console.WriteLine("start: " + e.Message); await Task.Delay(700); }
        child.StandardInput.Close();
        await Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput()), child.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError()));
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    case "inside": // folder token program arguments...: already the account
    {
        string folder = args[1], program = args[3];
        var command = $"\"{program}\" " + string.Join(' ', args[4..].Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var values = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "TEMP", "TMP", "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" }) values[name] = folder;
        foreach (var below in new[] { "Local", "LocalLow", "Roaming" }) Directory.CreateDirectory(Path.Combine(folder, "AppData", below));
        values["LOCALAPPDATA"] = Path.Combine(folder, "AppData", "Local"); values["APPDATA"] = Path.Combine(folder, "AppData", "Roaming");
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY" }) values[name] = "http://127.0.0.1:18080";
        if (args[2] == "plain")
        {
            var start = new ProcessStartInfo(program, command[(program.Length + 3)..]) { UseShellExecute = false, WorkingDirectory = folder };
            foreach (var (k, v) in values) start.Environment[k] = v;
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync();
            return child.ExitCode;
        }

        using var identity = WindowsIdentity.GetCurrent();
        using var account = new WindowsLaunchSecurity.SecurityIdentifierHandle(identity.User!.Value);
        WindowsLaunchSecurity.s_medium = args[2] == "medium";
        using var token = WindowsLaunchSecurity.CreateWriteRestrictedToken(account);
        using var boxed = WindowsRestrictedProcess.Start(token, program, command, folder, values);
        boxed.StandardInput.Close();
        await Task.WhenAll(boxed.StandardOutput.CopyToAsync(Console.OpenStandardOutput()), boxed.StandardError!.CopyToAsync(Console.OpenStandardError()), boxed.WaitForExitAsync(default));
        return (int)(boxed.ReadExitCode() ?? -1);
    }

    default: return 2;
}

static void Report(string where, string name, string text, string end, Stopwatch clock)
{
    var good = text.Contains("PROBE-OK");
    var said = text.Replace("PROBE-OK", "").ReplaceLineEndings(" | ").Trim(' ', '|');
    Console.WriteLine($"RESULT {where} {name}: {(good ? "works" : "FAILS")}{end} ({clock.ElapsedMilliseconds} ms) {said[Math.Max(0, said.Length - 420)..]}");
}

internal sealed record Tool : ServiceDefinition<IServiceSandbox>
{
    public required string[] Command { get; init; }
    public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
        start.OpenSandboxAsync(new() { Processes = [new() { Name = "app", Pipe = true, Command = Command, Restart = SandboxProcessRestart.Never }] }, cancellationToken);
}
