namespace HPD.Environment.Containers.Docker;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Container;

internal sealed class DockerContainersProcessProvider(DockerContainersProviderState state)
    : IProcessProvider, IRetainedProcessProvider
{
    private static readonly HashSet<string> AllowedComposeOperations =
        new(StringComparer.Ordinal)
        {
            "hpdos-compose-stage",
            "hpdos-compose-images",
            "hpdos-compose-image-inspection",
            "hpdos-compose-stop",
            "hpdos-compose-recover-stopped",
            "hpdos-compose-absent",
            "hpdos-compose-remove",
            "hpdos-compose-inspect",
        };
    private static readonly ProviderResourceShape Shape = new(
        new TargetKind("process-invocation"),
        TargetRouteSegmentKind.ProcessInvocation,
        TargetHandleLifetime.LiveCapability,
        TargetHandleAuthority.Observe |
        TargetHandleAuthority.Control |
        TargetHandleAuthority.Invoke,
        new SchemaId("hpd.execution.docker-containers.process.handle.v1"));

    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, DockerContainersProcessOperation>
        _processes = new(StringComparer.Ordinal);
    private long _processSequence;

    public ProviderId ProviderId =>
        DockerContainersProviderDescriptor.ProviderId;

    public async ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();
        ProviderResourceEntry<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus> unit =
            RequireReadyUnit(spec.Target);
        DockerContainersSandboxContainer? sandboxContainer =
            state.GetSandboxContainer(unit.Resource.Id.Value);
        DockerContainersResolvedCommand command =
            sandboxContainer is null
                ? ResolveCommand(spec)
                : sandboxContainer.Rules is { } rules
                    ? ResolveSharedCommand(spec, sandboxContainer, rules)
                    : ResolveSandboxCommand(spec, sandboxContainer);
        string id =
            $"local-process-{Interlocked.Increment(ref _processSequence)}";
        ResourceMetadata<ProcessInvocation> metadata = new()
        {
            Id = new ResourceId<ProcessInvocation>(id),
            Kind = new ResourceKind("ProcessInvocation"),
            Scope = spec.Target.Route.Scope,
            Generation = new ResourceGeneration(1),
            SchemaVersion = new SchemaVersion("1"),
        };
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        var prepared = new ProcessInvocationStatus
        {
            Phase = ResourcePhase.Reconciling,
            ProcessPhase = ProcessInvocationPhase.Prepared,
            ObservedGeneration = metadata.Generation,
            LastTransitionAt = startedAt,
            StartedAt = startedAt,
            IoState = ProcessIoState.Open,
        };
        ProviderResourceEntry<
            ProcessInvocation,
            ProcessInvocationSpec,
            ProcessInvocationStatus> entry =
            state.Ledger.Upsert(metadata, spec, prepared, Shape);

        var operation = new DockerContainersProcessOperation(
            state,
            entry.Resource,
            entry.TargetHandle,
            spec,
            command,
            output,
            status => StoreStatus(entry.Resource, spec, status));
        if (!_processes.TryAdd(id, operation))
            throw new InvalidOperationException(
                "The Local process identity was already allocated.");
        try
        {
            await operation.StartAsync(cancellationToken)
                .ConfigureAwait(false);
            StoreStatus(entry.Resource, spec, operation.Status);
        }
        catch
        {
            bool cleaned =
                await operation.CleanupFailedStartAsync()
                    .ConfigureAwait(false);
            if (cleaned)
            {
                _processes.TryRemove(id, out _);
                state.Ledger.Remove<
                    ProcessInvocation,
                    ProcessInvocationSpec,
                    ProcessInvocationStatus>(entry.Resource);
                await operation.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        return operation;
    }

    public async ValueTask<ProcessInvocationResult> RunAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        await using IProcessInvocationHandle handle =
            await StartAsync(spec, output, cancellationToken)
                .ConfigureAwait(false);
        return await handle.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask SignalAsync(
        TargetHandle<ProcessInvocation> process,
        ProcessSignal signal,
        CancellationToken cancellationToken = default) =>
        Require(process).SignalAsync(signal, cancellationToken);

    public ValueTask ResizeTerminalAsync(
        TargetHandle<ProcessInvocation> process,
        TerminalSpec size,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException(
            new NotSupportedException(
                "The Local provider does not expose a host terminal."));

    public ValueTask<ProcessInvocationResult> WaitAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default) =>
        Require(process).WaitAsync(cancellationToken);

    public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default) =>
        Require(process).ReadOutputAsync(cancellationToken);

    public ValueTask<ProcessInvocationStatus> GetStatusAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Require(process).Status);
    }

    public ValueTask StopAsync(
        TargetHandle<ProcessInvocation> process,
        ProcessStopRequest request,
        CancellationToken cancellationToken = default) =>
        Require(process).StopAsync(request, cancellationToken);

    public async ValueTask ReleaseAsync(
        ResourceRef<ProcessInvocation> process,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_processes.TryRemove(process.Id.Value, out var operation))
            await operation.DisposeAsync().ConfigureAwait(false);
        state.Ledger.Remove<
            ProcessInvocation,
            ProcessInvocationSpec,
            ProcessInvocationStatus>(process);
    }

    private ProviderResourceEntry<
        ExecutionUnit,
        ExecutionUnitSpec,
        ExecutionUnitStatus> RequireReadyUnit(
            TargetHandle<ExecutionUnit> unit)
    {
        ProviderLedgerLookup<
            ProviderResourceEntry<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus>> lookup = state.Ledger.TryGet<
                    ExecutionUnit,
                    ExecutionUnitSpec,
                    ExecutionUnitStatus>(unit);
        if (!lookup.Succeeded ||
            lookup.Entry!.Status.UnitPhase is not (
                ExecutionUnitPhase.Ready or ExecutionUnitPhase.Running))
        {
            throw new InvalidOperationException(
                lookup.Diagnostic?.Message ??
                "The Local execution unit is not ready.");
        }
        return lookup.Entry!;
    }

    /// <summary>A command in a sandbox of the shared container. The unit's rules hold for it whatever it asks for.</summary>
    private DockerContainersResolvedCommand ResolveSharedCommand(
        ProcessInvocationSpec spec, DockerContainersSandboxContainer sandbox, SandboxIsolationPlan rules)
    {
        string workingDirectory = RequireValidCommand(spec, sandbox);
        if (spec.Identity is not null)
            throw new NotSupportedException("DockerContainers.SandboxIdentityUnsupported: every process of a sandbox runs as the container's user.");
        if (spec.Isolation.Mode is ProcessIsolationMode.Isolated)
        {
            var asked = SandboxIsolationCompiler.Compile(spec.Isolation);
            if (!SameLimits(asked, rules))
                throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported, "The process asks for other limits than its sandbox has. Those are set when it is opened.");
            rules = rules with { Environment = asked.Environment };
        }

        string token = Guid.NewGuid().ToString("N");
        var request = new RunInSandbox
        {
            Sandbox = sandbox.ExecutionUnitId,
            Process = token,
            Rules = rules,
            FileName = spec.Command.FileName,
            Arguments = spec.Command.Arguments,
            WorkingDirectory = workingDirectory,
            Environment = spec.Command.Environment,
        };
        return new DockerContainersResolvedCommand(
            sandbox.DockerCliPath,
            DockerContainersCli.EngineArguments(
                sandbox.EngineSocketPath,
                ["exec", "--interactive", "--workdir", "/", sandbox.ContainerId, SandboxHelperFiles.Run, SandboxHelperFiles.Socket]),
            state.WorkloadStateRoot,
            DockerConfigDirectory: null,
            IsReviewedHostCommand: true,
            Environment: EngineEnvironment(sandbox))
        {
            FirstInput = request.ToBytes(),
            StopInContainer = async (stop, cancellationToken) =>
            {
                TimeSpan? grace = stop.Kind switch
                {
                    StopKind.Kill => TimeSpan.Zero,
                    StopKind.GracefulThenKill => stop.GracePeriod ?? DefaultGrace,
                    _ => null,
                };
                await state.Shared!.RequestAsync(
                    sandbox.ContainerId, new StopInSandbox { Sandbox = sandbox.ExecutionUnitId, Process = token, Grace = grace },
                    (grace ?? TimeSpan.Zero) + TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            },
        };
    }

    private static bool SameLimits(SandboxIsolationPlan asked, SandboxIsolationPlan rules)
    {
        // Lists compare by reference, so what they hold is compared as text.
        byte[] Text(SandboxIsolationPlan plan) => JsonSerializer.SerializeToUtf8Bytes(
            rules with { Filesystem = plan.Filesystem, Network = plan.Network, UnixSockets = plan.UnixSockets, Tls = plan.Tls },
            ContainerSandboxJson.Default.SandboxIsolationPlan);
        return asked.Interactive.AllowLocalBinding == rules.Interactive.AllowLocalBinding && Text(asked).AsSpan().SequenceEqual(Text(rules));
    }

    private static Dictionary<string, string> EngineEnvironment(DockerContainersSandboxContainer container)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (container.EngineSocketPath is { } socket)
            environment["DOCKER_HOST"] = $"unix://{socket}";
        return environment;
    }

    /// <summary>Checks what every container needs of a command, and returns its working directory.</summary>
    private static string RequireValidCommand(ProcessInvocationSpec spec, DockerContainersSandboxContainer container)
    {
        if (spec.Io.Terminal is not null ||
            spec.Isolation.Interactive.AllowPty)
        {
            throw new NotSupportedException(
                "DockerContainers.SandboxPtyUnsupported: retained sandbox processes do not expose a PTY.");
        }
        if (spec.Command.FileName.Contains('\0') ||
            spec.Command.Arguments.Any(argument =>
                argument.Contains('\0')))
        {
            throw new InvalidOperationException(
                "DockerContainers.SandboxCommandInvalid: command values cannot contain NUL characters.");
        }
        string workingDirectory =
            spec.Command.WorkingDirectory ??
            container.Options.WorkingDirectory.Value;
        if (!workingDirectory.StartsWith('/') ||
            workingDirectory.Contains('\0') ||
            workingDirectory.Contains('\\'))
        {
            throw new InvalidOperationException(
                "DockerContainers.SandboxWorkingDirectoryInvalid: process working directories must be absolute container POSIX paths.");
        }
        if (spec.Command.Environment.Any(variable =>
                !IsEnvironmentName(variable.Key) ||
                variable.Value?.Contains('\0') == true))
        {
            throw new InvalidOperationException(
                "DockerContainers.SandboxEnvironmentInvalid: process environment entries require valid names and NUL-free values.");
        }
        return workingDirectory;
    }

    /// <summary>A command in a container of its own, which is its limit.</summary>
    private DockerContainersResolvedCommand ResolveSandboxCommand(
        ProcessInvocationSpec spec,
        DockerContainersSandboxContainer container)
    {
        string workingDirectory = RequireValidCommand(spec, container);
        RequireContainerLimits(spec.Isolation, container.Options);
        var arguments = new List<string>
        {
            "exec",
            "--interactive",
            "--workdir",
            workingDirectory,
        };
        if (spec.Identity is { } identity)
        {
            string? user = identity.User is null
                ? identity.Group
                : identity.Group is null
                    ? identity.User
                    : $"{identity.User}:{identity.Group}";
            if (user is not null)
            {
                arguments.Add("--user");
                arguments.Add(user);
            }
        }
        foreach ((string key, string? value) in
                 spec.Command.Environment.OrderBy(
                     pair => pair.Key,
                     StringComparer.Ordinal))
        {
            if (value is null)
                throw new NotSupportedException(
                    $"DockerContainers.SandboxEnvironmentInvalid: '{key}' cannot be taken away from a process in a container of its own.");
            arguments.Add("--env");
            arguments.Add($"{key}={value}");
        }
        arguments.Add(container.ContainerId);
        string processToken = Guid.NewGuid().ToString("N");
        arguments.Add("/bin/sh");
        arguments.Add("-c");
        arguments.Add(
            "pid_file=\"/tmp/.hpd-exec-" + processToken +
            ".pid\"; printf '%s\\n' \"$$\" > \"$pid_file\"; " +
            "exec \"$@\"");
        arguments.Add("hpd-sandbox-process");
        arguments.Add(spec.Command.FileName);
        arguments.AddRange(spec.Command.Arguments);
        return new DockerContainersResolvedCommand(
            container.DockerCliPath,
            DockerContainersCli.EngineArguments(
                container.EngineSocketPath,
                arguments),
            state.WorkloadStateRoot,
            DockerConfigDirectory: null,
            IsReviewedHostCommand: true,
            Environment: EngineEnvironment(container))
        {
            StopInContainer = (stop, cancellationToken) =>
                StopSandboxProcessAsync(container, processToken, stop, cancellationToken),
        };
    }

    private async ValueTask StopSandboxProcessAsync(
        DockerContainersSandboxContainer container,
        string processToken,
        ProcessStopRequest request,
        CancellationToken cancellationToken)
    {
        int graceTenths = Math.Clamp(
            checked((int)Math.Ceiling(
                (request.GracePeriod ??
                    TimeSpan.FromSeconds(2)).TotalSeconds * 10)),
            0,
            3000);
        string signal = request.Kind == StopKind.Kill
            ? "KILL"
            : "TERM";
        string script =
            "pid_file=\"/tmp/.hpd-exec-" + processToken +
            ".pid\"; " +
            "if [ -f \"$pid_file\" ]; then " +
            "pid=$(cat \"$pid_file\"); " +
            "kill -" + signal +
            " \"$pid\" 2>/dev/null || true; ";
        if (request.Kind == StopKind.GracefulThenKill)
        {
            script +=
                "i=0; while kill -0 \"$pid\" 2>/dev/null && [ \"$i\" -lt " +
                graceTenths.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) +
                " ]; do sleep 0.1; i=$((i+1)); done; " +
                "kill -KILL \"$pid\" 2>/dev/null || true; ";
        }
        script += "rm -f \"$pid_file\"; fi";
        _ = await DockerContainersCli.RunAsync(
                state.Options,
                container.EngineSocketPath,
                [
                    "exec",
                    container.ContainerId,
                    "/bin/sh",
                    "-c",
                    script,
                ],
                TimeSpan.FromSeconds(
                    request.Kind == StopKind.Kill
                        ? 10
                        : graceTenths / 10.0 + 10),
                cancellationToken).ConfigureAwait(false);
    }


    // Mounts and network belong to the container; a process in it cannot have others. Asking for them must not look as if
    // it worked. ProviderDefault asks for what the container has, and Disabled asks for no limits and gets those too.
    private static void RequireContainerLimits(ProcessIsolationPolicy asked, DockerContainersSandboxUnitOptions container)
    {
        if (asked.Mode is ProcessIsolationMode.ProviderDefault or ProcessIsolationMode.Disabled)
            return;
        var network = container.NetworkMode == DockerContainersSandboxNetworkMode.None
            ? NetworkEgressMode.Blocked
            : NetworkEgressMode.Unrestricted;
        string? difference =
            asked.Network.Mode != network ? $"for network access '{asked.Network.Mode}' where the container has '{network}'"
            : asked.Filesystem.Rules.Count > 0 ? "for filesystem rules of its own"
            : asked.UnixSockets.AllowAll || asked.UnixSockets.AllowedSockets.Count > 0 ? "for host sockets"
            : null;
        if (difference is not null)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"The process asks {difference}. A container's limits are set when it is created.");
    }

    private DockerContainersResolvedCommand ResolveCommand(ProcessInvocationSpec spec)
    {
        string? workingDirectory =
            ResolveWorkingDirectory(
                spec.Command.WorkingDirectory);
        bool engineOperation =
            spec.Command.FileName is "/usr/bin/docker" or
            "/hpd/container-run" ||
            spec.Command.Arguments.Any(argument =>
                argument.Contains(
                    "/run/hpd/engine/docker.sock",
                    StringComparison.Ordinal) ||
                argument.Contains(
                    "/usr/bin/docker",
                    StringComparison.Ordinal));
        if (spec.Command.FileName == "/bin/sh")
        {
            if (spec.Command.Arguments.Count < 3 ||
                spec.Command.Arguments[0] is not ("-ceu" or "-cu") ||
                !AllowedComposeOperations.Contains(
                    spec.Command.Arguments[2]) ||
                spec.Command.Arguments.Any(argument =>
                    argument.Contains('\0')))
            {
                string shellFlags = spec.Command.Arguments.Count > 0
                    ? spec.Command.Arguments[0]
                    : "missing";
                string operation = spec.Command.Arguments.Count > 2
                    ? spec.Command.Arguments[2]
                    : "missing";
                throw new InvalidOperationException(
                    "DockerContainers.HostShellRejected: provider-controlled shell invocations require an exact HPDOS Compose operation envelope " +
                    $"(flags='{shellFlags}', operation='{operation}', argumentCount={spec.Command.Arguments.Count}).");
            }
            string shellDocker = ResolveDockerCli();
            return new DockerContainersResolvedCommand(
                "/bin/sh",
                RewriteArguments(
                    spec.Command.Arguments,
                    shellDocker,
                    state.CurrentEngineSocketPath),
                workingDirectory,
                DockerConfigDirectory: null,
                IsReviewedHostCommand: false,
                Environment: new Dictionary<string, string>(
                    StringComparer.Ordinal));
        }
        if (!engineOperation)
        {
            return new DockerContainersResolvedCommand(
                ResolveReviewedHostExecutable(spec.Command.FileName),
                spec.Command.Arguments.ToArray(),
                workingDirectory,
                DockerConfigDirectory: null,
                IsReviewedHostCommand: true,
                Environment: ResolveReviewedHostEnvironment(spec));
        }

        ValidateEngineAuthority(spec);
        string docker = ResolveDockerCli();
        bool requiresComposePlugin =
            spec.Command.Arguments.Any(argument =>
                argument == "compose" ||
                argument.Contains(
                    " compose ",
                    StringComparison.Ordinal));
        string? dockerConfigDirectory = requiresComposePlugin
            ? PrepareDockerPluginConfig(ResolveDockerComposeCli())
            : null;
        string socket = state.CurrentEngineSocketPath;
        string fileName;
        IReadOnlyList<string> arguments;
        if (spec.Command.FileName == "/hpd/container-run")
        {
            fileName = docker;
            arguments = TranslateContainerRun(spec.Command.Arguments);
        }
        else if (spec.Command.FileName == "/usr/bin/docker")
        {
            fileName = docker;
            arguments = RewriteArguments(spec.Command.Arguments, docker, socket);
        }
        else
        {
            throw new InvalidOperationException(
                $"DockerContainers.ProcessCommandUnsupported: command '{spec.Command.FileName}' is not in the provider-controlled command allowlist.");
        }

        return new DockerContainersResolvedCommand(
            fileName,
            arguments,
            workingDirectory,
            dockerConfigDirectory,
            IsReviewedHostCommand: false,
            Environment: new Dictionary<string, string>(
                StringComparer.Ordinal));
    }

    private string ResolveReviewedHostExecutable(string command)
    {
        if (string.IsNullOrWhiteSpace(command) ||
            !Path.IsPathFullyQualified(command) ||
            command.Contains('\0'))
        {
            throw new InvalidOperationException(
                "DockerContainers.ReviewedExecutablePathInvalid: native executables require an absolute path.");
        }

        string candidate = ResolveFinalPath(command);
        if (!File.Exists(candidate))
        {
            throw new InvalidOperationException(
                $"DockerContainers.ReviewedExecutableMissing: executable '{candidate}' does not exist.");
        }

        string[] roots = state.Options.AllowedHostExecutableRoots
            .Where(static root => !string.IsNullOrWhiteSpace(root))
            .Select(ResolveFinalPath)
            .ToArray();
        if (!roots.Any(root => IsPathWithin(candidate, root)))
        {
            throw new InvalidOperationException(
                $"DockerContainers.ReviewedExecutableRejected: executable '{candidate}' is outside the configured reviewed roots.");
        }

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(candidate);
            if ((mode & (
                    UnixFileMode.UserExecute |
                    UnixFileMode.GroupExecute |
                    UnixFileMode.OtherExecute)) == 0)
            {
                throw new InvalidOperationException(
                    $"DockerContainers.ReviewedExecutableNotExecutable: file '{candidate}' has no execute bit.");
            }
        }
        return candidate;
    }

    private IReadOnlyDictionary<string, string> ResolveReviewedHostEnvironment(
        ProcessInvocationSpec spec)
    {
        HashSet<string> allowed = new(
            state.Options.AllowedHostEnvironmentVariables,
            StringComparer.Ordinal);
        var environment = new Dictionary<string, string>(
            StringComparer.Ordinal);
        foreach ((string key, string? value) in spec.Command.Environment)
        {
            if (!allowed.Contains(key))
            {
                throw new InvalidOperationException(
                    $"DockerContainers.ReviewedEnvironmentRejected: environment variable '{key}' is not in the configured allowlist.");
            }
            if (!IsEnvironmentName(key) ||
                value is null ||
                value.Contains('\0'))
            {
                throw new InvalidOperationException(
                    "DockerContainers.ReviewedEnvironmentInvalid: reviewed environment entries require valid non-null names and values without NUL characters.");
            }
            environment[key] = value;
        }
        return environment;
    }

    private static bool IsEnvironmentName(string value)
    {
        if (value.Length == 0 ||
            !(value[0] == '_' || char.IsAsciiLetter(value[0])))
        {
            return false;
        }
        foreach (char character in value.AsSpan(1))
        {
            if (character != '_' &&
                !char.IsAsciiLetterOrDigit(character))
            {
                return false;
            }
        }
        return true;
    }

    private static string ResolveFinalPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        try
        {
            FileSystemInfo? target =
                File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
            return target?.FullName is { Length: > 0 } final
                ? Path.GetFullPath(final)
                : fullPath;
        }
        catch (IOException)
        {
            return fullPath;
        }
        catch (UnauthorizedAccessException)
        {
            return fullPath;
        }
    }

    private static bool IsPathWithin(string candidate, string root)
    {
        string relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal);
    }

    private string? ResolveWorkingDirectory(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;
        string root = Path.GetFullPath(
            state.WorkloadStateRoot);
        string candidate = Path.GetFullPath(requested);
        string relative = Path.GetRelativePath(root, candidate);
        if (Path.IsPathRooted(relative) ||
            relative == ".." ||
            relative.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "DockerContainers.HostWorkingDirectoryRejected: provider-controlled processes must remain beneath the provider-private workload-state root.");
        }
        return candidate;
    }

    private void ValidateEngineAuthority(ProcessInvocationSpec spec)
    {
        if (spec.Isolation.AuthorityBindings.Count != 1)
        {
            throw new InvalidOperationException(
                "DockerContainers.EngineAuthorityRequired: exactly one current engine authority binding is required.");
        }
        ProviderLedgerLookup<
            ProviderResourceEntry<
                AuthorityBinding,
                AuthorityBindingSpec,
                AuthorityBindingStatus>> lookup = state.Ledger.TryGet<
                    AuthorityBinding,
                    AuthorityBindingSpec,
                    AuthorityBindingStatus>(
                        spec.Isolation.AuthorityBindings[0]);
        if (!lookup.Succeeded ||
            lookup.Entry!.Status.BindingPhase !=
                AuthorityBindingPhase.Projected ||
            !state.IsAuthorityBoundToCurrentEngine(
                lookup.Entry.Resource.Id.Value) ||
            lookup.Entry.Status.BoundAuthority?.ExpiresAt is { } expires &&
                expires <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException(
                lookup.Diagnostic?.Message ??
                "DockerContainers.EngineAuthorityStale: the engine authority binding is not current.");
        }
    }

    private IReadOnlyList<string> TranslateContainerRun(
        IReadOnlyList<string> source)
    {
        string? image = null;
        var environment = new List<string>();
        var command = new List<string>();
        for (int index = 0; index < source.Count; index++)
        {
            switch (source[index])
            {
                case "--image" when ++index < source.Count:
                    image = source[index];
                    break;
                case "--engine-socket" when ++index < source.Count:
                    break;
                case "--timeout-ms" when ++index < source.Count:
                    break;
                case "--env" when ++index < source.Count:
                    environment.Add(source[index]);
                    break;
                case "--":
                    command.AddRange(source.Skip(index + 1));
                    index = source.Count;
                    break;
                default:
                    throw new InvalidOperationException(
                        "DockerContainers.ContainerRunArgumentInvalid: the provider received an unsupported container-run argument.");
            }
        }
        if (string.IsNullOrWhiteSpace(image))
            throw new InvalidOperationException(
                "DockerContainers.ContainerImageRequired: container-run omitted its image.");
        var translated = new List<string>
        {
            "--host",
            $"unix://{state.CurrentEngineSocketPath}",
            "run",
            "--rm",
            "--network",
            "none",
        };
        foreach (string variable in environment)
        {
            translated.Add("--env");
            translated.Add(variable);
        }
        translated.Add(image);
        translated.AddRange(command);
        return translated;
    }

    private IReadOnlyList<string> RewriteArguments(
        IReadOnlyList<string> arguments,
        string docker,
        string socket) =>
        arguments.Select(argument =>
            argument.Replace(
                    "/run/hpd/engine/docker.sock",
                    socket,
                    StringComparison.Ordinal)
                .Replace(
                    "/usr/bin/docker",
                    docker,
                    StringComparison.Ordinal))
            .ToArray();

    private string ResolveDockerCli()
    {
        string[] candidates = string.IsNullOrWhiteSpace(
            state.Options.DockerCliPath)
            ?
            [
                "/usr/local/bin/docker",
                "/opt/homebrew/bin/docker",
                "/usr/bin/docker",
            ]
            : [Path.GetFullPath(state.Options.DockerCliPath)];
        return candidates.FirstOrDefault(File.Exists) ??
            throw new InvalidOperationException(
                "DockerContainers.DockerCliUnavailable: configure DockerCliPath or install the Docker CLI in a supported location.");
    }

    private string ResolveDockerComposeCli()
    {
        string[] candidates = string.IsNullOrWhiteSpace(
            state.Options.DockerComposeCliPath)
            ?
            [
                "/Applications/Docker.app/Contents/Resources/cli-plugins/docker-compose",
                "/usr/local/lib/docker/cli-plugins/docker-compose",
                "/opt/homebrew/lib/docker/cli-plugins/docker-compose",
                "/usr/libexec/docker/cli-plugins/docker-compose",
                "/usr/lib/docker/cli-plugins/docker-compose",
            ]
            : [Path.GetFullPath(state.Options.DockerComposeCliPath)];
        return candidates.FirstOrDefault(File.Exists) ??
            throw new InvalidOperationException(
                "DockerContainers.DockerComposeCliUnavailable: configure DockerComposeCliPath or install the Docker Compose CLI plugin in a supported location.");
    }

    private string PrepareDockerPluginConfig(string composeCli)
    {
        string directory = Path.Combine(
            state.WorkloadStateRoot,
            ".docker-provider");
        Directory.CreateDirectory(directory);
        string pluginDirectory =
            Path.GetDirectoryName(composeCli) ??
            throw new InvalidOperationException(
                "The Docker Compose CLI plugin path has no parent directory.");
        string configPath = Path.Combine(directory, "config.json");
        using (var stream = new FileStream(
                   configPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None))
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("cliPluginsExtraDirs");
            writer.WriteStringValue(pluginDirectory);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);
            File.SetUnixFileMode(
                configPath,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite);
        }
        return directory;
    }

    private DockerContainersProcessOperation Require(
        TargetHandle<ProcessInvocation> handle)
    {
        ProviderLedgerLookup<
            ProviderResourceEntry<
                ProcessInvocation,
                ProcessInvocationSpec,
                ProcessInvocationStatus>> lookup = state.Ledger.TryGet<
                    ProcessInvocation,
                    ProcessInvocationSpec,
                    ProcessInvocationStatus>(handle);
        if (!lookup.Succeeded ||
            !_processes.TryGetValue(
                lookup.Entry!.Resource.Id.Value,
                out DockerContainersProcessOperation? operation))
        {
            throw new InvalidOperationException(
                lookup.Diagnostic?.Message ??
                "The Local process is no longer retained.");
        }
        return operation;
    }

    private void StoreStatus(
        ResourceRef<ProcessInvocation> resource,
        ProcessInvocationSpec spec,
        ProcessInvocationStatus status)
    {
        state.Ledger.Upsert(
            new ResourceMetadata<ProcessInvocation>
            {
                Id = resource.Id,
                Kind = new ResourceKind("ProcessInvocation"),
                Scope = resource.Scope,
                Generation =
                    resource.Generation ?? new ResourceGeneration(1),
                SchemaVersion = new SchemaVersion("1"),
            },
            spec,
            status,
            Shape);
    }

    internal sealed record DockerContainersResolvedCommand(
        string FileName,
        IReadOnlyList<string> Arguments,
        string? WorkingDirectory,
        string? DockerConfigDirectory,
        bool IsReviewedHostCommand,
        IReadOnlyDictionary<string, string> Environment)
    {
        /// <summary>Goes to the standard input before what the process's owner sends.</summary>
        public ReadOnlyMemory<byte> FirstInput { get; init; }

        /// <summary>Stops the process in the container: ending the engine's command line would leave it running there.</summary>
        public Func<ProcessStopRequest, CancellationToken, ValueTask>? StopInContainer { get; init; }
    }
}

internal sealed class DockerContainersProcessOperation :
    IProcessInvocationHandle
{
    private readonly DockerContainersProviderState _state;
    private readonly DockerContainersProcessProvider.DockerContainersResolvedCommand _command;
    private readonly IProcessOutputSink? _sink;
    private readonly Action<ProcessInvocationStatus> _statusChanged;
    private readonly object _outputGate = new();
    private readonly List<ProcessOutputChunk> _chunks = [];
    // Live readers: a stdio protocol (a language server, the computer helper) reads while the process runs.
    private readonly List<ChannelWriter<ProcessOutputChunk>> _readers = [];
    private bool _outputEnded;
    private readonly MemoryStream _stdout = new();
    private readonly MemoryStream _stderr = new();
    private readonly TaskCompletionSource<ProcessInvocationResult>
        _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? _process;
    private long _sequence;
    private long _stdoutObserved;
    private long _stderrObserved;
    private int _stopRequested;
    private int _disposed;
    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(10);

    public DockerContainersProcessOperation(
        DockerContainersProviderState state,
        ResourceRef<ProcessInvocation> resource,
        TargetHandle<ProcessInvocation> handle,
        ProcessInvocationSpec spec,
        DockerContainersProcessProvider.DockerContainersResolvedCommand command,
        IProcessOutputSink? sink,
        Action<ProcessInvocationStatus> statusChanged)
    {
        _state = state;
        Resource = resource;
        Handle = handle;
        Spec = spec;
        _command = command;
        _sink = sink;
        _statusChanged = statusChanged;
        Status = new ProcessInvocationStatus
        {
            Phase = ResourcePhase.Reconciling,
            ProcessPhase = ProcessInvocationPhase.Prepared,
            ObservedGeneration =
                resource.Generation ?? new ResourceGeneration(1),
            LastTransitionAt = DateTimeOffset.UtcNow,
            StartedAt = DateTimeOffset.UtcNow,
            IoState = ProcessIoState.Open,
            Handle = handle,
        };
    }

    public TargetHandle<ProcessInvocation> Handle { get; }
    public ResourceRef<ProcessInvocation>? Resource { get; }
    public ProcessInvocationSpec Spec { get; }
    public ProcessInvocationStatus Status { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = _command.FileName,
            WorkingDirectory =
                _command.WorkingDirectory ??
                _state.WorkloadStateRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment.Clear();
        start.Environment["PATH"] =
            "/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin";
        start.Environment["HOME"] = _state.WorkloadStateRoot;
        if (_command.IsReviewedHostCommand)
        {
            foreach ((string key, string value) in _command.Environment)
                start.Environment[key] = value;
        }
        else
        {
            start.Environment["DOCKER_HOST"] =
                $"unix://{_state.CurrentEngineSocketPath}";
            if (_command.DockerConfigDirectory is { } dockerConfig)
                start.Environment["DOCKER_CONFIG"] = dockerConfig;
            if (Spec.Command.Environment.Count != 0)
            {
                throw new InvalidOperationException(
                    "DockerContainers.HostProcessEnvironmentRejected: engine operations accept only the provider's fixed PATH, HOME, DOCKER_HOST, and DOCKER_CONFIG environment.");
            }
        }
        foreach (string argument in _command.Arguments)
            start.ArgumentList.Add(argument);
        Directory.CreateDirectory(start.WorkingDirectory);

        var process = new Process
        {
            StartInfo = start,
            EnableRaisingEvents = true,
        };
        if (!process.Start())
            throw new InvalidOperationException(
                "The Local provider could not start the process.");
        _process = process;
        Status = Status with
        {
            Phase = ResourcePhase.Ready,
            ProcessPhase = ProcessInvocationPhase.Running,
            SystemProcessId = process.Id,
            ProviderProcessId =
                $"local:{process.Id}",
            LastTransitionAt = DateTimeOffset.UtcNow,
        };
        _statusChanged(Status);
        Task stdout = PumpAsync(
            process.StandardOutput.BaseStream,
            ProcessOutputStream.Stdout,
            _stdout,
            Spec.Io.StandardOutput);
        Task stderr = PumpAsync(
            process.StandardError.BaseStream,
            ProcessOutputStream.Stderr,
            _stderr,
            Spec.Io.StandardError);
        if (!_command.FirstInput.IsEmpty)
        {
            await process.StandardInput.BaseStream.WriteAsync(
                    _command.FirstInput,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        if (Spec.Io.StandardInput.Kind == ProcessInputKind.InlineBytes)
        {
            await process.StandardInput.BaseStream.WriteAsync(
                    Spec.Io.StandardInput.InlineBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            process.StandardInput.Close();
        }
        else if (Spec.Io.StandardInput.Kind == ProcessInputKind.None)
        {
            process.StandardInput.Close();
        }
        _ = CompleteAsync(process, stdout, stderr);
    }

    public async ValueTask WriteStdinAsync(
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        Process process = _process ??
            throw new InvalidOperationException("The process has not started.");
        await process.StandardInput.BaseStream.WriteAsync(
                bytes,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask CloseStdinAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _process?.StandardInput.Close();
        return ValueTask.CompletedTask;
    }

    public ValueTask SignalAsync(
        ProcessSignal signal,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(
                signal.Name,
                "kill",
                StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(
                signal.Name,
                "terminate",
                StringComparison.OrdinalIgnoreCase))
        {
            return ValueTask.FromException(
                new NotSupportedException(
                    "The Local provider supports only terminate/kill signals."));
        }
        return StopAsync(
            new ProcessStopRequest(
                string.Equals(
                    signal.Name,
                    "kill",
                    StringComparison.OrdinalIgnoreCase)
                    ? StopKind.Kill
                    : StopKind.GracefulThenKill),
            cancellationToken);
    }

    public async ValueTask StopAsync(
        ProcessStopRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _stopRequested, 1);
        if (_command.StopInContainer is { } stop)
        {
            if (_process is { HasExited: false })
                await StopInContainerAsync(stop, request, cancellationToken)
                    .ConfigureAwait(false);
            return;
        }
        Process? process = _process;
        if (process is null || process.HasExited)
            return;
        if (request.Kind != StopKind.Kill)
        {
            process.CloseMainWindow();
            TimeSpan grace =
                request.GracePeriod ?? TimeSpan.FromSeconds(2);
            using var deadline =
                new CancellationTokenSource(grace);
            try
            {
                await process.WaitForExitAsync(deadline.Token)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
            }
        }
        process.Kill(entireProcessTree: Spec.Policy.StopProcessTree);
    }

    /// <summary>Stops the process where it runs. Its command line at the engine then ends by itself.</summary>
    private async ValueTask StopInContainerAsync(
        Func<ProcessStopRequest, CancellationToken, ValueTask> stop, ProcessStopRequest request, CancellationToken cancellationToken)
    {
        Process process = _process!;
        try
        {
            await stop(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (request.Kind != StopKind.Graceful && !process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken)
                .WaitAsync(request.Kind == StopKind.Graceful ? request.GracePeriod ?? DefaultGrace : EndLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (request.Kind == StopKind.Graceful)
        {
            // It was only asked to.
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
        }
    }

    public ValueTask ResizeTerminalAsync(
        TerminalSpec size,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException(
            new NotSupportedException(
                "The Local provider does not expose a host terminal."));

    public async ValueTask<ProcessInvocationResult> WaitAsync(
        CancellationToken cancellationToken = default) =>
        await _completion.Task.WaitAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Replays the retained output, then follows new output as it arrives, until the process's output ends.
    /// </summary>
    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<ProcessOutputChunk>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        lock (_outputGate)
        {
            foreach (ProcessOutputChunk chunk in _chunks)
                channel.Writer.TryWrite(chunk);
            if (_outputEnded)
                channel.Writer.TryComplete();
            else
                _readers.Add(channel.Writer);
        }
        try
        {
            await foreach (ProcessOutputChunk chunk in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }
        finally
        {
            lock (_outputGate)
                _readers.Remove(channel.Writer);
        }
    }

    private void EndOutput()
    {
        lock (_outputGate)
        {
            _outputEnded = true;
            foreach (ChannelWriter<ProcessOutputChunk> reader in _readers)
                reader.TryComplete();
            _readers.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_process is { HasExited: false })
        {
            await StopAsync(
                    new ProcessStopRequest(StopKind.Kill),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        _process?.Dispose();
        _process = null;
        _stdout.Dispose();
        _stderr.Dispose();
    }

    internal async ValueTask<bool> CleanupFailedStartAsync()
    {
        Process? process = _process;
        if (process is null)
            return true;
        try
        {
            if (!process.HasExited && _command.StopInContainer is { } stop)
                await StopInContainerAsync(
                        stop,
                        new ProcessStopRequest(StopKind.Kill),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var deadline =
                new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(deadline.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            Status = Status with
            {
                Phase = ResourcePhase.Failed,
                ProcessPhase = ProcessInvocationPhase.Failed,
                LastTransitionAt = DateTimeOffset.UtcNow,
            };
            _statusChanged(Status);
            return false;
        }
    }

    private async Task PumpAsync(
        Stream source,
        ProcessOutputStream stream,
        MemoryStream captured,
        ProcessOutputSpec policy)
    {
        byte[] buffer = new byte[8192];
        int maximum = policy.MaxCapturedBytes ?? 1024 * 1024;
        while (true)
        {
            int read = await source.ReadAsync(buffer)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (stream == ProcessOutputStream.Stdout)
                Interlocked.Add(ref _stdoutObserved, read);
            else
                Interlocked.Add(ref _stderrObserved, read);
            int retained = Math.Min(
                read,
                Math.Max(0, maximum - checked((int)captured.Length)));
            if (retained > 0 && policy.Capture)
                captured.Write(buffer, 0, retained);
            if (policy.Stream || Spec.Io.LogPolicy.RetainOutputEvents)
            {
                var chunk = new ProcessOutputChunk(
                    Handle,
                    stream,
                    Interlocked.Increment(ref _sequence),
                    DateTimeOffset.UtcNow,
                    buffer.AsMemory(0, read).ToArray(),
                    retained < read
                        ? ProcessOutputChunkFlags.Truncated
                        : ProcessOutputChunkFlags.None);
                lock (_outputGate)
                {
                    if (_chunks.Count < 1024)
                        _chunks.Add(chunk);
                    foreach (ChannelWriter<ProcessOutputChunk> reader in _readers)
                        reader.TryWrite(chunk);
                }
                if (_sink is not null)
                    await _sink.OnOutputAsync(chunk)
                        .ConfigureAwait(false);
            }
        }
    }

    private async Task CompleteAsync(
        Process process,
        Task stdout,
        Task stderr)
    {
        ProcessCompletionKind completion;
        try
        {
            using var timeout = Spec.Policy.Timeout is { } duration
                ? new CancellationTokenSource(duration)
                : null;
            await process.WaitForExitAsync(
                    timeout?.Token ?? CancellationToken.None)
                .ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            completion = Volatile.Read(ref _stopRequested) != 0
                ? ProcessCompletionKind.Stopped
                : ProcessCompletionKind.Exited;
        }
        catch (OperationCanceledException)
        {
            completion = ProcessCompletionKind.TimedOut;
            if (_command.StopInContainer is { } stop)
            {
                try
                {
                    await StopInContainerAsync(
                            stop,
                            new ProcessStopRequest(StopKind.Kill),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // The container does not answer; its command line has ended.
                }
            }
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch
        {
            completion = ProcessCompletionKind.Faulted;
        }
        EndOutput();
        DateTimeOffset exitedAt = DateTimeOffset.UtcNow;
        int? exitCode = process.HasExited ? process.ExitCode : null;
        ProcessInvocationResult result = Result(
            completion,
            exitCode,
            exitedAt);
        Status = Status with
        {
            Phase = completion == ProcessCompletionKind.Faulted
                ? ResourcePhase.Failed
                : ResourcePhase.Ready,
            ProcessPhase = completion switch
            {
                ProcessCompletionKind.Exited =>
                    ProcessInvocationPhase.Exited,
                ProcessCompletionKind.Stopped or
                ProcessCompletionKind.Killed =>
                    ProcessInvocationPhase.Stopped,
                _ => ProcessInvocationPhase.Failed,
            },
            IoState = ProcessIoState.Closed,
            ExitedAt = exitedAt,
            Result = result,
            LastTransitionAt = exitedAt,
        };
        _statusChanged(Status);
        _completion.TrySetResult(result);
    }

    private ProcessInvocationResult Result(
        ProcessCompletionKind completion,
        int? exitCode,
        DateTimeOffset exitedAt)
    {
        byte[] stdout = _stdout.ToArray();
        byte[] stderr = _stderr.ToArray();
        return new ProcessInvocationResult
        {
            ProcessId = Resource!.Value.Id,
            SystemProcessId = _process?.Id,
            ProviderProcessId = _process is null
                ? null
                : $"local:{_process.Id}",
            ExitCode = exitCode,
            CompletionKind = completion,
            StartedAt = Status.StartedAt,
            ExitedAt = exitedAt,
            Duration = exitedAt - Status.StartedAt,
            Output = new ProcessCapturedOutput
            {
                Stdout = StreamResult(
                    stdout,
                    Interlocked.Read(ref _stdoutObserved)),
                Stderr = StreamResult(
                    stderr,
                    Interlocked.Read(ref _stderrObserved)),
                MergedStandardError = false,
                OutputDrainTimedOut = false,
                OutputDrainTimeout =
                    Spec.Policy.OutputDrainTimeout,
            },
        };
    }

    private static ProcessStreamOutput StreamResult(
        byte[] bytes,
        long observed) =>
        new()
        {
            CapturedBytes = bytes,
            BytesObserved = observed,
            BytesCaptured = bytes.Length,
            BytesDiscarded = checked(observed - bytes.Length),
            Truncated = observed > bytes.Length,
        };

}
