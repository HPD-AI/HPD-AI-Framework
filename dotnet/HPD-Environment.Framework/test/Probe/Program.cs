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
switch (args[0])
{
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
string one = Make("one"), two = Make("two"), read = Make("read");
var clock = Stopwatch.StartNew();
using var a = New(one); Console.WriteLine($"RESULT made in {clock.ElapsedMilliseconds} ms"); using var b = New(two);
for (int i = 0; i < 4; i++) { clock.Restart(); Console.WriteLine($"RESULT start {i} in the same: {Run(a, one, "cmd.exe", "/d /c echo hi")} {clock.ElapsedMilliseconds} ms"); }
Console.WriteLine($"RESULT variables: {Run(a, one, "cmd.exe", "/d /c echo %TEMP% - %LOCALAPPDATA% - %USERPROFILE% & if exist %TEMP% (echo there) else echo not there")}");
var (first, second, other) = (Start(a, one, me, "listen one"), Start(a, one, me, "listen two"), Start(b, two, me, "connect 1 x"));
Console.WriteLine($"RESULT identity: two in one container the same: {Sid(first) == Sid(second)}, another container the same: {Sid(first) == Sid(other)}, {Sid(first)}");
Console.WriteLine($"RESULT moniker: {Moniker(Sid(first))}");
string port = new StreamReader(first.StandardOutput).ReadLine()!;
Console.WriteLine($"RESULT from the same container: {Run(a, one, me, $"connect {port} probe-one")}");
Console.WriteLine($"RESULT from another container: {Run(b, two, me, $"connect {port} probe-one")}");
Console.WriteLine($"RESULT from outside: port {Port(int.Parse(port))}, pipe {Pipe("probe-one")}");
Console.WriteLine($"RESULT own folder, other's, read only, home, drive: {Run(a, one, me, $@"file {one} {two} {read} C:\Users\runneradmin C:\")}");
try { using var p = Process.GetProcessById(first.ProcessId); Console.WriteLine($"RESULT found by number: {p.ProcessName}, ended: {p.HasExited}"); } catch (Exception e) { Console.WriteLine("RESULT found by number: " + e.Message); }
// The container is closed while a program runs in it, and another is asked for.
a.Dispose();
Console.WriteLine($"RESULT closed: the running one still listens: {first.ReadExitCode() is null}");
first.StopProcessTree(); first.WaitForExitAsync(default).Wait(5000); Console.WriteLine($"RESULT stopped: ended with {first.ReadExitCode()}");
string desktop = "probe-" + Guid.NewGuid().ToString("N");
using (WindowsLaunchSecurity.CreateSharedDesktop(desktop)) Console.WriteLine($"RESULT on a desktop of its own: {Run(b, two, "cmd.exe", "/d /c echo hi", desktop)}");
Console.WriteLine($"RESULT access lists of its folder: {Cmd("icacls " + one)}");
foreach (var (name, file, line) in new[] {
    ("bash", @"C:\Program Files\Git\bin\bash.exe", "-c \"echo hi\""),
    ("powershell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "-NoProfile -NonInteractive -Command \"cmd /c echo hi | Select-String hi\""),
    ("node", @"C:\Program Files\nodejs\node.exe", "-e \"console.log(require('child_process').execFileSync('cmd.exe',['/c','echo hi'])+'')\""),
    ("npm", "cmd.exe", "/d /c \"\"C:\\Program Files\\nodejs\\npm.cmd\" --version\""),
    ("git", @"C:\Program Files\Git\cmd\git.exe", "init x") })
{ clock.Restart(); string said; try { said = Run(b, two, file, line); } catch (Exception e) { said = e.Message; } Console.WriteLine($"RESULT {name}: {said} {clock.ElapsedMilliseconds} ms"); }
return;

string Make(string name) { string f = Path.Combine(Base, name); Directory.CreateDirectory(f); File.WriteAllText(Path.Combine(f, "r.txt"), "r"); return f; }
WindowsContainer New(string folder) => WindowsContainer.Create([folder], [home, read], [Base, @"C:\Users\runneradmin", @"C:\Users", @"C:\"]);
WindowsRestrictedProcess Start(WindowsContainer c, string folder, string program, string line, string? desktop = null)
{
    if (!program.Contains('\\')) program = Path.Combine(System.Environment.SystemDirectory, program);
    var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TEMP"] = folder, ["TMP"] = folder, ["USERPROFILE"] = folder, ["LOCALAPPDATA"] = folder, ["APPDATA"] = folder };
    foreach (var n in new[] { "SystemRoot", "SystemDrive", "ComSpec", "PATHEXT", "PATH", "ProgramData", "ProgramFiles" }) v[n] = System.Environment.GetEnvironmentVariable(n)!;
    v["PSModulePath"] = @"C:\Windows\System32\WindowsPowerShell\v1.0\Modules;C:\Program Files\WindowsPowerShell\Modules";
    return WindowsRestrictedProcess.Start(null, program, $"\"{program}\" {line}", folder, v, mergeStandardError: true, sharedDesktop: desktop, container: c);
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
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, byte[] buffer, int size, out int needed);
}
