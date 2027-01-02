namespace HPD.Agent.ToolHarness.Coding;

using System.Text;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;

/// <summary>
/// Finds a program where the agent works: the project's own first, since a project depends on its version, then what the environment has.
/// </summary>
internal static class EnvironmentPrograms
{
    /// <summary>Where a project keeps programs of its own, from the start directory up to the workspace's folder.</summary>
    internal const string Places = "node_modules/.bin, .venv, venv, .env, vendor/bundle/bin, bin";

    private static readonly string[] ProjectDirectories =
        ["node_modules/.bin", ".venv/bin", "venv/bin", ".env/bin", "vendor/bundle/bin", "bin"];
    private static readonly string[] WindowsProjectDirectories =
        ["node_modules/.bin", ".venv/Scripts", "venv/Scripts", ".env/Scripts", "vendor/bundle/bin", "bin"];
    private static readonly string[] VirtualEnvironments = [".venv", "venv", ".env"];
    private static readonly string[] WindowsProgramExtensions = [".exe", ".cmd", ".bat", ".com"];
    private const int MaximumOutputBytes = 16 * 1024;

    // $1: where to start, $2: the last directory to look in, $3: "path" to look on the PATH as well, $4: the project's directories, one per line, then the names.
    // The links in node_modules/.bin and in a virtual environment lead out of the project, so the environment itself follows them.
    private const string Script = """
        directory=$1; last=$2; path=$3; places=$4; shift 4
        while :; do
          for name do
            for place in $places; do
              [ -f "$directory/$place/$name" ] && [ -x "$directory/$place/$name" ] && printf '%s\n' "$directory/$place/$name"
            done
          done
          case $directory in "$last"|/|'') break;; esac
          directory=${directory%/*}
        done
        if [ "$path" = path ]; then for name do command -v -- "$name"; done; fi
        exit 0
        """;

    /// <summary>Whether the programs run on Windows. Only the host's own processes do: every other place is Linux, also on a Windows host.</summary>
    internal static bool OnWindows(RuntimeProcessExecutionBinding processes) =>
        OperatingSystem.IsWindows() && processes.ProcessProvider.ProviderId.Value == HostProcesses;

    /// <summary>The provider that runs programs on the application's own machine.</summary>
    internal const string HostProcesses = "hpd.execution.host-process";

    /// <summary>The full paths of the programs with one of <paramref name="names"/>, the best first: nearest in the project, then on the <c>PATH</c>.</summary>
    /// <param name="processes">Where the programs run.</param>
    /// <param name="workspace">The agent's folders.</param>
    /// <param name="names">Names without a directory, the preferred one first.</param>
    /// <param name="directory">The directory to start in.</param>
    /// <param name="onPath">Look on the <c>PATH</c> as well.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    internal static async ValueTask<IReadOnlyList<string>> FindAsync(
        RuntimeProcessExecutionBinding processes,
        RuntimeWorkspaceBinding workspace,
        IReadOnlyList<string> names,
        string directory,
        bool onPath,
        CancellationToken cancellationToken)
    {
        EnvironmentPath start = await LanguageServerWorkspaceAccess.ResolveDirectoryAsync(workspace, directory, cancellationToken).ConfigureAwait(false);
        if (!OnWindows(processes))
        {
            var last = workspace.Paths.ToExecutionPath(new EnvironmentPath(start.RootId, string.Empty)).Value;
            var from = workspace.Paths.ToExecutionPath(start).Value;
            return Lines(await RunAsync(processes, "sh",
                ["-lc", Script, "hpd-find", from.TrimEnd('/'), last.TrimEnd('/'), onPath ? "path" : "", string.Join('\n', ProjectDirectories), .. names],
                from, cancellationToken).ConfigureAwait(false));
        }

        var found = new List<string>();
        foreach (var place in Ancestors(start))
            foreach (var name in names)
                foreach (var project in WindowsProjectDirectories)
                    foreach (var file in WindowsNames(name))
                        if (await FileAsync(workspace, place, project + "/" + file, cancellationToken).ConfigureAwait(false) is { } path)
                            found.Add(path);
        if (onPath)
            // Not where.exe, which lists folders and so finds nothing in those a sandbox was only let into. The names have quotes, which cmd.exe
            // would not understand in an argument.
            found.AddRange(Lines(await RunAsync(processes, Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
                ["/d", "/c", "for %i in (%HPD_NAMES%) do @echo(%~$PATH:i"],
                workspace.Paths.ToExecutionPath(start).Value, cancellationToken,
                variables: new Dictionary<string, string?> { ["HPD_NAMES"] = string.Join(' ', names.SelectMany(WindowsNames).Select(static name => $"\"{name}\"")) }).ConfigureAwait(false)));
        return found;
    }

    /// <summary>The project's Python virtual environment nearest to <paramref name="directory"/>, with its interpreter; null without one.</summary>
    internal static async ValueTask<(string Directory, string Python)?> FindPythonEnvironmentAsync(
        RuntimeProcessExecutionBinding processes,
        RuntimeWorkspaceBinding workspace,
        string directory,
        CancellationToken cancellationToken)
    {
        EnvironmentPath start = await LanguageServerWorkspaceAccess.ResolveDirectoryAsync(workspace, directory, cancellationToken).ConfigureAwait(false);
        foreach (var place in Ancestors(start))
            foreach (var name in VirtualEnvironments)
                if (await FileAsync(workspace, place, name + "/pyvenv.cfg", cancellationToken).ConfigureAwait(false) is not null)
                {
                    var root = workspace.Paths.ToExecutionPath(LanguageServerWorkspaceAccess.ResolveRelative(workspace, place, name)).Value;
                    return (root, OnWindows(processes) ? root + @"\Scripts\python.exe" : root + "/bin/python");
                }
        return null;
    }

    // A sandbox on the user's own machine may read the home directory and not write there. The other place is the sandbox's own.
    private const string CacheScript = """
        home=${XDG_CACHE_HOME:-$HOME/.cache}
        mkdir -p "$home" 2>/dev/null && [ -w "$home" ] && exit 0
        own=${TMPDIR:-/tmp}; own=${own%/}/hpd-cache
        mkdir -p "$own" && printf '%s\n' "$own"
        """;

    /// <summary>
    /// The variables that language servers, debuggers and the compilers they use need for the sandbox they are in: a place for the cache when the
    /// usual one cannot be written, as they fail without one.
    /// </summary>
    internal static async ValueTask<IReadOnlyDictionary<string, string>> VariablesAsync(
        RuntimeProcessExecutionBinding processes, string directory, CancellationToken cancellationToken) =>
        OnWindows(processes) ? await WindowsVariablesAsync(processes, directory, cancellationToken).ConfigureAwait(false) :
        Lines(await RunAsync(processes, "sh", ["-c", CacheScript], directory, cancellationToken).ConfigureAwait(false)) is [var cache, ..]
            // Go asks for its own on macOS, and Dart everywhere.
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["XDG_CACHE_HOME"] = cache,
                ["GOCACHE"] = cache + "/go-build",
                ["ANALYZER_STATE_LOCATION_OVERRIDE"] = cache + "/dart",
            }
            : new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Node looks for links in every folder above a script, and ends when a sandbox does not let it look at the drive. Then it gets options to take
    /// the path as it is. Not otherwise: projects of pnpm, and those with workspaces, rest on links that are followed.
    /// </summary>
    internal static async ValueTask<IReadOnlyDictionary<string, string>> WindowsVariablesAsync(
        RuntimeProcessExecutionBinding processes, string directory, CancellationToken cancellationToken)
    {
        var none = new Dictionary<string, string>(StringComparer.Ordinal);
        if (processes.Isolation.Mode is not ProcessIsolationMode.Isolated)
            return none;
        // Its attributes, which begin with a d for a folder, and nothing when they cannot be read.
        string drive = Path.GetPathRoot(System.Environment.SystemDirectory)!;
        string said = await RunAsync(processes, Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/c", $"for %i in ({drive}) do @echo(%~ai"], directory, cancellationToken).ConfigureAwait(false);
        return said.StartsWith('d') ? none : new(StringComparer.Ordinal) { ["NODE_OPTIONS"] = "--preserve-symlinks --preserve-symlinks-main" };
    }

    /// <summary>The folder for temporary files of a program that starts with these variables; null when nothing there can tell.</summary>
    internal static async ValueTask<string?> FindTemporaryFolderAsync(
        RuntimeProcessExecutionBinding processes, string directory, IReadOnlyDictionary<string, string?> variables, CancellationToken cancellationToken)
    {
        string said = OnWindows(processes)
            ? await RunAsync(processes, Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "echo %TEMP%"], directory, cancellationToken, variables: variables).ConfigureAwait(false)
            : await RunAsync(processes, "sh", ["-c", "printf '%s\\n' \"${TMPDIR:-/tmp}\""], directory, cancellationToken, variables: variables).ConfigureAwait(false);
        return Lines(said) is [var folder, ..] ? folder.TrimEnd('/', '\\') : null;
    }

    /// <summary>Whether programs are kept from making named pipes, other than under the one name that Windows has for a sandbox's own.</summary>
    internal static bool ArePipesForbidden(RuntimeProcessExecutionBinding processes) =>
        OnWindows(processes) && processes.Isolation.Mode is ProcessIsolationMode.Isolated;

    /// <summary>
    /// The version of Node, when it hangs as soon as it starts a program and reads what that says. It makes a named pipe then, and before version 27
    /// not where a sandbox on Windows lets it: it is refused, and tries again without end. Null when it does not, or when there is no Node.
    /// </summary>
    /// <param name="processes">Where the programs run.</param>
    /// <param name="directory">The directory they start in.</param>
    /// <param name="variables">What the program that runs on Node starts with, which can name another Node.</param>
    /// <param name="cancellationToken">Cancels the question.</param>
    internal static async ValueTask<string?> FindHangingNodeAsync(
        RuntimeProcessExecutionBinding processes, string directory, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken)
    {
        if (!ArePipesForbidden(processes))
            return null;
        string said = (await AskAsync("process.versions.node").ConfigureAwait(false)).Trim();
        return Version.TryParse(said, out var version) && version.Major < 27 &&
            // An older one may have got the repair too.
            (await AskAsync("require('child_process').spawnSync(process.execPath,['-v']).status").ConfigureAwait(false)).Trim() != "0"
                ? said
                : null;

        ValueTask<string> AskAsync(string expression) => RunAsync(processes, Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/c", $"node -p {expression}"], directory, cancellationToken, limited: false, variables.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value));
    }

    // Whichever of these the environment has can tell. Without any it stays open, and the program finds out by itself. A socket has to be made, and
    // reached: Linux refuses the one, macOS the other.
    private const string SocketScript = """
        export place="${1:-${TMPDIR:-/tmp}}"
        if command -v perl >/dev/null; then
          perl -MIO::Socket::UNIX -MErrno=EACCES,EPERM -e '
        my $path = "$ENV{place}/hpd-$$.sock";
        my $here = IO::Socket::UNIX->new(Local => $path, Listen => 1);
        my $there = $here && IO::Socket::UNIX->new(Peer => $path);
        print "/forbidden\n" if !$there && ($! == EACCES || $! == EPERM);
        unlink $path' 2>/dev/null && exit 0
        fi
        if command -v python3 >/dev/null; then
          python3 -c '
        import os, socket
        path = os.path.join(os.environ["place"], "hpd-%d.sock" % os.getpid())
        try:
            here = socket.socket(socket.AF_UNIX); here.bind(path); here.listen(); socket.socket(socket.AF_UNIX).connect(path)
        except PermissionError: print("/forbidden")
        except OSError: pass
        if os.path.exists(path): os.unlink(path)' && exit 0
        fi
        if command -v node >/dev/null; then
          node -e 'const path = require("path").join(process.env.place, `hpd-${process.pid}.sock`);
        require("net").createServer().on("error", (error) => { if (/EACCES|EPERM/.test(error.code)) console.log("/forbidden"); process.exit(0); })
          .listen(path, () => process.exit(0))' && exit 0
        fi
        exit 0
        """;

    /// <summary>Whether programs are kept from using Unix sockets, also among each other. False when the environment has nothing that can tell.</summary>
    /// <param name="processes">Where the programs run.</param>
    /// <param name="directory">The directory they start in.</param>
    /// <param name="place">The folder the sockets are in; null for the one for temporary files. On macOS a sandbox has them only there.</param>
    /// <param name="cancellationToken">Cancels the question.</param>
    internal static async ValueTask<bool> AreUnixSocketsForbiddenAsync(
        RuntimeProcessExecutionBinding processes, string directory, string? place, CancellationToken cancellationToken) =>
        !OnWindows(processes) &&
        Lines(await RunAsync(processes, "sh", ["-c", SocketScript, "hpd-sockets", place ?? ""], directory, cancellationToken, limited: false).ConfigureAwait(false)).Contains("/forbidden");

    private const string PortScript = """
        if command -v perl >/dev/null; then
          perl -MIO::Socket::INET -MErrno=EACCES,EPERM -e '
        print "/forbidden\n" if !IO::Socket::INET->new(LocalAddr => "127.0.0.1", LocalPort => 0, Listen => 1) && ($! == EACCES || $! == EPERM)' 2>/dev/null && exit 0
        fi
        if command -v python3 >/dev/null; then
          python3 -c '
        import socket
        try: socket.create_server(("127.0.0.1", 0))
        except PermissionError: print("/forbidden")
        except OSError: pass'
        fi
        exit 0
        """;

    /// <summary>Whether programs are kept from opening a port on this machine. False when the environment has nothing that can tell.</summary>
    internal static async ValueTask<bool> ArePortsForbiddenAsync(
        RuntimeProcessExecutionBinding processes, string directory, CancellationToken cancellationToken) =>
        !OnWindows(processes) &&
        Lines(await RunAsync(processes, "sh", ["-c", PortScript], directory, cancellationToken).ConfigureAwait(false)).Contains("/forbidden");

    // A sandbox in a container has the container's /proc, with other numbers: a debugger would start the program and not find its memory. The shell
    // itself opens the file, so that "self" is the shell. Without a /proc, as on macOS, there is nothing to get wrong.
    private const string ProcessScript = """
        [ -e /proc/version ] || exit 0
        read -r id rest </proc/self/stat && [ "$id" = "$$" ] || printf '/unseen\n'
        """;

    /// <summary>Whether <c>/proc</c> has the processes under the numbers they have here.</summary>
    internal static async ValueTask<bool> CanSeeProcessesAsync(
        RuntimeProcessExecutionBinding processes, string directory, CancellationToken cancellationToken) =>
        OnWindows(processes) ||
        !Lines(await RunAsync(processes, "sh", ["-c", ProcessScript], directory, cancellationToken).ConfigureAwait(false)).Contains("/unseen");

    /// <summary>
    /// Where the application's own <c>PATH</c> has one of these programs that the agent's programs did not find. On Windows a sandbox can read only
    /// Windows, Program Files and what the environment names; most tools are installed for one user, elsewhere. Null on other systems, where a
    /// sandbox reads what the application does.
    /// </summary>
    internal static string? HiddenFrom(RuntimeProcessExecutionBinding? processes, IReadOnlyList<string> names) =>
        processes is not null && OnWindows(processes)
            ? OnPath(names.SelectMany(WindowsNames), System.Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [])
            : null;

    internal static string? OnPath(IEnumerable<string> files, IEnumerable<string> folders) => files
        .SelectMany(file => folders.Where(static folder => Path.IsPathFullyQualified(folder)).Select(folder => Path.Combine(folder, file)))
        .FirstOrDefault(File.Exists);

    /// <summary>What to do about a program from <see cref="HiddenFrom"/>, for the agent to pass on.</summary>
    internal static string Hidden(string path) =>
        $"'{path}' is there, but a sandbox on Windows can read only Windows, Program Files and what the environment names. " +
        "The application has to name its folder in the environment's Programs.";

    private static IEnumerable<string> WindowsNames(string name) =>
        WindowsProgramExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)
            ? [name]
            : WindowsProgramExtensions.Select(extension => name + extension);

    private static IEnumerable<EnvironmentPath> Ancestors(EnvironmentPath start)
    {
        for (EnvironmentPath? place = start; place is { } current; place = LanguageServerWorkspaceAccess.Parent(current))
            yield return current;
    }

    private static async ValueTask<string?> FileAsync(
        RuntimeWorkspaceBinding workspace, EnvironmentPath directory, string path, CancellationToken cancellationToken)
    {
        EnvironmentPath candidate = LanguageServerWorkspaceAccess.ResolveRelative(workspace, directory, path);
        try
        {
            return await workspace.Files.GetInfoAsync(candidate, cancellationToken).ConfigureAwait(false) is { Kind: EnvironmentEntryKind.File }
                ? workspace.Paths.ToExecutionPath(candidate).Value
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null; // the workspace does not follow links
        }
    }

    private static IReadOnlyList<string> Lines(string output) => output
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(static line => line.StartsWith('/') || Path.IsPathRooted(line))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static async ValueTask<string> RunAsync(
        RuntimeProcessExecutionBinding processes, string program, IReadOnlyList<string> arguments, string directory, CancellationToken cancellationToken,
        bool limited = true, IReadOnlyDictionary<string, string?>? variables = null)
    {
        ProcessInvocationResult result = await processes.ProcessProvider.RunAsync(
            new ProcessInvocationSpec
            {
                Target = processes.ExecutionTarget,
                Role = ProcessRole.Sidecar,
                Command = new ProcessCommandSpec
                {
                    FileName = program,
                    Arguments = arguments,
                    WorkingDirectory = directory,
                    Environment = variables ?? new Dictionary<string, string?>(),
                },
                Limits = limited ? new ProcessLimitSpec(ProcessCount: 4, MemoryBytes: 64L * 1024 * 1024) : null, // too little for Node
                Io = new ProcessIoSpec
                {
                    StandardOutput = new ProcessOutputSpec { Capture = true, Stream = false, MaxCapturedBytes = MaximumOutputBytes },
                    StandardError = new ProcessOutputSpec { Capture = true, Stream = false, MaxCapturedBytes = MaximumOutputBytes },
                },
                Policy = ProcessInvocationPolicy.Default with { Timeout = TimeSpan.FromSeconds(3), StopProcessTree = true },
                Isolation = processes.Isolation,
                ObservationRetention = ObservationRetentionPolicy.ResultAndDiagnostics,
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && result.CompletionKind is ProcessCompletionKind.Completed or ProcessCompletionKind.Exited
            ? Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span)
            : string.Empty;
    }
}
