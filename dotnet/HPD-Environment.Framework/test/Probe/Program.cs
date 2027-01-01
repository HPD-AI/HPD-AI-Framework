// Temporary: several programs in one container of Windows, without MXC's library.
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using HPD.Environment.Sandboxing.Platforms.Windows;
using Microsoft.Win32.SafeHandles;

if (args[0] == "spec") { Console.WriteLine(Convert.ToBase64String(WindowsContainerSpecification.Write([@"C:\a b\ü", @"D:\x"], [@"C:\r"], [@"C:\", @"C:\Users", @"C:\Users\me"]))); return; }
if (args[0] == "firefox") { Firefox.Run(); return; }
switch (args[0])
{
    case "stay": Thread.Sleep(60000); return; // also without anyone to listen to
    case "listen":
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); Console.WriteLine(((IPEndPoint)l.LocalEndpoint).Port);
        using (var pipe = new NamedPipeServerStream("probe-" + args[1], PipeDirection.Out, 4))
        {
            _ = Task.Run(async () => { while (true) { await pipe.WaitForConnectionAsync(); pipe.WriteByte(65); pipe.Disconnect(); } });
            _ = Task.Run(async () => { while (true) { using var c = await l.AcceptTcpClientAsync(); c.GetStream().WriteByte(65); } });
            Console.In.ReadLine();
        }
        return;
    case "connect":
        Console.WriteLine("port " + Port(int.Parse(args[1])) + ", pipe " + Pipe(args[2])); return;
    case "file": // write to a folder, read another
        foreach (var what in args[1..])
        {
            try { File.WriteAllText(Path.Combine(what, "w.txt"), "x"); Console.Write($"writes {what}; "); } catch (Exception e) { Console.Write($"no write {what} {e.GetType().Name}; "); }
            try { Console.Write($"sees {Directory.GetFileSystemEntries(what).Length}; "); } catch (Exception e) { Console.Write($"no names {e.GetType().Name}; "); }
            try { Console.Write($"reads {File.ReadAllText(Path.Combine(what, "r.txt"))}; "); } catch (Exception e) { Console.Write($"no read {e.GetType().Name}; "); }
        }
        return;
}

const string Base = @"C:\Users\runneradmin\box";
string me = System.Environment.ProcessPath!, home = Path.GetDirectoryName(me)!;
Console.WriteLine($"RESULT features 0x{WindowsContainer.Supported():X}, enough: {WindowsContainer.IsAvailable}");

if (args[0] == "owner") // starts one, says its number, and is ended without a chance to clean up
{
    string f = Make("owner"); var mine = New(f); var child = Start(mine, f, me, "stay");
    Console.WriteLine(child.ProcessId); Console.Out.Flush(); Thread.Sleep(60000); return;
}
string one = Make("one");
foreach (string how in new[] { "close the job", "terminate the job", "close the container", "kill the process", "close the container, then the job" })
{
    var c = New(one); Console.WriteLine($"RESULT name {c.Name}"); var p = Start(c, one, me, "listen " + Guid.NewGuid().ToString("N")); new StreamReader(p.StandardOutput).ReadLine();
    var job = (SafeFileHandle)typeof(WindowsRestrictedProcess).GetField("_job", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(p)!;
    bool asked = N.IsProcessInJob(p.Process, job, out bool inside); string extra = "";
    byte[] info = new byte[48]; if (N.QueryInformationJobObject(job, 1, info, 48, out _)) extra = $"total {BitConverter.ToInt32(info, 36)} active {BitConverter.ToInt32(info, 40)}";
    if (N.QueryInformationJobObject2(job, 9, info = new byte[200], 144, out _)) extra += $" flags 0x{BitConverter.ToInt32(info, 16):X}";
    var clock = Stopwatch.StartNew(); bool ok = true;
    if (how.Contains("close the container")) c.Dispose();
    if (how.Contains("close the job") || how.EndsWith("then the job")) p.StopProcessTree();
    if (how.StartsWith("terminate")) ok = N.TerminateJobObject(job, 1);
    if (how.StartsWith("kill")) Process.GetProcessById(p.ProcessId).Kill(true);
    bool ended = Ended(p.Process, 5000);
    Console.WriteLine($"RESULT {how}: in the job {asked} {inside}, {extra}; done {ok}; ended {ended} after {clock.ElapsedMilliseconds} ms, code {(ended ? p.ReadExitCode()?.ToString() : "")}");
    if (!ended) Process.GetProcessById(p.ProcessId).Kill();
    p.Dispose(); c.Dispose();
}
for (int i = 0; i < 2; i++)
{
    using var owner = Process.Start(new ProcessStartInfo(me, "owner") { RedirectStandardOutput = true })!;
    string said; int pid; do { said = owner.StandardOutput.ReadLine()!; } while (!int.TryParse(said, out pid));
    using var child = Process.GetProcessById(pid); _ = child.Handle; owner.Kill(); var clock = Stopwatch.StartNew();
    bool ended = child.WaitForExit(8000); Console.WriteLine($"RESULT its owner was killed: ended {ended} after {clock.ElapsedMilliseconds} ms"); if (!ended) child.Kill();
}
return;
static bool Ended(SafeProcessHandle p, int ms) => N.WaitForSingleObject(p, (uint)ms) == 0;


string Make(string name) { string f = Path.Combine(Base, name); Directory.CreateDirectory(f); File.WriteAllText(Path.Combine(f, "r.txt"), "r"); return f; }
WindowsContainer New(string folder) => WindowsContainer.Create([folder], [home], [Base, @"C:\Users\runneradmin", @"C:\Users", @"C:\"]);
WindowsRestrictedProcess Start(WindowsContainer c, string folder, string program, string line, string? desktop = null)
{
    if (!program.Contains('\\')) program = Path.Combine(System.Environment.SystemDirectory, program);
    var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TEMP"] = folder, ["TMP"] = folder, ["USERPROFILE"] = folder, ["LOCALAPPDATA"] = folder, ["APPDATA"] = folder };
    foreach (var n in new[] { "SystemRoot", "SystemDrive", "ComSpec", "PATHEXT", "PATH", "ProgramData", "ProgramFiles" }) v[n] = System.Environment.GetEnvironmentVariable(n)!;
    v["PSModulePath"] = @"C:\Windows\System32\WindowsPowerShell\v1.0\Modules;C:\Program Files\WindowsPowerShell\Modules";
    return WindowsRestrictedProcess.Start(null, program, $"\"{program}\" {line}", folder, v, mergeStandardError: true, sharedDesktop: desktop, confinement: c);
}
string Run(WindowsContainer c, string folder, string program, string line, string? desktop = null)
{
    using var p = Start(c, folder, program, line, desktop); p.StandardInput.Close();
    var said = Task.Run(() => new StreamReader(p.StandardOutput).ReadToEnd());
    bool ended = said.Wait(20000); if (!ended) p.StopProcessTree(); p.WaitForExitAsync(default).Wait(5000);
    return $"[{(ended ? p.ReadExitCode()?.ToString() : "HANGS")}] {said.Result.Trim().Replace("\r\n", " | ").Replace('\n', '|')}";
}
string Cmd(string line) { using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c " + line) { RedirectStandardOutput = true })!; return p.StandardOutput.ReadToEnd().Replace("\r\n", " | "); }

static string Port(int port) { try { using var c = new TcpClient(); return c.ConnectAsync("127.0.0.1", port).Wait(3000) && c.GetStream().ReadByte() == 65 ? "REACHED" : "no"; } catch (Exception e) { return "no " + (e.InnerException as SocketException)?.SocketErrorCode; } }
static string Pipe(string name) { try { using var c = new NamedPipeClientStream(".", name, PipeDirection.In); c.Connect(2000); return c.ReadByte() == 65 ? "REACHED" : "no"; } catch (Exception e) { return "no " + e.GetType().Name; } }
static unsafe string Sid(WindowsRestrictedProcess p)
{
    if (!N.OpenProcessToken(p.Process, 8, out var token)) return "no token " + Marshal.GetLastWin32Error();
    using (token) { byte[] bytes = new byte[200]; if (!N.GetTokenInformation(token, 31, bytes, 200, out _)) return "no sid " + Marshal.GetLastWin32Error(); fixed (byte* at = bytes) { var sid = *(IntPtr*)at; return sid == 0 ? "none" : new SecurityIdentifier(sid).Value; } }
}
static string Moniker(string sid)
{
    string said = ""; 
    foreach (var (root, n) in new[] { (Microsoft.Win32.Registry.CurrentUser, "user"), (Microsoft.Win32.Registry.LocalMachine, "machine") })
        using (var key = root.OpenSubKey($@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings\{sid}")) said += $"{n}: {key?.GetValue("Moniker") ?? "none"}; ";
    return said;
}
static class N
{
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool QueryInformationJobObject(SafeFileHandle job, int what, byte[] buffer, int size, out int needed);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryInformationJobObject")] public static extern bool QueryInformationJobObject2(SafeFileHandle job, int what, byte[] buffer, int size, out int needed);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, byte[] buffer, int size, out int needed);
}
