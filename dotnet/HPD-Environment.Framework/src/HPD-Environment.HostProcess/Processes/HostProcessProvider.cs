namespace HPD.Environment.HostProcess;

using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using HPD.Environment.HostProcess;
using HPD.Environment.Sandboxing;
using HPD.Environment.HostProcess.Sessions;
using HPD.Environment.Sandboxing.Network;
using HPD.Environment.Sandboxing.Platforms.MacOS;
using HPD.Environment.Sandboxing.Platforms.Windows;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>
/// Executes and enforces sandboxed processes directly on the current host.
/// </summary>
internal sealed class HostProcessProcessProvider : IProcessProvider, IProcessPortProvider
{
    private readonly HostProcessProviderState _state;
    private readonly ISandboxPlanner? _sandboxPlanner;
    private readonly ISandboxApplicator? _sandboxApplicator;

    public HostProcessProcessProvider(
        HostProcessProviderState state,
        ISandboxPlanner sandboxPlanner,
        ISandboxApplicator sandboxApplicator)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _sandboxPlanner = sandboxPlanner ?? throw new ArgumentNullException(nameof(sandboxPlanner));
        _sandboxApplicator = sandboxApplicator ?? throw new ArgumentNullException(nameof(sandboxApplicator));
    }

    public ProviderId ProviderId =>
        HostProcessProviderDescriptor.ProviderId;

    public bool SupportsProcessIsolation => _sandboxPlanner is not null && _sandboxApplicator is not null;

    internal static PlatformSpec CurrentPlatform() =>
        new(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" :
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : "unknown",
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());

    public async ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireReadyUnit(spec.Target);
        if (spec.Ports.Count > 0)
            RequirePorts(spec.Isolation);
        var (prepared, appContainerPlan, filterPort) = await PrepareSandboxAsync(spec, cancellationToken).ConfigureAwait(false);
        // Another account's GUI session (ProcessInteractivePolicy.SessionAccount): its launcher starts the process.
        if (spec.Isolation.Interactive.SessionAccount is { } account && OperatingSystem.IsMacOS())
        {
            var home = Libc.Instance.HomeOf(account)
                ?? throw new InvalidOperationException($"There is no local account named {account}.");
            var session = new HostProcessSessionInvocationHandle(prepared, output, SessionLauncher.SocketPath(home));
            try
            {
                await session.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                // Say what is wrong with the account, not only that the connection failed.
                var readiness = await SessionAccounts.CheckAsync(account, cancellationToken: cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(
                    readiness.FirstProblem is { } problem
                        ? $"The session account {account} is not ready: {problem.Name}: {problem.Detail}{(problem.Fix is null ? "" : $" ({problem.Fix})")}."
                        : $"The session account {account} looks ready, but the process did not start: {e.Message}", e);
            }
            return session;
        }
        // Windows: the agent account's own session, connected for the unit (WindowsAgentSession); its launcher starts the process.
        if (spec.Isolation.Interactive.SessionAccount is { } windowsAccount && OperatingSystem.IsWindows())
        {
            if (HostProcessExecutionUnitProvider.Lookup(_state, spec.Target) is not { Succeeded: true } sessionUnit)
                throw new InvalidOperationException("A process in an agent account's session needs a ready execution unit, which holds the session.");
            if (appContainerPlan is not null)
                throw new NotSupportedException("Host Process does not yet confine processes in a Windows agent session (AppContainer there is the next step).");
            var agent = await _state.UnitSessionAsync(sessionUnit.Entry!.Resource.Id.Value, windowsAccount, cancellationToken).ConfigureAwait(false);
            var session = new HostProcessSessionInvocationHandle(prepared, output, agent.StartAsync);
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        var handle = new HostProcessInvocationHandle(prepared, output);
        // The unit's processes share one desktop that is never shown (ProcessInteractivePolicy.PrivateDesktop).
        if (spec.Isolation.Interactive.PrivateDesktop && OperatingSystem.IsWindows() &&
            HostProcessExecutionUnitProvider.Lookup(_state, spec.Target) is { Succeeded: true } unit)
            handle.SharedDesktop = _state.UnitDesktop(unit.Entry!.Resource.Id.Value);
        if (OperatingSystem.IsWindows() && appContainerPlan is not null)
        {
            // One without a unit is alone, in a sandbox that ends with it.
            var workspaces = HostProcessExecutionUnitProvider.Lookup(_state, spec.Target) is { Succeeded: true } owner
                ? _state.Workspaces(owner.Entry!.Resource.Id.Value)
                : handle.OwnContainers = new WindowsUnitWorkspaces([]);
            try
            {
                var (sandbox, home, wayOut) = await workspaces.EnterAsync(filterPort, handle.SharedDesktop is not null || spec.Isolation.Interactive.Apps != SandboxApps.None, spec.Ports, cancellationToken).ConfigureAwait(false);
                await handle.StartAppContainerAsync(appContainerPlan, sandbox, home, workspaces.Paths, workspaces.Programs, wayOut, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                handle.OwnContainers?.Dispose();
                throw;
            }
        }
        else
            await handle.StartAsync(cancellationToken).ConfigureAwait(false);
        return handle;
    }

    public async ValueTask<ProcessInvocationResult> RunAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        await using IProcessInvocationHandle handle = await StartAsync(spec, output, cancellationToken).ConfigureAwait(false);
        return await handle.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(ProcessInvocationSpec Spec, SandboxIsolationPlan? AppContainerPlan, int? FilterPort)> PrepareSandboxAsync(
        ProcessInvocationSpec spec,
        CancellationToken cancellationToken)
    {
        if (spec.Isolation.Mode is ProcessIsolationMode.Disabled)
            return (spec, null, null);

        if (_sandboxPlanner is null || _sandboxApplicator is null)
        {
            if (spec.Isolation.Mode is ProcessIsolationMode.Isolated)
                throw new InvalidOperationException(
                    "Process isolation was required, but the Host Process provider was not created with a sandbox planner and applicator.");

            return (spec, null, null);
        }

        PlatformSpec platform = CurrentPlatform();
        SandboxPlanEnvelope plan = await _sandboxPlanner.PlanAsync(
            spec,
            new SandboxExecutionContext
            {
                HostPlatform = platform,
                ExecutionPlatform = platform,
                EnforcementLocation = SandboxEnforcementLocation.Host,
                Scope = spec.Target.Route.Scope,
            },
            cancellationToken).ConfigureAwait(false);

        var unit = HostProcessExecutionUnitProvider.Lookup(_state, spec.Target) is { Succeeded: true } found ? found.Entry : null;
        string? unitId = unit?.Resource.Id.Value;
        plan = plan with
        {
            Sandbox = unitId,
            Plan = plan.Plan with { Programs = unit is null ? [] : HostUnitPrograms.Read(unit.Spec) },
        };
        // The unit's processes share one private /tmp, and only it (see SandboxPrivateTemp).
        // Not for a process in another account's session: that account could not use a directory of this one's.
        if (spec.Isolation.Interactive.SessionAccount is null && unitId is not null && _state.PrivateTemp(unitId) is { } privateTemp)
        {
            plan = plan with
            {
                Plan = plan.Plan with
                {
                    ProviderExtensions = [.. plan.Plan.ProviderExtensions, SandboxPrivateTemp.Extension(privateTemp)],
                },
            };
        }

        PreparedSandboxCommand command = await _sandboxApplicator.ApplyAsync(
            CommandInvocation.From(
                spec.Command.FileName,
                spec.Command.Arguments,
                spec.Command.WorkingDirectory) with { Ports = spec.Ports },
            plan,
            cancellationToken).ConfigureAwait(false);

        return (spec with
        {
            Command = spec.Command with
            {
                FileName = command.FileName,
                Arguments = command.ArgumentList,
                Environment = WithCaches(spec, plan.Plan, WithHome(spec, WithPrograms(
                    MergeEnvironment(spec.Command.Environment, command.Environment), plan.Plan.Programs))),
            },
            ProviderExtensions = spec.ProviderExtensions.Concat(plan.ProviderExtensions).ToArray(),
        }, command.UseWindowsAppContainer ? plan.Plan : null, command.WindowsFilterPort);
    }

    /// <summary>On macOS programs are links in a folder that is searched first. On Linux the sandbox itself has them, on Windows its AppContainer.</summary>
    private static IReadOnlyDictionary<string, string?> WithPrograms(IReadOnlyDictionary<string, string?> environment, IReadOnlyList<SandboxProgram> programs)
    {
        if (programs.Count == 0 || !OperatingSystem.IsMacOS())
            return environment;
        string? path = environment.TryGetValue("PATH", out string? asked) ? asked : System.Environment.GetEnvironmentVariable("PATH");
        return new Dictionary<string, string?>(environment, StringComparer.Ordinal)
        {
            ["PATH"] = $"{ProgramFiles.LinksTo(programs)}:{(string.IsNullOrEmpty(path) ? "/usr/bin:/bin:/usr/sbin:/sbin" : path)}",
        };
    }

    /// <summary>
    /// The sandbox's temporary folder as the home of a process that asks for it, or whose view has no home folder. On Windows an AppContainer
    /// has its own folders already.
    /// </summary>
    private static IReadOnlyDictionary<string, string?> WithHome(ProcessInvocationSpec spec, IReadOnlyDictionary<string, string?> environment) =>
        (!spec.Command.TemporaryHome && spec.Isolation.Filesystem.RootView != FilesystemRootView.SystemOnly) || OperatingSystem.IsWindows() || environment.ContainsKey("HOME")
            ? environment
            : new Dictionary<string, string?>(environment, StringComparer.Ordinal)
            {
                ["HOME"] = environment.GetValueOrDefault("TMPDIR")?.TrimEnd('/') is { Length: > 0 } temporary ? temporary : "/tmp",
            };

    /// <summary>A place for the caches of build tools on macOS, where the home folder can only be read. What the application or the command sets stays.</summary>
    private static IReadOnlyDictionary<string, string?> WithCaches(
        ProcessInvocationSpec spec, SandboxIsolationPlan plan, IReadOnlyDictionary<string, string?> environment)
    {
        if (!OperatingSystem.IsMacOS() || SandboxPrivateTemp.Read(plan) is not { } privateTemp || environment.ContainsKey("HOME"))
            return environment;
        var given = new Dictionary<string, string?>(environment, StringComparer.Ordinal);
        foreach (var (name, value) in MacBuildCaches.Variables(
            SandboxPrivateTemp.Caches(privateTemp),
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), Ask, plan.Network.Mode is NetworkEgressMode.Unrestricted))
        {
            // npm takes its own in capital letters too.
            if (Ask(name) is null && (!name.StartsWith("npm_config_", StringComparison.Ordinal) || Ask(name.ToUpperInvariant()) is null))
                given[name] = value;
        }

        return given;

        string? Ask(string name) => environment.TryGetValue(name, out string? set) ? set ?? ""
            : !spec.Isolation.Environment.StripUnlistedVariables || spec.Isolation.Environment.AllowedVariables.Contains(name, StringComparer.Ordinal)
                ? System.Environment.GetEnvironmentVariable(name) : null;
    }

    private static IReadOnlyDictionary<string, string?> MergeEnvironment(
        IReadOnlyDictionary<string, string?> invocation,
        IReadOnlyDictionary<string, string> sandbox)
    {
        if (sandbox.Count == 0)
            return invocation;

        var merged = new Dictionary<string, string?>(invocation, StringComparer.Ordinal);
        foreach (var (key, value) in sandbox)
            merged[key] = value;

        return merged;
    }

    private static void RequirePorts(ProcessIsolationPolicy isolation)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) || isolation.Mode is not ProcessIsolationMode.Isolated)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, "Only a process in a sandbox with a network of its own can offer ports, which macOS does not have.");
    }

    public async ValueTask<Stream> ConnectAsync(TargetHandle<ExecutionUnit> unit, int port, CancellationToken cancellationToken = default)
    {
        RequireReadyUnit(unit);
        if (OperatingSystem.IsWindows())
            return await _state.Workspaces(HostProcessExecutionUnitProvider.Lookup(_state, unit).Entry!.Resource.Id.Value)
                .ConnectAsync(port, cancellationToken).ConfigureAwait(false);
        return await SandboxPorts.ConnectAsync(
            _state.PrivateTemp(HostProcessExecutionUnitProvider.Lookup(_state, unit).Entry!.Resource.Id.Value)!, port, cancellationToken).ConfigureAwait(false);
    }

    private void RequireReadyUnit(TargetHandle<ExecutionUnit> unit)
    {
        ProviderLedgerLookup<
            ProviderResourceEntry<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus>> lookup =
            HostProcessExecutionUnitProvider.Lookup(_state, unit);
        if (!lookup.Succeeded ||
            lookup.Entry!.Status.UnitPhase is not (
                ExecutionUnitPhase.Ready or
                ExecutionUnitPhase.Running))
        {
            throw new InvalidOperationException(
                lookup.Diagnostic?.Message ??
                "The Host Process execution unit is not ready.");
        }
    }

    public ValueTask SignalAsync(
        TargetHandle<ProcessInvocation> process,
        ProcessSignal signal,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Signal by target handle is not available for ephemeral Host Process handles.");

    public ValueTask ResizeTerminalAsync(
        TargetHandle<ProcessInvocation> process,
        TerminalSpec size,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Terminal resize by target handle is not available for ephemeral Host Process handles.");

    public ValueTask<ProcessInvocationResult> WaitAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Wait by target handle is not available for ephemeral Host Process handles.");

    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        TargetHandle<ProcessInvocation> process,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }
}

internal sealed class HostProcessInvocationHandle : IProcessInvocationHandle
{
    private readonly ProcessInvocationSpec _spec;
    private readonly IProcessOutputSink? _sink;
    private readonly Channel<ProcessOutputChunk> _output = Channel.CreateUnbounded<ProcessOutputChunk>();
    private readonly MemoryStream _stdout = new();
    private readonly MemoryStream _stderr = new();
    private readonly TaskCompletionSource<ProcessInvocationResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _captureLock = new();
    private readonly StartFailure _startFailure = new();
    private Process? _process;
    private WindowsRestrictedProcess? _restricted;
    private Task? _pump;
    private DateTimeOffset _startedAt;
    private long _stdoutObserved;
    private long _stderrObserved;
    private long _stdoutCaptured;
    private long _stderrCaptured;
    private bool _stdoutTruncated;
    private bool _stderrTruncated;

    public HostProcessInvocationHandle(
        ProcessInvocationSpec spec,
        IProcessOutputSink? sink)
    {
        _spec = spec;
        _sink = sink;
        Handle = new TargetHandle<ProcessInvocation>(
            new TargetRoute
            {
                Kind = new TargetKind("host-process.process"),
                Scope = spec.Target.Route.Scope,
                ProviderId = HostProcessProviderDescriptor.ProviderId,
            },
            TargetHandleLifetime.LiveCapability,
            TargetHandleAuthority.Observe | TargetHandleAuthority.Control | TargetHandleAuthority.Read,
            ProviderGeneration: 0);
    }

    /// <summary>What a program needs to run at all, and nothing an application keeps a secret in.</summary>
    private static readonly HashSet<string> BasicVariables = OperatingSystem.IsWindows()
        ? new(StringComparer.OrdinalIgnoreCase)
        {
            "ALLUSERSPROFILE", "APPDATA", "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)", "COMSPEC", "DOTNET_ROOT", "HOMEDRIVE", "HOMEPATH", "JAVA_HOME", "LOCALAPPDATA",
            "NUMBER_OF_PROCESSORS", "OS", "PATH", "PATHEXT", "PROCESSOR_ARCHITECTURE", "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)",
            "PROGRAMW6432", "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TMP", "USERDOMAIN", "USERNAME", "USERPROFILE", "WINDIR",
        }
        : new(StringComparer.Ordinal) { "DOTNET_ROOT", "HOME", "JAVA_HOME", "LANG", "LC_ALL", "LC_CTYPE", "LOGNAME", "PATH", "SHELL", "TERM", "TMPDIR", "TZ", "USER" };

    private static readonly StringComparer VariableNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether the process has this one of the application's variables.</summary>
    private bool Has(string name) =>
        !_spec.Isolation.Environment.StripUnlistedVariables || BasicVariables.Contains(name) ||
        _spec.Isolation.Environment.AllowedVariables.Contains(name, VariableNames);

    public TargetHandle<ProcessInvocation> Handle { get; }

    public ResourceRef<ProcessInvocation>? Resource => null;

    public ProcessInvocationSpec Spec => _spec;

    private bool _inAppContainer;

    /// <summary>The unit desktop this process starts on, when the unit has one (Windows).</summary>
    internal string? SharedDesktop { get; set; }

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() && SharedDesktop is { } desktop)
        {
            await StartOnDesktopAsync(desktop, cancellationToken).ConfigureAwait(false);
            return;
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = _spec.Command.FileName,
            UseShellExecute = false,
            // Also for one that gets none: it would have the application's own, and take what the user types there.
            RedirectStandardInput = true,
            RedirectStandardOutput = _spec.Io.StandardOutput.Capture || _spec.Io.StandardOutput.Stream,
            RedirectStandardError = !_spec.Io.MergeStandardError && (_spec.Io.StandardError.Capture || _spec.Io.StandardError.Stream),
        };

        foreach (var argument in _spec.Command.Arguments)
            startInfo.ArgumentList.Add(argument);

        if (!string.IsNullOrWhiteSpace(_spec.Command.WorkingDirectory))
            startInfo.WorkingDirectory = _spec.Command.WorkingDirectory;

        foreach (string name in startInfo.Environment.Keys.Where(name => !Has(name)).ToArray())
            startInfo.Environment.Remove(name);

        foreach (var (key, value) in _spec.Command.Environment)
        {
            if (value is null)
                startInfo.Environment.Remove(key);
            else
                startInfo.Environment[key] = value;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                string name = _spec.Command.FileName;
                string program = name.AsSpan().IndexOfAny('\\', '/', ':') >= 0 ? name : ResolveWindowsExecutable(
                    name, startInfo.WorkingDirectory, null, startInfo.Environment.Where(static one => one.Value is not null)
                        .ToDictionary(static one => one.Key, static one => one.Value!, StringComparer.OrdinalIgnoreCase));
                var command = WindowsCommand(program, _spec.Command.Arguments);
                startInfo.FileName = command.Executable;
                startInfo.ArgumentList.Clear();
                startInfo.Arguments = command.Arguments;
            }
            catch (Exception error) when (error is FileNotFoundException or ArgumentException)
            {
                FailedToStart($"The program could not be started: {error.Message}");
                return;
            }
        }

        if (_spec.Io.MergeStandardError)
            startInfo.RedirectStandardError = false;

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        _process = process;
        _startedAt = DateTimeOffset.UtcNow;

        try
        {
            if (!ProcessStarter.Start(process))
                throw new InvalidOperationException(
                    "Failed to start Host Process.");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        {
            process.Dispose();
            _process = null;
            FailedToStart($"The program could not be started: '{_spec.Command.FileName}': {error.Message}");
            return;
        }
        catch
        {
            process.Dispose();
            _process = null;
            throw;
        }

        await StartPumpsAsync(process, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>It is no exception, because a program in a sandbox is found to be missing only once the sandbox runs.</summary>
    private void FailedToStart(string why)
    {
        _output.Writer.TryComplete();
        _completion.TrySetResult(CreateFailedToStartResult(why));
    }

    /// <summary>
    /// A process without confinement on the unit's desktop: what a Disabled isolation policy asks for inside a unit
    /// with a private desktop (the computer helper, which reads and drives the unit's sandboxed apps).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async ValueTask StartOnDesktopAsync(string desktop, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (Has((string)entry.Key))
                environment[(string)entry.Key] = (string)entry.Value!;
        }
        foreach (var (name, value) in _spec.Command.Environment)
        {
            if (value is null) environment.Remove(name);
            else environment[name] = value;
        }
        string workingDirectory = string.IsNullOrWhiteSpace(_spec.Command.WorkingDirectory)
            ? System.Environment.CurrentDirectory
            : Path.GetFullPath(_spec.Command.WorkingDirectory);
        string executable, commandLine;
        try
        {
            executable = Path.IsPathFullyQualified(_spec.Command.FileName)
                ? _spec.Command.FileName
                : ResolveWindowsExecutable(_spec.Command.FileName, workingDirectory, null, environment);
            (executable, commandLine) = WindowsCommandLine(executable, _spec.Command.Arguments);
        }
        catch (Exception error) when (error is FileNotFoundException or ArgumentException)
        {
            FailedToStart($"The program could not be started: {error.Message}");
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var child = WindowsRestrictedProcess.Start(null, executable, commandLine, workingDirectory, environment,
            _spec.Io.MergeStandardError, confinement: null, sharedDesktop: desktop);
        await AttachRestrictedProcessAsync(child, cancellationToken).ConfigureAwait(false);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal async ValueTask StartAppContainerAsync(SandboxIsolationPlan plan, WindowsConfinement sandbox, WindowsSandboxHome home, IReadOnlyList<string> paths,
        IReadOnlyList<string> programs, int? wayOut, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!plan.Interactive.AllowStdin && _spec.Io.StandardInput.Kind is not ProcessInputKind.None)
            throw new PlatformNotSupportedException("This Windows sandbox policy disallows standard input.");

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            string name = (string)entry.Key;
            if (Has(name))
                environment[name] = (string)entry.Value!;
        }
        foreach (var (name, value) in home.Variables())
        {
            if (!_spec.Isolation.Environment.AllowedVariables.Contains(name, VariableNames) || !environment.ContainsKey(name))
                environment[name] = value;
        }
        foreach (var (name, value) in _spec.Command.Environment)
        {
            if (value is null)
                environment.Remove(name);
            else
                environment[name] = value;
        }

        if (wayOut is { } port)
        {
            foreach (var (name, value) in ProxyVariables.At(port))
                environment[name] = value;
        }

        environment["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        if (!_spec.Command.Environment.Any(entry =>
                entry.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase) && entry.Value is null))
            environment.TryAdd("PATH", string.Join(Path.PathSeparator, System.Environment.SystemDirectory,
                environment["SystemRoot"], Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0")));
        if (!_spec.Command.Environment.Any(entry =>
                entry.Key.Equals("PATHEXT", StringComparison.OrdinalIgnoreCase) && entry.Value is null))
            environment.TryAdd("PATHEXT", ".COM;.EXE;.BAT;.CMD");
        // Without it Windows PowerShell looks through Program Files before its own folder, which takes long, and in an AppContainer it
        // then finds none of its commands. Only with both folders named does it keep the order.
        if (!_spec.Command.Environment.Any(entry =>
                entry.Key.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase) && entry.Value is null))
            environment.TryAdd("PSModulePath", string.Join(Path.PathSeparator,
                Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules"),
                Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "WindowsPowerShell", "Modules")));
        if (programs.Count > 0)
            environment["PATH"] = string.Join(Path.PathSeparator, environment.TryGetValue("PATH", out string? path) ? programs.Append(path) : programs);
        try
        {
            if (paths.Count == 0 && !string.IsNullOrWhiteSpace(_spec.Command.WorkingDirectory))
                throw new PlatformNotSupportedException("Bind the live workspace before specifying an AppContainer working directory.");

            string workspacePath = home.Temporary;
            if (paths.Count > 0)
            {
                string requested = string.IsNullOrWhiteSpace(_spec.Command.WorkingDirectory)
                    ? paths[0]
                    : Path.GetFullPath(_spec.Command.WorkingDirectory, paths[0]);
                string root = paths.FirstOrDefault(path => WindowsSandboxWorkspace.ContainsDirectory(path, requested))
                    ?? throw new UnauthorizedAccessException("The working directory is outside the bound workspaces.");
                workspacePath = WindowsSandboxWorkspace.ResolveDirectory(root, requested);
            }
            string executable = ResolveWindowsExecutable(_spec.Command.FileName, workspacePath, paths, environment, programs);
            var arguments = _spec.Command.Arguments.ToArray();
            // Windows PowerShell can initialize its provider location at the drive root inside AppContainer. In a container it starts where it
            // should, and a drive of its own costs it many seconds.
            if (sandbox is WindowsAppContainerProfile && Path.GetFileName(executable) is var executableName &&
                (executableName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
                 executableName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)) &&
                arguments.Length >= 2 && arguments[^2].Equals("-Command", StringComparison.OrdinalIgnoreCase))
            {
                string literal = workspacePath.Replace("'", "''", StringComparison.Ordinal);
                arguments[^1] = $"New-PSDrive -Name HPDWorkspace -PSProvider FileSystem -Root '{literal}' -ErrorAction Stop | Out-Null; Set-Location HPDWorkspace: -ErrorAction Stop; {arguments[^1]}";
            }
            (executable, string commandLine) = WindowsCommandLine(executable, arguments);
            cancellationToken.ThrowIfCancellationRequested();
            _inAppContainer = sandbox is WindowsAppContainerProfile;
            var child = WindowsRestrictedProcess.Start(null, executable, commandLine, workspacePath,
                environment, _spec.Io.MergeStandardError, sandbox, SharedDesktop);
            await AttachRestrictedProcessAsync(child, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is FileNotFoundException or ArgumentException)
        {
            await DisposeAsync().ConfigureAwait(false);
            FailedToStart($"The program could not be started: {error.Message}");
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string ResolveWindowsExecutable(string name, string workingDirectory,
        IReadOnlyList<string>? workspaceRoots, IReadOnlyDictionary<string, string> environment, IReadOnlyList<string>? programs = null)
    {
        if (Path.IsPathFullyQualified(name))
            return name;
        if (Path.IsPathRooted(name) || name.Contains(':'))
            throw new ArgumentException("Drive-relative and root-relative executable paths are ambiguous.", nameof(name));

        if (name.Contains('\\') || name.Contains('/'))
        {
            string candidate = Path.GetFullPath(name, workingDirectory);
            string root = workspaceRoots?.FirstOrDefault(path =>
                WindowsSandboxWorkspace.ContainsDirectory(path, candidate))
                ?? throw new UnauthorizedAccessException("The relative executable is outside the bound workspaces.");
            WindowsSandboxWorkspace.ResolveDirectory(root, Path.GetDirectoryName(candidate));
            string? resolved = FindExecutable(candidate);
            if (resolved is null)
                throw new FileNotFoundException($"'{name}' was not found.", candidate);
            if ((File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Relative executables must not be reparse points.");
            return resolved;
        }

        environment.TryGetValue("PATH", out string? pathValue);
        var directories = (programs ?? []).Append(System.Environment.SystemDirectory)
            .Concat((pathValue ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (string directory in directories)
        {
            string path = directory.Trim().Trim('"');
            if (Path.IsPathFullyQualified(path) && FindExecutable(Path.Combine(path, name)) is { } executable)
                return executable;
        }

        throw new FileNotFoundException($"'{name}' was not found in the Windows system directory or the PATH of the sandbox.", name);

        static string? FindExecutable(string candidate)
        {
            string[] endings = [".com", ".exe", ".bat", ".cmd"];
            return endings.Any(ending => candidate.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) ? File.Exists(candidate) ? candidate : null
                : endings.Select(ending => candidate + ending).FirstOrDefault(File.Exists)
                    ?? (Path.HasExtension(candidate) && File.Exists(candidate) ? candidate : null);
        }
    }

    // Windows itself would give a batch file to cmd.exe, but in a way that is denied in an AppContainer.
    private static (string Executable, string CommandLine) WindowsCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var command = WindowsCommand(executable, arguments);
        return (command.Executable, command.Arguments.Length == 0 ? QuoteWindowsArgument(command.Executable) : $"{QuoteWindowsArgument(command.Executable)} {command.Arguments}");
    }

    private static (string Executable, string Arguments) WindowsCommand(string executable, IReadOnlyList<string> arguments)
    {
        var command = HostCommand.Resolve([executable, .. arguments]);
        bool batch = command is [_, _, _, "/c", "call", ..];
        // A batch file takes an argument apart at these signs when it has no quotes.
        return (command[0], string.Join(" ", command.Skip(1).Select((argument, index) =>
            batch && index > 3 && argument.AsSpan().IndexOfAny("=,;") >= 0 ? AlwaysQuoteWindowsArgument(argument) : QuoteWindowsArgument(argument))));
    }

    internal static string QuoteWindowsArgument(string argument) =>
        argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"') ? argument : AlwaysQuoteWindowsArgument(argument);

    private static string AlwaysQuoteWindowsArgument(string argument)
    {
        var quoted = new System.Text.StringBuilder().Append('"');
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    // Takes ownership of a child prepared by the Windows launcher.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal async ValueTask AttachRestrictedProcessAsync(
        WindowsRestrictedProcess restricted, CancellationToken cancellationToken)
    {
        _restricted = restricted;
        _startedAt = DateTimeOffset.UtcNow;
        try
        {
            _process = Process.GetProcessById(restricted.ProcessId);
            await StartPumpsAsync(_process, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Stream? Stdin(Process process) => OperatingSystem.IsWindows() && _restricted is { } child
        ? child.StandardInput
        : process.StartInfo.RedirectStandardInput ? process.StandardInput.BaseStream : null;

    private ValueTask StartPumpsAsync(Process process, CancellationToken cancellationToken)
    {
        _pump = Task.Run(async () =>
        {
            try
            {
                await PumpProcessAsync(process, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _output.Writer.TryComplete(ex);
                _completion.TrySetException(ex);
            }
        }, CancellationToken.None);
        if (_spec.Io.StandardInput.Kind == ProcessInputKind.InlineBytes)
        {
            _ = GiveInputAsync(Stdin(process)!, _spec.Io.StandardInput.InlineBytes);
        }
        else if (_spec.Io.StandardInput.Kind == ProcessInputKind.None)
        {
            Stdin(process)!.Close();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Beside the wait for the program, which may end, or be ended by its time limit, before it has read all of it.</summary>
    private static async Task GiveInputAsync(Stream input, ReadOnlyMemory<byte> bytes)
    {
        await Task.Yield(); // some pipes of Windows write on the thread that asks
        try
        {
            await using (input.ConfigureAwait(false))
                await input.WriteAsync(bytes).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        if (NeverStarted)
            throw new IOException("The program did not start.");
        Stream input = Stdin(RequireProcess()) ?? throw new InvalidOperationException("Standard input is unavailable.");
        await input.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await input.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default)
    {
        if (!NeverStarted)
            Stdin(RequireProcess())?.Close();
        return ValueTask.CompletedTask;
    }

    public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Host Process signals are not implemented yet.");

    public async ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default)
    {
        if (NeverStarted)
            return;
        Process process = RequireProcess();
        if (OperatingSystem.IsWindows() && _restricted is { } child && request.Kind == StopKind.Kill)
        {
            child.StopProcessTree();
            return;
        }

        if (process.HasExited)
            return;

        if (request.Kind is StopKind.Kill)
        {
            process.Kill(entireProcessTree: _spec.Policy.StopProcessTree);
            return;
        }

        // CloseMainWindow only reaches a process with a window; on Unix a graceful stop is SIGTERM.
        TimeSpan grace = request.GracePeriod ?? _spec.Policy.Stop.GracePeriod;
        IReadOnlyList<Process> started = [];
        if (OperatingSystem.IsWindows())
        {
            // Without a window it was not told, and has no reason to end.
            if (!process.CloseMainWindow() && request.Kind is StopKind.GracefulThenKill && grace > WindowlessGrace)
                grace = WindowlessGrace;
        }
        else
        {
            // A Linux sandbox ends whole. Elsewhere what the program started would go on when the program ends first.
            if (request.Kind is StopKind.GracefulThenKill && _spec.Policy.StopProcessTree)
                started = ProcessFamily.Of(process.Id);
            _ = UnixSignals.Terminate(UnixSignals.SandboxedCommand(process.Id));
        }
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(grace, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (request.Kind is StopKind.GracefulThenKill)
            {
                if (OperatingSystem.IsWindows() && _restricted is { } restricted)
                    restricted.StopProcessTree();
                else
                    process.Kill(entireProcessTree: _spec.Policy.StopProcessTree);
            }
        }
        finally
        {
            ProcessFamily.End(started);
        }
    }

    private static readonly TimeSpan WindowlessGrace = TimeSpan.FromSeconds(1);

    public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Host Process terminal resize is not implemented yet.");

    public async ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) =>
        await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }

    public async ValueTask DisposeAsync()
    {
        if (OperatingSystem.IsWindows() && _restricted is { } child)
        {
            child.StopProcessTree();
            child.StandardInput.Dispose();
            try
            {
                if (_pump is not null)
                    await _pump.ConfigureAwait(false);
            }
            finally
            {
                child.Dispose();
                _process?.Dispose();
                _process = null;
                _restricted = null;
                DisposeAppContainer();
            }
        }
        else if (_process is { HasExited: false } process)
        {
            process.Kill(entireProcessTree: true);
        }

        // What waits for its end still uses it.
        if (_pump is { } pump)
        {
            try { await pump.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // Something it started keeps its output open.
            }
        }

        if (_process is not null)
        {
            _process.Dispose();
            _process = null;
        }

        DisposeAppContainer();
    }

    /// <summary>What only this process uses, and ends with it (Windows).</summary>
    public WindowsUnitWorkspaces? OwnContainers { get; set; }

    private void DisposeAppContainer()
    {
        try
        {
        }
        finally
        {
            OwnContainers?.Dispose();
        }
    }

    private async Task PumpProcessAsync(Process process, CancellationToken cancellationToken)
    {
        using var timeoutCts = _spec.Policy.Timeout is { } timeout
            ? new CancellationTokenSource(timeout)
            : null;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts?.Token ?? CancellationToken.None);

        Stream? output, error;
        if (OperatingSystem.IsWindows() && _restricted is { } child)
        {
            output = child.StandardOutput;
            error = child.StandardError;
        }
        else
        {
            output = process.StartInfo.RedirectStandardOutput ? process.StandardOutput.BaseStream : null;
            error = process.StartInfo.RedirectStandardError ? process.StandardError.BaseStream : null;
        }

        Task stdout = output is not null
            ? PumpOutputAsync(output, ProcessOutputStream.Stdout, _spec.Io.StandardOutput, linkedCts.Token)
            : Task.CompletedTask;
        Task stderr = error is not null
            ? PumpOutputAsync(error, ProcessOutputStream.Stderr, _spec.Io.StandardError, linkedCts.Token)
            : Task.CompletedTask;

        ProcessCompletionKind completionKind = ProcessCompletionKind.Completed;
        try
        {
            if (OperatingSystem.IsWindows() && _restricted is { } restricted)
                await restricted.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            else
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            completionKind = ReadExitCode(process) == 0 ? ProcessCompletionKind.Completed : ProcessCompletionKind.Exited;
        }
        catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true)
        {
            completionKind = ProcessCompletionKind.TimedOut;
            TryKill(process);
        }
        catch (OperationCanceledException)
        {
            completionKind = ProcessCompletionKind.Cancelled;
            if (_spec.Policy.StopOnRunCancellation)
                TryKill(process);
        }

        bool outputDrainTimedOut = !await OutputDrain.WaitAsync(Task.WhenAll(stdout, stderr), _spec.Policy.OutputDrainTimeout).ConfigureAwait(false);

        var exitedAt = DateTimeOffset.UtcNow;
        _output.Writer.TryComplete();
        _completion.TrySetResult(CreateResult(process, completionKind, exitedAt, outputDrainTimedOut));
    }

    /// <summary>
    /// Reads what a stream gives. Some pipes on Windows can only be read by a thread that waits. Those get one of their own: taken from the
    /// shared ones, a few quiet programs would keep them all, and everything else in the application would wait for more.
    /// </summary>
    private Task PumpOutputAsync(Stream stream, ProcessOutputStream streamKind, ProcessOutputSpec spec, CancellationToken cancellationToken)
    {
        bool waits = OperatingSystem.IsWindows() && stream is not (FileStream { IsAsync: true } or PipeStream { IsAsync: true });
        if (!waits)
            return PumpStreamAsync(stream, streamKind, spec, waits, cancellationToken);

        // The read itself cannot be cancelled. It ends with the program.
        return Task.Factory.StartNew(
                () => PumpStreamAsync(stream, streamKind, spec, waits, cancellationToken).GetAwaiter().GetResult(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(cancellationToken)
            .ContinueWith(static task => task.IsCanceled ? Task.CompletedTask : task,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
            .Unwrap();
    }

    /// <summary>With <paramref name="waits"/> it stays on the thread that called it.</summary>
    private async Task PumpStreamAsync(
        Stream stream,
        ProcessOutputStream streamKind,
        ProcessOutputSpec spec,
        bool waits,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        long sequence = 0;
        try
        {
            while (true)
            {
                int read = waits
                    ? stream.Read(buffer)
                    : await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                byte[] bytes = buffer.AsSpan(0, read).ToArray();
                Capture(streamKind, bytes, spec);

                if (spec.Stream)
                {
                    var chunk = new ProcessOutputChunk(
                        Handle,
                        streamKind,
                        sequence++,
                        DateTimeOffset.UtcNow,
                        bytes,
                        ProcessOutputChunkFlags.None);
                    ValueTask given = _sink is not null
                        ? _sink.OnOutputAsync(chunk, cancellationToken)
                        : _output.Writer.WriteAsync(chunk, cancellationToken);
                    if (waits)
                        given.AsTask().GetAwaiter().GetResult();
                    else
                        await given.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Capture(ProcessOutputStream stream, byte[] bytes, ProcessOutputSpec spec)
    {
        lock (_captureLock)
        {
            MemoryStream target = stream is ProcessOutputStream.Stdout ? _stdout : _stderr;
            long observed = stream is ProcessOutputStream.Stdout
                ? _stdoutObserved += bytes.Length
                : _stderrObserved += bytes.Length;
            _ = observed;
            if (stream is ProcessOutputStream.Stderr)
                _startFailure.Add(bytes);

            int max = spec.Capture ? spec.MaxCapturedBytes ?? int.MaxValue : 0;
            long captured = stream is ProcessOutputStream.Stdout ? _stdoutCaptured : _stderrCaptured;
            int canWrite = (int)Math.Max(0, Math.Min(bytes.Length, max - captured));
            if (canWrite > 0)
            {
                target.Write(bytes, 0, canWrite);
                if (stream is ProcessOutputStream.Stdout)
                    _stdoutCaptured += canWrite;
                else
                    _stderrCaptured += canWrite;
            }

            if (spec.Capture && canWrite < bytes.Length)
            {
                if (stream is ProcessOutputStream.Stdout)
                    _stdoutTruncated = true;
                else
                    _stderrTruncated = true;
            }
        }
    }

    private ProcessInvocationResult CreateFailedToStartResult(string message)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new ProcessInvocationResult
        {
            CompletionKind = ProcessCompletionKind.FailedToStart,
            StartedAt = _startedAt == default ? now : _startedAt,
            ExitedAt = now,
            Duration = TimeSpan.Zero,
            Output = CreateCapturedOutput(outputDrainTimedOut: false),
            Diagnostics =
            [
                new Condition(
                    "ProcessFailedToStart",
                    ConditionStatus.True,
                    "StartFailed",
                    message,
                    now,
                    new ResourceGeneration(0),
                    DiagnosticSeverity.Error),
            ],
        };
    }

    private int? ReadExitCode(Process process) => OperatingSystem.IsWindows() && _restricted is { } child
        ? child.ReadExitCode()
        : process.HasExited ? process.ExitCode : null;

    private ProcessInvocationResult CreateResult(
        Process process,
        ProcessCompletionKind completionKind,
        DateTimeOffset exitedAt,
        bool outputDrainTimedOut)
    {
        int? exitCode = ReadExitCode(process);
        var output = CreateCapturedOutput(outputDrainTimedOut);
        return _startFailure.Apply(new()
        {
            SystemProcessId = process.Id,
            ProviderProcessId = process.Id.ToString(),
            ExitCode = exitCode,
            CompletionKind = completionKind,
            StartedAt = _startedAt,
            ExitedAt = exitedAt,
            Duration = exitedAt - _startedAt,
            Output = output,
            Diagnostics = OperatingSystem.IsWindows() && _inAppContainer && completionKind is ProcessCompletionKind.Exited &&
                WindowsSandboxReadiness.Explain(Text(output.Stdout) + Text(output.Stderr)) is { } closed
                ? [new Condition("SandboxNotPrepared", ConditionStatus.True, "DeveloperToolsClosed", closed, exitedAt, new ResourceGeneration(0), DiagnosticSeverity.Warning)]
                : [],
        });

        static string Text(ProcessStreamOutput stream) => System.Text.Encoding.UTF8.GetString(stream.CapturedBytes.Span);
    }

    private ProcessCapturedOutput CreateCapturedOutput(bool outputDrainTimedOut)
    {
        lock (_captureLock)
        {
            return new ProcessCapturedOutput
            {
                Stdout = ToStreamOutput(_stdout, _stdoutObserved, _stdoutCaptured, _stdoutTruncated),
                Stderr = ToStreamOutput(_stderr, _stderrObserved, _stderrCaptured, _stderrTruncated),
                MergedStandardError = _spec.Io.MergeStandardError,
                OutputDrainTimedOut = outputDrainTimedOut,
                OutputDrainTimeout = _spec.Policy.OutputDrainTimeout,
            };
        }
    }

    private static ProcessStreamOutput ToStreamOutput(
        MemoryStream stream,
        long observed,
        long captured,
        bool truncated) =>
        new()
        {
            CapturedBytes = stream.ToArray(),
            BytesObserved = observed,
            BytesCaptured = captured,
            BytesDiscarded = Math.Max(0, observed - captured),
            Truncated = truncated,
        };

    private bool NeverStarted => _process is null && _completion.Task is { IsCompletedSuccessfully: true, Result.CompletionKind: ProcessCompletionKind.FailedToStart };

    private Process RequireProcess() =>
        _process ?? throw new InvalidOperationException(
            "The Host Process has not started.");

    private void TryKill(Process process)
    {
        if (OperatingSystem.IsWindows() && _restricted is { } child)
        {
            child.StopProcessTree();
            return;
        }
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}

internal static partial class UnixSignals
{
    private const int SigTerm = 15;

    /// <summary>Sends SIGTERM; false when the process is already gone.</summary>
    public static bool Terminate(int pid) => pid > 0 && kill(pid, SigTerm) == 0;

    /// <summary>
    /// The process a graceful stop should reach. Under the Linux sandbox the started process is bubblewrap, which
    /// passes no signals on; when it exits the kernel kills its PID namespace outright, so the command would never
    /// run its own TERM handling. Descend through bubblewrap (outer, then its init in the namespace) to the sandboxed
    /// command. Anything else is its own target.
    /// </summary>
    public static int SandboxedCommand(int pid)
    {
        if (!OperatingSystem.IsLinux()) return pid;
        var target = pid;
        for (var depth = 0; depth < 4 && Comm(target) == "bwrap"; depth++)
        {
            var children = Children(target);
            if (children.Count != 1) return target;
            target = children[0];
        }
        return target;
    }

    private static string? Comm(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static List<int> Children(int pid)
    {
        var children = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var candidate)) continue;
            try
            {
                // /proc/<pid>/stat: "pid (comm) state ppid ..."; comm may hold spaces and parentheses.
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                if (fields.Length > 1 && int.TryParse(fields[1], out var parent) && parent == pid) children.Add(candidate);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return children;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);
}
