// Temporary: why Firefox ends in a container of Windows.
using System.Diagnostics;
using System.Text;
using HPD.Environment.Sandboxing.Platforms.Windows;

internal static class Firefox
{
    public static void Run()
    {
        string program = @"C:\Program Files\Mozilla Firefox\firefox.exe";
        Console.WriteLine($"RESULT version {FileVersionInfo.GetVersionInfo(program).ProductVersion}");
        var variants = new (string Name, ulong Ui, string[] Variables, string Preferences)[]
        {
            ("plain", WindowsContainerSpecification.Separate, [], ""),
            ("open windows", 0, [], ""),
            ("no own sandbox", 0, ["MOZ_DISABLE_CONTENT_SANDBOX=1", "MOZ_DISABLE_GMP_SANDBOX=1", "MOZ_DISABLE_RDD_SANDBOX=1", "MOZ_DISABLE_SOCKET_PROCESS_SANDBOX=1", "MOZ_DISABLE_UTILITY_SANDBOX=1", "MOZ_DISABLE_GPU_SANDBOX=1"], "user_pref(\"security.sandbox.content.level\",0);user_pref(\"security.sandbox.gpu.level\",0);user_pref(\"security.sandbox.socket.process.level\",0);user_pref(\"browser.launcherProcess.enabled\",false);"),
            ("no gpu", 0, [], "user_pref(\"layers.gpu-process.enabled\",false);user_pref(\"media.rdd-process.enabled\",false);user_pref(\"network.process.enabled\",false);user_pref(\"media.utility-process.enabled\",false);"),
            ("no remote settings", 0, [], "user_pref(\"browser.launcherProcess.enabled\",false);user_pref(\"toolkit.winRegisterApplicationRestart\",false);user_pref(\"browser.startup.blankWindow\",false);user_pref(\"browser.aboutwelcome.enabled\",false);"),
        };
        foreach (var (name, ui, variables, preferences) in variants)
        {
            string folder = Path.Combine(@"C:\Users\runneradmin\box", "ff-" + name.Replace(' ', '-')), profile = Path.Combine(folder, "p");
            Directory.CreateDirectory(profile); File.WriteAllText(Path.Combine(profile, "user.js"), preferences);
            foreach (string made in new[] { "Roaming", "Local", "tmp" }) Directory.CreateDirectory(Path.Combine(folder, made));
            using var container = WindowsContainer.Create([folder], [@"C:\Program Files", @"C:\Program Files (x86)"], [@"C:\Users\runneradmin\box", @"C:\Users\runneradmin", @"C:\Users", @"C:\"], ui);
            Directory.CreateDirectory(Path.Combine(folder, "Local", "Packages", container.Name!, "AC", "Temp"));
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TEMP"] = folder + @"\tmp", ["TMP"] = folder + @"\tmp", ["USERPROFILE"] = folder, ["LOCALAPPDATA"] = folder + @"\Local", ["APPDATA"] = folder + @"\Roaming",
                ["MOZ_CRASHREPORTER"] = "1", ["MOZ_CRASHREPORTER_NO_REPORT"] = "1", ["MOZ_CRASHREPORTER_NO_DELETE_DUMP"] = "1", ["MOZ_CRASHREPORTER_SHUTDOWN"] = "1", ["NS_ASSERTIVE"] = "1",
                ["MOZ_LOG"] = "timestamp,sync,SandboxBroker:5,GeckoChildProcessHost:5,ProcessManager:5,nsAppRunner:5,LauncherProcess:5", ["XPCOM_DEBUG_BREAK"] = "warn", ["MOZ_ENABLE_LAUNCHER_PROCESS_LOG"] = "1" };
            foreach (var n in new[] { "SystemRoot", "SystemDrive", "ComSpec", "PATHEXT", "PATH", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "windir", "USERNAME", "COMPUTERNAME", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS" }) if (System.Environment.GetEnvironmentVariable(n) is { } value) v[n] = value;
            foreach (var one in variables) v[one.Split('=')[0]] = one.Split('=')[1];
            var clock = Stopwatch.StartNew();
            using var p = WindowsRestrictedProcess.Start(null, program, $"\"{program}\" --headless --no-remote --profile \"{profile}\" --remote-debugging-port 0 about:blank", folder, v, mergeStandardError: true, confinement: container);
            p.StandardInput.Close();
            var said = Task.Run(() => new StreamReader(p.StandardOutput).ReadToEnd());
            var seen = new HashSet<int>();
            while (p.ReadExitCode() is null && clock.ElapsedMilliseconds < 12000)
            {
                foreach (var child in Process.GetProcessesByName("firefox")) { using (child) if (seen.Add(child.Id)) Console.WriteLine($"RESULT {name}: +{clock.ElapsedMilliseconds} ms process {child.Id}"); }
                Thread.Sleep(20);
            }

            Console.WriteLine($"RESULT {name}: {(p.ReadExitCode() is { } code ? $"ended with {code} (0x{code:X})" : "STILL RUNS")} after {clock.ElapsedMilliseconds} ms");
            p.StopProcessTree(); said.Wait(5000);
            string text = said.IsCompleted ? said.Result : "(no output)";
            foreach (string line in text.Split('\n').Where(static l => l.Trim().Length > 0).Take(45)) Console.WriteLine($"RESULT {name}: | {line.Trim()[..Math.Min(line.Trim().Length, 260)]}");
            foreach (string file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Where(static f => f.EndsWith(".extra") || f.EndsWith(".dmp") || f.Contains("LastCrash") || f.Contains("launcher")))
            {
                Console.WriteLine($"RESULT {name}: file {file[folder.Length..]} {new FileInfo(file).Length}");
                if (!file.EndsWith(".extra")) continue;
                using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                foreach (var one in json.RootElement.EnumerateObject().Where(static o => o.Name.Contains("Reason") || o.Name.Contains("Exception") || o.Name.Contains("Process") || o.Name.Contains("Crash") || o.Name.Contains("Error") || o.Name.Contains("Progress") || o.Name.Contains("Shutdown") || o.Name.Contains("Startup")))
                    Console.WriteLine($"RESULT {name}:    {one.Name} = {(one.Value.ToString() is var t && t.Length > 400 ? t[..400] : one.Value.ToString())}");
            }
        }
    }
}
