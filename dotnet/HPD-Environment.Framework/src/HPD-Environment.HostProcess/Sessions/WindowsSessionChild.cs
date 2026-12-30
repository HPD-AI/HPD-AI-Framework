using System.Runtime.Versioning;
using HPD.Environment.HostProcess.Platforms.Windows;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// A child the Windows session launcher started: as the launcher's account, on its session's interactive desktop
/// (WinSta0\Default, whose clipboard is that session's), in a job that kills the whole tree when it closes, with its
/// standard streams on pipes and no console window of its own. Windows has no signals: SIGINT, SIGTERM, SIGHUP and
/// SIGKILL all end the tree, and the exit then reports the signal, as a POSIX child's would.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSessionChild : ISessionChild
{
    private readonly WindowsRestrictedProcess _process;
    private volatile int _signal;

    private WindowsSessionChild(WindowsRestrictedProcess process, bool redirectStandardInput)
    {
        _process = process;
        if (redirectStandardInput) StandardInput = process.StandardInput;
        else process.StandardInput.Dispose(); // the child reads end of file at once
    }

    /// <summary>The desktop a session child is placed on: the session's own interactive one.</summary>
    public const string InteractiveDesktop = @"WinSta0\Default";

    public int Pid => _process.ProcessId;
    public Stream? StandardInput { get; private set; }
    public Stream StandardOutput => _process.StandardOutput;
    public Stream? StandardError => _process.StandardError;

    public static WindowsSessionChild Spawn(SessionStart start, IReadOnlyDictionary<string, string> environment)
    {
        var workingDirectory = start.WorkingDirectory
            ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var executable = Resolve(start.Arguments[0], workingDirectory, environment);
        var commandLine = string.Join(" ", start.Arguments.Skip(1).Prepend(executable).Select(HostProcessInvocationHandle.QuoteWindowsArgument));
        var process = WindowsRestrictedProcess.Start(null, executable, commandLine, workingDirectory, environment,
            start.MergeStandardError, appContainer: null, sharedDesktop: InteractiveDesktop);
        return new WindowsSessionChild(process, start.RedirectStandardInput);
    }

    /// <summary>A program by absolute path, relative to the working directory, or found on PATH (with PATHEXT).</summary>
    internal static string Resolve(string program, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        if (Path.IsPathFullyQualified(program)) return File.Exists(program) ? program : throw new FileNotFoundException("The program was not found.", program);
        var extensions = (environment.TryGetValue("PATHEXT", out var pathext) ? pathext : ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        IEnumerable<string> candidates = program.Contains('\\') || program.Contains('/')
            ? [Path.GetFullPath(program, workingDirectory)]
            : (environment.TryGetValue("PATH", out var path) ? path : System.Environment.SystemDirectory)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(d => d.Trim('"'))
                .Where(Path.IsPathFullyQualified)
                .Select(d => Path.Combine(d, program));
        foreach (var candidate in candidates)
        {
            if (Path.HasExtension(candidate) && File.Exists(candidate)) return candidate;
            foreach (var extension in extensions)
                if (File.Exists(candidate + extension)) return candidate + extension;
        }
        throw new FileNotFoundException("The program was not found on the session's PATH.", program);
    }

    public (int? Code, int? Signal) WaitForExit()
    {
        _process.WaitForExitAsync(CancellationToken.None).GetAwaiter().GetResult();
        var signal = _signal;
        return signal != 0 ? (null, signal) : (_process.ReadExitCode(), null);
    }

    public bool SignalGroup(int signal)
    {
        if (signal is not (1 or 2 or 9 or 15)) return false;
        _signal = signal;
        _process.StopProcessTree();
        return true;
    }

    public void CloseStandardInput()
    {
        StandardInput?.Dispose();
        StandardInput = null;
    }

    public void Dispose() => _process.Dispose();
}
