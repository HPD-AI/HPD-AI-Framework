namespace HPD.Environment.Virtualization.Apple.Processes;

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HPD.Environment.Virtualization.Apple.Authority;
using HPD.Environment.Virtualization.Apple.Hosts;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.Apple.Sandboxing;
using HPD.Environment.Virtualization.Apple.State;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing;
using HPD.Environment.Sandboxing.Container;
using HPD.Environment.Sandboxing.Programs;

public sealed class AppleVirtualizationProcessProvider : IProcessProvider, IRetainedProcessProvider, IProcessPortProvider
{
    /// <summary>How long one request may wait in the guest: the helper answers the next one only after it.</summary>
    private static readonly TimeSpan LongestRequest = TimeSpan.FromMilliseconds(20);

    /// <summary>How long nobody asks for output: at first, and when there has been none for a while.</summary>
    private static readonly (TimeSpan Shortest, TimeSpan Longest)
        Pauses = (TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(200)),
        PausesOfOneThatAnswers = (TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(50));

    private static readonly SchemaVersion SchemaVersion = new("v1");
    private static readonly ResourceKind ProcessKind = new("process-invocation");

    private readonly AppleVirtualizationProviderStateLedger _ledger;
    private readonly IAppleVirtualizationHelperClient _helper;
    private readonly AppleVirtualizationRuntimeHostProvider?
        _runtimeHostProvider;
    private readonly SharedSandboxGuest? _shared;
    private readonly ConcurrentDictionary<string, GuestProcess> _processes = new(StringComparer.Ordinal);
    private long _processSequence;
    private long _requestSequence;
    private long _stdinSequence;

    internal AppleVirtualizationProcessProvider(
        AppleVirtualizationProviderStateLedger ledger,
        IAppleVirtualizationHelperClient helper,
        AppleVirtualizationRuntimeHostProvider? runtimeHostProvider = null,
        SharedSandboxGuest? shared = null)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _helper = helper ?? throw new ArgumentNullException(nameof(helper));
        _runtimeHostProvider = runtimeHostProvider;
        _shared = shared;
    }

    public ProviderId ProviderId => AppleVirtualizationProviderDescriptor.ProviderId;

    public async ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        // Output that nobody gets piece by piece is read from here on, for the result. The guest keeps only the end of what nobody asks for.
        bool read = output is not null || !(spec.Io.StandardOutput.Stream || spec.Io.StandardError.Stream);
        AppleVirtualizationProcessInvocationHandle handle = await StartUnlimitedAsync(spec, cancellationToken, read).ConfigureAwait(false);
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(handle.Handle);
        if (!_processes.TryGetValue(entry.Resource.Id.Value, out GuestProcess? process))
            return handle;
        if (read && !IsTerminal(entry.Status))
            process.Delivery = DeliverAsync(entry, process, output);
        if (spec.Policy.Timeout is { } timeout)
            _ = EndAfterAsync(handle.Handle, process, timeout);
        return handle;
    }

    /// <summary>Gives the output to the one who asked for it at the start, or only notes it for the result. The process has to wait while that one does.</summary>
    private async Task DeliverAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry, GuestProcess process, IProcessOutputSink? output)
    {
        await Task.Yield();
        try
        {
            await foreach (ProcessOutputChunk chunk in ReadAsync(entry, process, CancellationToken.None).ConfigureAwait(false))
            {
                if (output is not null && ShouldStream(process.Spec.Io, chunk.Stream))
                    await output.OnOutputAsync(chunk, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // The guest cannot be asked anymore; whoever waits for the process learns that.
        }
    }

    /// <summary>Ends a process that runs for longer than it may, whether anybody waits for it or not.</summary>
    private async Task EndAfterAsync(TargetHandle<ProcessInvocation> handle, GuestProcess process, TimeSpan timeout)
    {
        try
        {
            await Task.Delay(timeout, process.Finished).ConfigureAwait(false);
            if (IsTerminal((await GetStatusAsync(handle, process.Finished).ConfigureAwait(false)).ProcessPhase))
                return;
            process.TimedOut = true;
            await TryStopForRunCancellationAsync(ResolveProcess(handle), process.Spec.Policy.Stop, ProcessCompletionKind.TimedOut, default)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            // It has ended, or the guest cannot be asked; whoever waits for the process learns that.
        }
    }

    /// <summary>A process in the guest carries the connection, because nothing on this Mac reaches into the guest's network.</summary>
    public async ValueTask<Stream> ConnectAsync(TargetHandle<ExecutionUnit> unit, int port, CancellationToken cancellationToken = default)
    {
        AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus>> lookup = _ledger.TryGetExecutionUnit(unit);
        if (!lookup.Succeeded)
            throw ProcessDiagnostics.ToException(lookup.Diagnostic, "process.connect");
        if (SandboxUnitExtension.TryRead(_ledger.TryGetExecutionUnitSpec(lookup.Entry!.Resource)) is null)
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, "Only a process in a sandbox can offer ports.");

        AppleVirtualizationProcessInvocationHandle handle = await StartUnlimitedAsync(
            new ProcessInvocationSpec
            {
                Target = unit,
                Command = new ProcessCommandSpec { FileName = SandboxPrograms.Run },
                Io = new ProcessIoSpec
                {
                    StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                    StandardOutput = new ProcessOutputSpec { Stream = true },
                    StandardError = new ProcessOutputSpec { Stream = true },
                },
            },
            cancellationToken, connection: new ConnectToSandbox { Sandbox = lookup.Entry.Resource.Id.Value, Port = port }).ConfigureAwait(false);
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(handle.Handle);
        if (entry.Status.ProcessPhase == ProcessInvocationPhase.Failed)
            throw SandboxPorts.NothingAnswers(port, reason: entry.Status.Diagnostics.LastOrDefault()?.Message);

        GuestProcess process = Process(entry);
        Interlocked.Increment(ref process.Readers);
        ReadOnlyMemory<byte> rest = default;
        var said = new StringBuilder();
        var reason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        return await SandboxPorts.AnsweredAsync(new CarriedConnection(ReadAsync, WriteAsync, CloseAsync), port, cancellationToken, reason.Task)
            .ConfigureAwait(false);

        async ValueTask<int> ReadAsync(Memory<byte> into, CancellationToken token)
        {
            while (rest.IsEmpty)
            {
                if (await NextOutputAsync(entry, process, token).ConfigureAwait(false) is not { } chunk)
                {
                    reason.TrySetResult(said.ToString());
                    return 0;
                }

                if (chunk.Stream == ProcessOutputStream.Stderr)
                    said.Append(Encoding.UTF8.GetString(chunk.Bytes.Span));
                else
                    rest = chunk.Bytes;
            }

            int size = Math.Min(rest.Length, into.Length);
            rest[..size].CopyTo(into);
            rest = rest[size..];
            return size;
        }

        async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            try
            {
                await SendStdinAsync(entry, bytes, closeAfterWrite: false, token).ConfigureAwait(false);
            }
            catch (InvalidOperationException error)
            {
                throw new IOException($"The connection to port {port} has ended.", error);
            }
        }

        async Task CloseAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                Interlocked.Decrement(ref process.Readers);
                try { await SendStdinAsync(entry, default, closeAfterWrite: true, limit.Token).ConfigureAwait(false); }
                catch (InvalidOperationException)
                {
                    // It has ended already.
                }

                await WaitAsync(handle.Handle, limit.Token).ConfigureAwait(false);
                await ReleaseAsync(entry.Resource, limit.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
            {
                // The guest is gone or does not answer, and the process with it.
            }
        }
    }

    /// <summary>Starts a process without keeping it to its time.</summary>
    /// <param name="read">Somebody reads its output from the start to the end. So the guest loses nothing of it, and the process waits for the reader.</param>
    /// <param name="connection">What the program that reaches into sandboxes is asked for instead of the command.</param>
    private async ValueTask<AppleVirtualizationProcessInvocationHandle> StartUnlimitedAsync(
        ProcessInvocationSpec spec, CancellationToken cancellationToken, bool read = false, ConnectToSandbox? connection = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus>> unitLookup =
            _ledger.TryGetExecutionUnit(spec.Target);
        if (!unitLookup.Succeeded)
        {
            throw ProcessDiagnostics.ToException(unitLookup.Diagnostic, "process.start");
        }

        AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus> unit = unitLookup.Entry!;
        ContainerSandboxRequest? sandbox = SandboxUnitExtension.TryRead(_ledger.TryGetExecutionUnitSpec(unit.Resource)) is { } options
            ? connection ?? (ContainerSandboxRequest)SandboxCommand(unit.Resource.Id.Value, options, spec)
            : null;
        string processId = "process-" + Interlocked.Increment(ref _processSequence).ToString(CultureInfo.InvariantCulture);
        ResourceMetadata<ProcessInvocation> metadata = CreateMetadata(unit.Resource.Scope, processId);

        ProcessInvocationStatus starting = new()
        {
            Phase = ResourcePhase.Reconciling,
            ObservedGeneration = metadata.Generation,
            LastTransitionAt = DateTimeOffset.UtcNow,
            ProcessPhase = ProcessInvocationPhase.Prepared,
            IoState = ProcessIoState.Open,
            StartedAt = DateTimeOffset.UtcNow,
        };

        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry =
            _ledger.UpsertProcessInvocation(metadata, starting);

        Diagnostic? precondition = ValidateStartPreconditions(
            unit,
            spec,
            out ProcessProjectionRequirement projection,
            out AppleVirtualizationProcessHostRoute? hostRoute);
        if (precondition is not null)
        {
            ProcessInvocationResult result = FailedResult(entry, spec, ProcessCompletionKind.FailedToStart, precondition);
            ProcessInvocationStatus failed = starting with
            {
                Phase = ResourcePhase.Failed,
                ProcessPhase = ProcessInvocationPhase.Failed,
                IoState = ProcessIoState.Closed,
                Result = result,
                Diagnostics = [precondition],
                ExitedAt = DateTimeOffset.UtcNow,
                LastTransitionAt = DateTimeOffset.UtcNow,
            };
            entry = _ledger.UpsertProcessInvocation(metadata, failed);
            return new AppleVirtualizationProcessInvocationHandle(this, entry.TargetHandle, entry.Resource, spec);
        }

        string? socket = sandbox is null ? null : await _shared!.EnsureAsync(hostRoute!, cancellationToken).ConfigureAwait(false);
        _processes[processId] = new GuestProcess(hostRoute!, spec, sandbox as RunInSandbox);

        AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
            Request(AppleVirtualizationHelperOperation.ProcessStart) with
            {
                ResourceKind = ProcessKind,
                ResourceId = processId,
                ResourceScope = metadata.Scope,
                ResourceGeneration = metadata.Generation,
                ProviderHandle = entry.ProviderHandle,
                ProviderGeneration = _ledger.ProviderGeneration,
                ProcessHost = hostRoute,
                ProcessStartRequest = new AppleVirtualizationProcessStartRequest
                {
                    ProcessId = processId,
                    UnitId = unit.Resource.Id.Value,
                    // A sandbox's command is in the first input of the program that carries it there.
                    Command = sandbox is null
                        ? spec.Command
                        : new ProcessCommandSpec { FileName = SandboxPrograms.Run, Arguments = [socket!], WorkingDirectory = "/" },
                    Identity = spec.Identity,
                    Limits = spec.Limits,
                    Io = spec.Io with
                    {
                        StandardInput = sandbox is null ? spec.Io.StandardInput : new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                        // What the guest takes it for: somebody may read it, or may not.
                        StandardOutput = spec.Io.StandardOutput with { Stream = !read },
                        StandardError = spec.Io.StandardError with { Stream = !read },
                    },
                    Policy = spec.Policy,
                    Isolation = sandbox is null ? spec.Isolation : ProcessIsolationPolicy.Default,
                    HoldOutput = true,
                    RequiredProjectionId = projection.ProjectionId,
                    RequiredProjectionGuestPath = projection.GuestPath,
                    RequireVerifiedProjection = projection.Required,
                },
            },
            cancellationToken).ConfigureAwait(false);

        if (response.ResponseStatus == AppleVirtualizationHelperResponseStatus.Error)
        {
            Diagnostic diagnostic = ProcessDiagnostics.ToDiagnostic(response.Error, "process.start");
            if (diagnostic.Code.Value ==
                "AppleVirtualization.ProcessResponseIdentityMismatch")
            {
                await RefreshAssignedHostObservationAsync(
                        unit,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            ProcessInvocationResult result = FailedResult(entry, spec, ProcessCompletionKind.FailedToStart, diagnostic);
            ProcessInvocationStatus failed = starting with
            {
                Phase = ResourcePhase.Failed,
                ProcessPhase = ProcessInvocationPhase.Failed,
                Result = result,
                Diagnostics = [diagnostic],
                ExitedAt = DateTimeOffset.UtcNow,
            };
            entry = _ledger.UpsertProcessInvocation(metadata, failed);
            return new AppleVirtualizationProcessInvocationHandle(this, entry.TargetHandle, entry.Resource, spec);
        }

        AppleVirtualizationProcessStatusResponse? status = response.ProcessStatusResponse;
        ProcessInvocationStatus running = starting with
        {
            Phase = ResourcePhase.Ready,
            ProcessPhase = status?.ProcessPhase is ProcessInvocationPhase.Unknown or null
                ? ProcessInvocationPhase.Running
                : status.ProcessPhase,
            IoState = status?.IoState is ProcessIoState.Unknown or null ? ProcessIoState.Open : status.IoState,
            ProviderProcessId = status?.ProviderProcessId,
            SystemProcessId = status?.SystemProcessId,
            Conditions = status?.Conditions ?? Array.Empty<Condition>(),
        };

        entry = _ledger.UpsertProcessInvocation(metadata, running);
        _ledger.AttachProcessToExecutionUnit(unit.Resource, entry.Resource);

        ReadOnlyMemory<byte> inline = spec.Io.StandardInput.Kind == ProcessInputKind.InlineBytes ? spec.Io.StandardInput.InlineBytes : default;
        if (sandbox is not null)
        {
            byte[] first = [.. sandbox.ToBytes(), .. inline.Span];
            await SendStdinAsync(
                    entry, first, closeAfterWrite: spec.Io.StandardInput.Kind is ProcessInputKind.None or ProcessInputKind.InlineBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (spec.Io.StandardInput.Kind == ProcessInputKind.InlineBytes)
        {
            await SendStdinAsync(entry, inline, closeAfterWrite: true, cancellationToken).ConfigureAwait(false);
        }

        return new AppleVirtualizationProcessInvocationHandle(this, entry.TargetHandle, entry.Resource, spec);
    }

    private async ValueTask RefreshAssignedHostObservationAsync(
        AppleVirtualizationLedgerEntry<ExecutionUnit,
            ExecutionUnitStatus> unit,
        CancellationToken cancellationToken)
    {
        if (_runtimeHostProvider is null ||
            unit.Status.AssignedHost is not { } assignedHost)
            return;

        AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<
            RuntimeHost, RuntimeHostStatus>> hostLookup =
            _ledger.TryGetRuntimeHost(assignedHost);
        if (!hostLookup.Succeeded)
            return;

        await _runtimeHostProvider.GetStatusAsync(
                hostLookup.Entry!.TargetHandle,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>What a sandbox's process is asked to be. Throws for one that its sandbox cannot start.</summary>
    private RunInSandbox SandboxCommand(string unit, SandboxUnitOptions options, ProcessInvocationSpec spec)
    {
        if (_shared is null)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"Sandboxes in a guest need the guest of an {nameof(AppleVirtualizationEnvironment)}.");
        if (spec.Io.Terminal is not null || spec.Isolation.Interactive.AllowPty)
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, "A process of a sandbox in a guest cannot have a terminal.");
        if (spec.Identity is not null)
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, "Every process of a sandbox runs as the same user of the guest.");
        if (spec.Command.FileName.Contains('\0') || spec.Command.Arguments.Any(argument => argument.Contains('\0')))
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "A command cannot contain NUL characters.");
        string directory = spec.Command.WorkingDirectory ?? options.WorkingDirectory;
        if (!directory.StartsWith('/') || directory.Contains('\0') || directory.Contains('\\'))
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"'{directory}' is not a full path in the guest.");
        if (spec.Command.Environment.Any(variable =>
                variable.Key.Length == 0 || variable.Key.Contains('=') || variable.Key.Contains('\0') || variable.Value?.Contains('\0') == true))
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "An environment variable needs a name, and neither it nor its value a NUL character.");
        return new RunInSandbox
        {
            Sandbox = unit,
            Process = Guid.NewGuid().ToString("N"),
            Rules = SandboxRules.ForProcess(
                options.Rules, spec.Isolation.Mode is ProcessIsolationMode.Isolated ? SandboxIsolationCompiler.Compile(spec.Isolation) : null),
            FileName = spec.Command.FileName,
            Arguments = spec.Command.Arguments,
            WorkingDirectory = directory,
            Ports = spec.Ports,
            Environment = spec.Command.Environment,
        };
    }

    public async ValueTask<ProcessInvocationResult> RunAsync(
        ProcessInvocationSpec spec,
        IProcessOutputSink? output = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        AppleVirtualizationProcessInvocationHandle? handle = null;
        try
        {
            handle = await StartUnlimitedAsync(spec, cancellationToken, read: true).ConfigureAwait(false);

            if (TryGetStoredResult(handle.Handle, out ProcessInvocationResult? stored))
            {
                return stored;
            }

            // The time is that of the whole run, and most of it passes while the output is read.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (spec.Policy.Timeout is { } timeout)
                limit.CancelAfter(timeout);
            await foreach (ProcessOutputChunk chunk in ReadOutputAsync(handle.Handle, limit.Token).ConfigureAwait(false))
            {
                if (output is not null && ShouldStream(spec.Io, chunk.Stream))
                {
                    await output.OnOutputAsync(chunk, limit.Token).ConfigureAwait(false);
                }
            }

            return await WaitAsync(handle.Handle, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handle is not null)
        {
            AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(handle.Handle);
            ProcessCompletionKind completionKind = cancellationToken.IsCancellationRequested
                ? ProcessCompletionKind.Cancelled
                : ProcessCompletionKind.TimedOut;
            Diagnostic diagnostic = completionKind == ProcessCompletionKind.Cancelled
                ? ProcessDiagnostics.RunCancelled(entry.Resource.Id.Value)
                : ProcessDiagnostics.RunTimedOut(entry.Resource.Id.Value, spec.Policy.Timeout);

            if (spec.Policy.StopOnRunCancellation)
            {
                await TryStopForRunCancellationAsync(entry, spec.Policy.Stop, completionKind, cancellationToken).ConfigureAwait(false);
            }

            ProcessInvocationResult result = FailedResult(entry, spec, completionKind, diagnostic);
            if (Process(entry).Capture is { HasEvents: true } capture)
                result = result with { Output = capture.ToOutput(outputDrainTimedOut: false) };
            Update(entry, entry.Status with
            {
                Phase = ResourcePhase.Ready,
                ProcessPhase = ProcessInvocationPhase.Stopped,
                IoState = ProcessIoState.Closed,
                Result = result,
                Diagnostics = AppendDiagnostic(entry.Status.Diagnostics, diagnostic),
                ExitedAt = result.ExitedAt,
                LastTransitionAt = DateTimeOffset.UtcNow,
            });
            return result;
        }
        finally
        {
            if (handle is not null)
                await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask SignalAsync(
        TargetHandle<ProcessInvocation> process,
        ProcessSignal signal,
        CancellationToken cancellationToken = default)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        if (IsTerminal(entry.Status))
        {
            throw ProcessDiagnostics.ToException(ProcessDiagnostics.AlreadyExited(entry.Resource.Id.Value, "process.signal"));
        }

        if (Process(entry).Sandbox is not null)
        {
            StopKind kind = signal.Name.ToUpperInvariant() switch
            {
                "KILL" or "SIGKILL" => StopKind.Kill,
                "TERMINATE" or "TERM" or "SIGTERM" => StopKind.Graceful,
                _ => throw new NotSupportedException("A process of a sandbox can only be asked to end or be ended."),
            };
            await StopInSandboxAsync(entry, kind, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
            Request(AppleVirtualizationHelperOperation.ProcessSignal) with
            {
                ResourceKind = ProcessKind,
                ResourceId = entry.Resource.Id.Value,
                ResourceScope = entry.Resource.Scope,
                ResourceGeneration = entry.Resource.Generation,
                ProviderHandle = entry.ProviderHandle,
                ProviderGeneration = _ledger.ProviderGeneration,
                ProcessHost = Route(entry),
                ProcessSignalRequest = new AppleVirtualizationProcessSignalRequest(entry.Resource.Id.Value, signal),
            },
            cancellationToken).ConfigureAwait(false);

        if (TryHandleHelperError(entry, response, "process.signal", out Diagnostic? diagnostic))
        {
            throw ProcessDiagnostics.ToException(diagnostic);
        }
    }

    public ValueTask ResizeTerminalAsync(
        TargetHandle<ProcessInvocation> process,
        TerminalSpec size,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = ResolveProcess(process);
        throw ProcessDiagnostics.UnsupportedResize();
    }

    public async ValueTask<ProcessInvocationResult> WaitAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        if (entry.Status.Result is { } stored &&
            entry.Status.ProcessPhase is ProcessInvocationPhase.Failed or ProcessInvocationPhase.Exited or ProcessInvocationPhase.Stopped)
        {
            return stored;
        }

        GuestProcess guestProcess = Process(entry);
        AppleVirtualizationHelperEnvelope response;
        for (var pause = new GuestProcessRequests.Pause(); ; await pause.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            response = await _helper.SendAsync(
                Request(AppleVirtualizationHelperOperation.ProcessWait) with
                {
                    ResourceKind = ProcessKind,
                    ResourceId = entry.Resource.Id.Value,
                    ResourceScope = entry.Resource.Scope,
                    ResourceGeneration = entry.Resource.Generation,
                    ProviderHandle = entry.ProviderHandle,
                    ProviderGeneration = _ledger.ProviderGeneration,
                    ProcessHost = Route(entry),
                    ProcessLifecycleRequest = new AppleVirtualizationProcessLifecycleRequest
                    {
                        ProcessId = entry.Resource.Id.Value,
                        Timeout = LongestRequest,
                    },
                },
                cancellationToken).ConfigureAwait(false);

            if (response.ResponseStatus !=
                    AppleVirtualizationHelperResponseStatus.Error)
            {
                break;
            }

            Diagnostic diagnostic = ProcessDiagnostics.ToDiagnostic(
                response.Error,
                "process.wait");
            // An answer that was lost can be asked for again.
            if (diagnostic.Code.Value == "AppleVirtualization.GuestAgentProcessReadFailed")
            {
                continue;
            }

            if (diagnostic.Code.Value == "AppleVirtualization.GuestAgentProcessWaitTimeout")
            {
                // It may be waiting for someone to take its output, and nobody else does.
                if (guestProcess.Readers == 0)
                    await TakeOutputAsync(entry, guestProcess, cancellationToken).ConfigureAwait(false);
                continue;
            }

            ProcessCompletionKind completionKind = CompletionKindFromHelperError(diagnostic);
            ProcessInvocationResult failed = FailedResult(entry, null, completionKind, diagnostic);
            Update(entry, entry.Status with
            {
                Phase = completionKind == ProcessCompletionKind.Faulted ? ResourcePhase.Failed : ResourcePhase.Ready,
                ProcessPhase = CompletionToPhase(completionKind, null),
                IoState = ProcessIoState.Closed,
                Result = failed,
                Diagnostics = AppendDiagnostic(entry.Status.Diagnostics, diagnostic),
                ExitedAt = DateTimeOffset.UtcNow,
            });
            return failed;
        }

        AppleVirtualizationProcessStatusResponse? status = response.ProcessStatusResponse;
        ProcessInvocationResult result = status?.Result ?? CompletedResult(entry, status);
        // The result holds only the beginning of a long output, and nothing of one that is not kept. Why a program did not start is in there.
        if (guestProcess.Capture.HasEvents || result.ExitCode is 126 or 127 && !guestProcess.Spec.Io.StandardError.Capture || result.Output.Stdout.Truncated || result.Output.Stderr.Truncated)
        {
            long ended = System.Environment.TickCount64;
            while (!guestProcess.OutputEnded &&
                System.Environment.TickCount64 - ended <= guestProcess.Spec.Policy.OutputDrainTimeout.TotalMilliseconds)
                await TakeOutputAsync(entry, guestProcess, cancellationToken).ConfigureAwait(false);
        }

        if (guestProcess.Delivery is { } delivery)
        {
            // It may pause, because nothing came for a while.
            if (guestProcess.Wrote.CurrentCount == 0)
                guestProcess.Wrote.Release();
            try { await delivery.WaitAsync(guestProcess.Spec.Policy.OutputDrainTimeout, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // The one who asked for the output does not take it.
            }
        }

        StartFailure notStarted = guestProcess.Capture.StartFailure;
        if (!guestProcess.Capture.HasEvents)
            notStarted.Add(result.Output.Stderr.CapturedBytes.Span);

        guestProcess.Finish();
        if (guestProcess.TimedOut)
        {
            result = result with
            {
                CompletionKind = ProcessCompletionKind.TimedOut,
                ExitCode = null,
            };
        }

        result = result with
        {
            Output = guestProcess.Capture.HasEvents
                ? guestProcess.Capture.ToOutput(result.Output.OutputDrainTimedOut || !guestProcess.OutputEnded)
                : BoundStoredOutput(result.Output, guestProcess.Spec.Io),
        };
        if (result.CompletionKind is ProcessCompletionKind.Exited && notStarted.Read(result.ExitCode) is { } why)
            result = StartFailure.Of(result, why);
        ProcessInvocationPhase phase = CompletionToPhase(result.CompletionKind, status?.ProcessPhase);
        ResourcePhase resourcePhase = phase == ProcessInvocationPhase.Failed ? ResourcePhase.Failed : ResourcePhase.Ready;

        Update(entry, entry.Status with
        {
            Phase = resourcePhase,
            ProcessPhase = phase,
            IoState = status?.IoState ?? ProcessIoState.Closed,
            ProviderProcessId = status?.ProviderProcessId ?? result.ProviderProcessId ?? entry.Status.ProviderProcessId,
            SystemProcessId = status?.SystemProcessId ?? result.SystemProcessId ?? entry.Status.SystemProcessId,
            Result = result,
            Conditions = status?.Conditions ?? entry.Status.Conditions,
            ExitedAt = result.ExitedAt ?? DateTimeOffset.UtcNow,
            LastTransitionAt = DateTimeOffset.UtcNow,
        });

        return result;
    }

    private bool TryGetStoredResult(
        TargetHandle<ProcessInvocation> handle,
        [NotNullWhen(true)] out ProcessInvocationResult? result)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(handle);
        result = entry.Status.Result;
        return result is not null &&
            entry.Status.ProcessPhase is ProcessInvocationPhase.Failed or ProcessInvocationPhase.Exited or ProcessInvocationPhase.Stopped;
    }

    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        TargetHandle<ProcessInvocation> process,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        GuestProcess guestProcess = Process(entry);
        if (guestProcess.Delivery is { } delivery)
        {
            await delivery.WaitAsync(cancellationToken).ConfigureAwait(false);
            yield break;
        }

        await foreach (ProcessOutputChunk chunk in ReadAsync(entry, guestProcess, cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }

    private async IAsyncEnumerable<ProcessOutputChunk> ReadAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        GuestProcess process,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref process.Readers);
        try
        {
            while (await NextOutputAsync(entry, process, cancellationToken).ConfigureAwait(false) is { } chunk)
                yield return chunk;
        }
        finally
        {
            Interlocked.Decrement(ref process.Readers);
        }
    }

    /// <summary>Waits for the next piece of output, or for the end of it: null.</summary>
    private async ValueTask<ProcessOutputChunk?> NextOutputAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry, GuestProcess process, CancellationToken cancellationToken)
    {
        (TimeSpan shortest, TimeSpan longest) = process.Spec.Io.StandardInput.Kind == ProcessInputKind.Stream ? PausesOfOneThatAnswers : Pauses;
        TimeSpan pause = shortest;
        while (true)
        {
            // In this order: the last piece is there before the end is.
            bool ended = process.OutputEnded;
            if (process.Unread.TryDequeue(out ProcessOutputChunk chunk))
                return chunk;
            if (ended)
                return null;
            await TakeOutputAsync(entry, process, cancellationToken).ConfigureAwait(false);
            if (!process.Unread.IsEmpty || process.OutputEnded)
                continue;
            // Whoever has just written usually waits for an answer.
            pause = await process.Wrote.WaitAsync(pause, cancellationToken).ConfigureAwait(false) ? shortest
                : pause * 1.5 < longest ? pause * 1.5 : longest;
        }
    }

    /// <summary>Takes the next piece of output from the guest, which then forgets it.</summary>
    private async ValueTask TakeOutputAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        GuestProcess process,
        CancellationToken cancellationToken)
    {
        await process.Output.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (process.OutputEnded)
                return;
            AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
                Request(AppleVirtualizationHelperOperation.ProcessReadOutput) with
                {
                    ResourceKind = ProcessKind,
                    ResourceId = entry.Resource.Id.Value,
                    ResourceScope = entry.Resource.Scope,
                    ResourceGeneration = entry.Resource.Generation,
                    ProviderHandle = entry.ProviderHandle,
                    ProviderGeneration = _ledger.ProviderGeneration,
                    ProcessHost = process.Route,
                    ProcessLifecycleRequest = new AppleVirtualizationProcessLifecycleRequest
                    {
                        ProcessId = entry.Resource.Id.Value,
                        AfterOutputSequence = process.LastSequence,
                    },
                },
                cancellationToken).ConfigureAwait(false);

            ThrowIfHelperError(response, "process.readOutput");
            if (TryCreateOutputChunk(entry, response.ProcessOutputEvent, out ProcessOutputChunk chunk))
            {
                process.LastSequence = chunk.Sequence;
                process.Unread.Enqueue(process.Capture.Record(chunk));
                process.OutputEnded = (chunk.Flags & ProcessOutputChunkFlags.Final) != 0;
            }
            else
            {
                process.OutputEnded = response.ProcessStatusResponse is not { } status || IsTerminal(status.ProcessPhase);
            }
        }
        finally
        {
            process.Output.Release();
        }
    }

    internal async ValueTask WriteStdinAsync(
        TargetHandle<ProcessInvocation> process,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        await SendStdinAsync(entry, bytes, closeAfterWrite: false, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask CloseStdinAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        await SendStdinAsync(entry, ReadOnlyMemory<byte>.Empty, closeAfterWrite: true, cancellationToken).ConfigureAwait(false);
        Update(entry, entry.Status with
        {
            IoState = ProcessIoState.InputClosed,
            LastTransitionAt = DateTimeOffset.UtcNow,
        });
    }

    public async ValueTask<ProcessInvocationStatus> GetStatusAsync(
        TargetHandle<ProcessInvocation> process,
        CancellationToken cancellationToken = default)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry =
            ResolveProcess(process);
        if (entry.Status.Result is not null &&
            IsTerminal(entry.Status.ProcessPhase))
        {
            return entry.Status;
        }
        AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
            Request(AppleVirtualizationHelperOperation.ProcessStatus) with
            {
                ResourceKind = ProcessKind,
                ResourceId = entry.Resource.Id.Value,
                ResourceScope = entry.Resource.Scope,
                ResourceGeneration = entry.Resource.Generation,
                ProviderHandle = entry.ProviderHandle,
                ProviderGeneration = _ledger.ProviderGeneration,
                ProcessHost = Route(entry),
                ProcessLifecycleRequest = new AppleVirtualizationProcessLifecycleRequest
                {
                    ProcessId = entry.Resource.Id.Value,
                },
            },
            cancellationToken).ConfigureAwait(false);
        ThrowIfHelperError(response, "process.status");
        AppleVirtualizationProcessStatusResponse status = response.ProcessStatusResponse ??
            throw ProcessDiagnostics.ToException(new Diagnostic
            {
                Code = new DiagnosticCode("AppleVirtualization.ProcessStatusMalformed"),
                Message = "The helper returned no process status.",
                Severity = DiagnosticSeverity.Error,
            });
        ValidateObservedIdentity(entry, response, status);

        if (IsTerminal(status.ProcessPhase))
        {
            // It alone knows the whole result: what the guest reports here holds only the beginning of a long output.
            await WaitAsync(process, cancellationToken).ConfigureAwait(false);
            return ResolveProcess(process).Status;
        }

        ProcessInvocationStatus observed = entry.Status with
        {
            Phase = ResourcePhase.Ready,
            ProcessPhase = status.ProcessPhase,
            IoState = status.IoState,
            ProviderProcessId = status.ProviderProcessId,
            SystemProcessId = status.SystemProcessId,
            Conditions = status.Conditions,
            LastTransitionAt = DateTimeOffset.UtcNow,
        };
        Update(entry, observed);
        return observed;
    }

    public async ValueTask StopAsync(
        TargetHandle<ProcessInvocation> process,
        ProcessStopRequest request,
        CancellationToken cancellationToken)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry = ResolveProcess(process);
        if (IsTerminal(entry.Status))
        {
            return;
        }

        if (await StopInSandboxAsync(entry, request.Kind, request.GracePeriod, cancellationToken).ConfigureAwait(false))
        {
            Update(entry, entry.Status with { ProcessPhase = ProcessInvocationPhase.Stopping, LastTransitionAt = DateTimeOffset.UtcNow });
            return;
        }

        AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
            Request(AppleVirtualizationHelperOperation.ProcessStop) with
            {
                ResourceKind = ProcessKind,
                ResourceId = entry.Resource.Id.Value,
                ResourceScope = entry.Resource.Scope,
                ResourceGeneration = entry.Resource.Generation,
                ProviderHandle = entry.ProviderHandle,
                ProviderGeneration = _ledger.ProviderGeneration,
                ProcessHost = Route(entry),
                ProcessStopRequest = new AppleVirtualizationProcessStopRequest(
                    entry.Resource.Id.Value,
                    request.Kind,
                    request.GracePeriod,
                    request.Reason),
            },
            cancellationToken).ConfigureAwait(false);

        if (TryHandleHelperError(entry, response, "process.stop", out Diagnostic? diagnostic))
        {
            throw ProcessDiagnostics.ToException(diagnostic);
        }

        ProcessInvocationResult? result = response.ProcessStatusResponse?.Result;
        Update(entry, entry.Status with
        {
            Phase = ResourcePhase.Ready,
            ProcessPhase = result is not null
                ? CompletionToPhase(result.CompletionKind, response.ProcessStatusResponse?.ProcessPhase)
                : response.ProcessStatusResponse?.ProcessPhase ?? ProcessInvocationPhase.Stopping,
            IoState = response.ProcessStatusResponse?.IoState ?? entry.Status.IoState,
            Result = result ?? entry.Status.Result,
            ExitedAt = result?.ExitedAt ?? entry.Status.ExitedAt,
            LastTransitionAt = DateTimeOffset.UtcNow,
        });
    }

    public ValueTask ReleaseAsync(
        ResourceRef<ProcessInvocation> process,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus>> lookup =
            _ledger.TryGetProcessInvocation(process);
        if (!lookup.Succeeded)
        {
            throw ProcessDiagnostics.ToException(lookup.Diagnostic, "process.release");
        }
        if (!IsTerminal(lookup.Entry!.Status))
        {
            throw ProcessDiagnostics.ToException(
                ProcessDiagnostics.AlreadyExited(process.Id.Value, "process.release") with
                {
                    Code = new DiagnosticCode("AppleVirtualization.ProcessStillRunning"),
                    Message = $"Process '{process.Id.Value}' must stop before its retained resource can be released.",
                });
        }
        if (_processes.TryRemove(process.Id.Value, out GuestProcess? released))
        {
            released.Finish();
        }

        _ledger.RemoveProcessInvocation(process);
        return ValueTask.CompletedTask;
    }

    /// <summary>For the one who started a process and needs it no more.</summary>
    internal async ValueTask EndAsync(TargetHandle<ProcessInvocation> handle, ResourceRef<ProcessInvocation> process)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (!_ledger.TryGetProcessInvocation(process).Succeeded)
                return;
            if (!IsTerminal(ResolveProcess(handle).Status))
            {
                await StopAsync(handle, new ProcessStopRequest(StopKind.Kill), limit.Token).ConfigureAwait(false);
                await WaitAsync(handle, limit.Token).ConfigureAwait(false);
            }

            await ReleaseAsync(process, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            // The guest cannot be asked anymore, or does not answer. The process ends with it.
        }
    }

    private async ValueTask SendStdinAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        ReadOnlyMemory<byte> bytes,
        bool closeAfterWrite,
        CancellationToken cancellationToken)
    {
        if (IsTerminal(entry.Status))
        {
            throw ProcessDiagnostics.ToException(ProcessDiagnostics.AlreadyExited(entry.Resource.Id.Value, "process.stdin"));
        }

        AppleVirtualizationHelperOperation operation = closeAfterWrite && bytes.IsEmpty
            ? AppleVirtualizationHelperOperation.ProcessCloseStdin
            : AppleVirtualizationHelperOperation.ProcessStdin;
        AppleVirtualizationHelperEnvelope response = await GuestProcessRequests.SendInputAsync(bytes, closeAfterWrite, (piece, close, token) => _helper.SendAsync(
            Request(operation) with
            {
                ResourceKind = ProcessKind,
                ResourceId = entry.Resource.Id.Value,
                ResourceScope = entry.Resource.Scope,
                ResourceGeneration = entry.Resource.Generation,
                ProviderHandle = entry.ProviderHandle,
                ProviderGeneration = _ledger.ProviderGeneration,
                ProcessHost = Process(entry).Route,
                ProcessStdinRequest = new AppleVirtualizationProcessStdinRequest
                {
                    ProcessId = entry.Resource.Id.Value,
                    Bytes = piece,
                    CloseAfterWrite = close,
                    Sequence = Interlocked.Increment(ref _stdinSequence),
                },
            }, token), cancellationToken).ConfigureAwait(false);

        if (TryHandleHelperError(entry, response, AppleVirtualizationHelperOperationNames.ToWireName(operation), out Diagnostic? diagnostic))
        {
            throw ProcessDiagnostics.ToException(diagnostic);
        }

        if (Process(entry).Wrote is { CurrentCount: 0 } wrote)
            wrote.Release();
    }

    private async ValueTask TryStopForRunCancellationAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        StopPolicy policy,
        ProcessCompletionKind completionKind,
        CancellationToken cancellationToken)
    {
        if (IsTerminal(entry.Status))
        {
            return;
        }

        _ = cancellationToken;
        using CancellationTokenSource stopCts = new(policy.GracePeriod + TimeSpan.FromSeconds(5));
        try
        {
            if (await StopInSandboxAsync(entry, policy.Kind, policy.GracePeriod, stopCts.Token).ConfigureAwait(false))
                return;
            AppleVirtualizationHelperEnvelope response = await _helper.SendAsync(
                Request(AppleVirtualizationHelperOperation.ProcessStop) with
                {
                    ResourceKind = ProcessKind,
                    ResourceId = entry.Resource.Id.Value,
                    ResourceScope = entry.Resource.Scope,
                    ResourceGeneration = entry.Resource.Generation,
                    ProviderHandle = entry.ProviderHandle,
                    ProviderGeneration = _ledger.ProviderGeneration,
                    ProcessHost = Route(entry),
                    ProcessStopRequest = new AppleVirtualizationProcessStopRequest(
                        entry.Resource.Id.Value,
                        policy.Kind,
                        policy.GracePeriod,
                        completionKind == ProcessCompletionKind.TimedOut ? "run-timeout" : "run-cancelled"),
                },
                stopCts.Token).ConfigureAwait(false);

            _ = TryHandleHelperError(entry, response, "process.stop", out _);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            // Cancellation already owns the final RunAsync result; stop failure is represented by that result.
        }
    }

    /// <summary>
    /// Stops a sandbox's process and all it started. False for a process that is in no sandbox: ending the program that carries a command into
    /// one would leave the command running.
    /// </summary>
    private async ValueTask<bool> StopInSandboxAsync(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry, StopKind kind, TimeSpan? gracePeriod,
        CancellationToken cancellationToken)
    {
        if (Process(entry) is not { Sandbox: { } sandbox } process)
            return false;
        var grace = SandboxRules.Grace(kind, gracePeriod);
        await _shared!.RequestAsync(
            process.Route, new StopInSandbox { Sandbox = sandbox.Sandbox, Process = sandbox.Process, Grace = grace },
            (grace ?? TimeSpan.Zero) + TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> ResolveProcess(
        TargetHandle<ProcessInvocation> process)
    {
        AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus>> lookup =
            _ledger.TryGetProcessInvocation(process);
        if (!lookup.Succeeded)
        {
            throw ProcessDiagnostics.ToException(lookup.Diagnostic, "process.handle");
        }

        return lookup.Entry!;
    }

    private AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> Update(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        ProcessInvocationStatus status)
    {
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> updated =
            _ledger.UpsertProcessInvocation(ToMetadata(entry), status);
        if (IsTerminal(status))
        {
            _ledger.DetachProcessFromAllExecutionUnits(updated.Resource);
        }

        return updated;
    }

    private Diagnostic? ValidateStartPreconditions(
        AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus> unit,
        ProcessInvocationSpec spec,
        out ProcessProjectionRequirement projection,
        out AppleVirtualizationProcessHostRoute? hostRoute)
    {
        projection = ResolveProjectionRequirement(unit, spec.Command.WorkingDirectory);
        hostRoute = null;

        if (spec.Isolation.Mode is ProcessIsolationMode.Isolated &&
            SandboxUnitExtension.TryRead(_ledger.TryGetExecutionUnitSpec(unit.Resource)) is null)
        {
            return ProcessDiagnostics.IsolationNeedsSandbox(unit.Resource.Id.Value);
        }

        if (unit.Status.Phase != ResourcePhase.Ready ||
            (unit.Status.UnitPhase != ExecutionUnitPhase.Ready && unit.Status.UnitPhase != ExecutionUnitPhase.Running))
        {
            return ProcessDiagnostics.GuestNotReady(unit.Resource.Id.Value, spec.Command.FileName);
        }

        if (unit.Status.AssignedHost is not { } assignedHost)
        {
            return ProcessDiagnostics.GuestNotReady(unit.Resource.Id.Value, spec.Command.FileName);
        }
        else
        {
            AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<RuntimeHost, RuntimeHostStatus>> hostLookup =
                _ledger.TryGetRuntimeHost(assignedHost);
            if (!hostLookup.Succeeded)
            {
                return hostLookup.Diagnostic;
            }

            RuntimeHostStatus host = hostLookup.Entry!.Status;
            if (host.Readiness?.Ready != true)
            {
                return ProcessDiagnostics.GuestNotReady(unit.Resource.Id.Value, spec.Command.FileName);
            }
            hostRoute = GuestProcessRequests.Route(assignedHost, host.Generations);
        }

        if (projection.Required && !projection.Verified)
        {
            return ProcessDiagnostics.ProjectionNotReady(
                projection.ProjectionId ?? "unknown-projection",
                projection.GuestPath ?? spec.Command.WorkingDirectory ?? "unknown-workdir");
        }

        Diagnostic? authorityDiagnostic = ValidateAuthorityBindings(unit, spec);
        if (authorityDiagnostic is not null)
        {
            return authorityDiagnostic;
        }

        return null;
    }

    private AppleVirtualizationProcessHostRoute Route(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry) => Process(entry).Route;

    private GuestProcess Process(AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry) =>
        _processes.TryGetValue(entry.Resource.Id.Value, out GuestProcess? process)
            ? process
            : throw ProcessDiagnostics.ToException(new Diagnostic
            {
                Code = new DiagnosticCode("AppleVirtualization.ProcessHostRouteMissing"),
                Message = $"Process '{entry.Resource.Id.Value}' has no accepted runtime-host route.",
                Severity = DiagnosticSeverity.Error,
            });

    private Diagnostic? ValidateAuthorityBindings(
        AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus> unit,
        ProcessInvocationSpec spec)
    {
        IReadOnlyList<ResourceRef<AuthorityBinding>> bindings = spec.Isolation.AuthorityBindings;
        for (int i = 0; i < bindings.Count; i++)
        {
            ResourceRef<AuthorityBinding> binding = bindings[i];
            AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<AuthorityBinding, AuthorityBindingStatus>> lookup =
                _ledger.TryGetAuthorityBinding(binding);
            if (!lookup.Succeeded || lookup.Entry is null)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    lookup.Diagnostic?.Message ?? "Authority binding could not be resolved before process start.");
            }

            AuthorityBindingStatus status = lookup.Entry.Status;
            if (status.Phase != ResourcePhase.Ready ||
                status.BindingPhase != AuthorityBindingPhase.Projected ||
                status.BoundAuthority is null)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Authority binding is not projected before process start.");
            }

            BoundAuthority bound = status.BoundAuthority;
            if (bound.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Authority binding lease expired before process start.");
            }

            if (bound.RevocationStatus != RevocationVerificationStatus.Pending)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Authority binding has been revoked or is no longer verified as active before process start.");
            }

            AuthorityBindingSpec? authoritySpec = _ledger.TryGetAuthorityBindingSpec(binding);
            if (authoritySpec is null)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Authority binding spec could not be resolved before process start.");
            }

            AppleVirtualizationAuthoritySourceClassification classification =
                AppleVirtualizationAuthoritySourceClassifier.Classify(authoritySpec);
            if (AppleVirtualizationAuthorityBindingProvider.ValidateProjectionPolicy(
                    AuthorityBindingMetadata(binding),
                    authoritySpec,
                    classification,
                    _ledger) is { } diagnostic)
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(binding.Id.Value, diagnostic.Message);
            }

            if (authoritySpec.Target.Kind != AuthorityTargetKind.ExecutionUnit ||
                authoritySpec.Target.Unit is not { } targetUnit ||
                !HandleTargetsExecutionUnit(targetUnit, unit.Resource))
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Process isolation authority bindings must target the owning execution unit before process start.");
            }

            if (!Contains(unit.Status.AuthorityBindings, binding))
            {
                return ProcessDiagnostics.AuthorityBindingNotReady(
                    binding.Id.Value,
                    "Authority binding is projected but is not attached to the owning execution unit status.");
            }
        }

        return null;
    }

    private static ResourceMetadata<AuthorityBinding> AuthorityBindingMetadata(ResourceRef<AuthorityBinding> binding) =>
        new()
        {
            Id = binding.Id,
            Kind = new ResourceKind("authority-binding"),
            Scope = binding.Scope,
            Generation = binding.Generation ?? default,
            SchemaVersion = SchemaVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static bool HandleTargetsExecutionUnit(TargetHandle<ExecutionUnit> handle, ResourceRef<ExecutionUnit> unit) =>
        string.Equals(handle.Route.BackingResourceId, unit.Id.Value, StringComparison.Ordinal) &&
        string.Equals(handle.Route.Scope.Value, unit.Scope.Value, StringComparison.Ordinal);

    private static bool Contains<TResource>(
        IReadOnlyList<ResourceRef<TResource>> values,
        ResourceRef<TResource> value)
        where TResource : IExecutionResourceMarker
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i].Id.Value, value.Id.Value, StringComparison.Ordinal) &&
                string.Equals(values[i].Scope.Value, value.Scope.Value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private ProcessProjectionRequirement ResolveProjectionRequirement(
        AppleVirtualizationLedgerEntry<ExecutionUnit, ExecutionUnitStatus> unit,
        string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || unit.Status.RealizedContentProjections.Count == 0)
        {
            return default;
        }

        for (int i = 0; i < unit.Status.RealizedContentProjections.Count; i++)
        {
            ResourceRef<ContentProjection> projectionRef = unit.Status.RealizedContentProjections[i];
            AppleVirtualizationLedgerLookup<AppleVirtualizationLedgerEntry<ContentProjection, ContentProjectionStatus>> lookup =
                _ledger.TryGetContentProjection(projectionRef);
            if (!lookup.Succeeded)
            {
                continue;
            }

            ContentProjectionStatus status = lookup.Entry!.Status;
            for (int viewIndex = 0; viewIndex < status.Views.Count; viewIndex++)
            {
                GuestPath? guestPath = status.Views[viewIndex].GuestPath;
                if (guestPath is null || !PathContains(guestPath.Value.Value, workingDirectory))
                {
                    continue;
                }

                bool verified = status.Phase == ResourcePhase.Ready &&
                    status.ProjectionPhase == ContentProjectionPhase.Projected;
                return new ProcessProjectionRequirement(
                    Required: true,
                    Verified: verified,
                    ProjectionId: projectionRef.Id.Value,
                    GuestPath: guestPath.Value.Value);
            }
        }

        return default;
    }

    private static bool PathContains(string guestRoot, string workingDirectory)
    {
        if (string.Equals(guestRoot, workingDirectory, StringComparison.Ordinal))
        {
            return true;
        }

        if (guestRoot.Length == 0 || guestRoot[^1] == '/')
        {
            return workingDirectory.StartsWith(guestRoot, StringComparison.Ordinal);
        }

        return workingDirectory.Length > guestRoot.Length &&
            workingDirectory[guestRoot.Length] == '/' &&
            workingDirectory.StartsWith(guestRoot, StringComparison.Ordinal);
    }

    private ResourceMetadata<ProcessInvocation> CreateMetadata(ResourceScope scope, string processId) =>
        new()
        {
            Id = new ResourceId<ProcessInvocation>(processId),
            Kind = ProcessKind,
            Scope = scope,
            Generation = new ResourceGeneration(1),
            SchemaVersion = SchemaVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static ResourceMetadata<ProcessInvocation> ToMetadata(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry) =>
        new()
        {
            Id = entry.Resource.Id,
            Kind = ProcessKind,
            Scope = entry.Resource.Scope,
            Generation = entry.Resource.Generation ?? new ResourceGeneration(1),
            SchemaVersion = SchemaVersion,
            CreatedAt = entry.CreatedAt,
            UpdatedAt = entry.UpdatedAt,
        };

    private AppleVirtualizationHelperEnvelope Request(AppleVirtualizationHelperOperation operation)
    {
        long sequence = Interlocked.Increment(ref _requestSequence);
        return AppleVirtualizationHelperEnvelope.Request(
            operation,
            "apple-vz-process-" + sequence.ToString(CultureInfo.InvariantCulture),
            sequence,
            AppleVirtualizationHelperProtocol.ProcessRequestSchema);
    }

    private void ValidateObservedIdentity(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        AppleVirtualizationHelperEnvelope response,
        AppleVirtualizationProcessStatusResponse status)
    {
        bool valid =
            response.ProviderGeneration == _ledger.ProviderGeneration &&
            string.Equals(response.ResourceId, entry.Resource.Id.Value, StringComparison.Ordinal) &&
            Nullable.Equals(response.ResourceScope, entry.Resource.Scope) &&
            Nullable.Equals(response.ResourceGeneration, entry.Resource.Generation) &&
            Nullable.Equals(response.ProviderHandle, entry.ProviderHandle) &&
            string.Equals(status.ProcessId, entry.Resource.Id.Value, StringComparison.Ordinal);
        if (!valid)
        {
            throw ProcessDiagnostics.ToException(new Diagnostic
            {
                Code = new DiagnosticCode("AppleVirtualization.ProcessStatusIdentityMismatch"),
                Message = $"Process status for '{entry.Resource.Id.Value}' returned stale or mismatched identity.",
                Severity = DiagnosticSeverity.Error,
            });
        }
    }

    private static ProcessInvocationResult CompletedResult(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        AppleVirtualizationProcessStatusResponse? status) =>
        new()
        {
            ProcessId = entry.Resource.Id,
            SystemProcessId = status?.SystemProcessId ?? entry.Status.SystemProcessId,
            ProviderProcessId = status?.ProviderProcessId ?? entry.Status.ProviderProcessId,
            ExitCode = null,
            CompletionKind = status?.ProcessPhase == ProcessInvocationPhase.Failed
                ? ProcessCompletionKind.Faulted
                : ProcessCompletionKind.Exited,
            StartedAt = entry.Status.StartedAt,
            ExitedAt = DateTimeOffset.UtcNow,
            Output = EmptyOutput(),
            Diagnostics = status?.Conditions is { Count: > 0 }
                ? ConditionsFromStatus(status.Conditions)
                : Array.Empty<Condition>(),
        };

    private static ProcessInvocationResult FailedResult(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        ProcessInvocationSpec? spec,
        ProcessCompletionKind completionKind,
        Diagnostic diagnostic) =>
        new()
        {
            ProcessId = entry.Resource.Id,
            SystemProcessId = entry.Status.SystemProcessId,
            ProviderProcessId = entry.Status.ProviderProcessId,
            ExitCode = null,
            CompletionKind = completionKind,
            StartedAt = entry.Status.StartedAt,
            ExitedAt = DateTimeOffset.UtcNow,
            Output = EmptyOutput(spec?.Policy.OutputDrainTimeout),
            Diagnostics = [ProcessDiagnostics.ToCondition(diagnostic)],
        };

    private static ProcessCapturedOutput EmptyOutput(TimeSpan? outputDrainTimeout = null) =>
        new()
        {
            Stdout = new ProcessStreamOutput(),
            Stderr = new ProcessStreamOutput(),
            MergedStandardError = false,
            OutputDrainTimedOut = false,
            OutputDrainTimeout = outputDrainTimeout ?? TimeSpan.Zero,
        };

    private static ProcessInvocationPhase CompletionToPhase(
        ProcessCompletionKind completionKind,
        ProcessInvocationPhase? helperPhase) =>
        helperPhase is not null and not ProcessInvocationPhase.Unknown
            ? helperPhase.Value
            : completionKind switch
            {
                ProcessCompletionKind.FailedToStart or ProcessCompletionKind.Faulted => ProcessInvocationPhase.Failed,
                ProcessCompletionKind.Stopped or ProcessCompletionKind.Cancelled => ProcessInvocationPhase.Stopped,
                ProcessCompletionKind.Killed => ProcessInvocationPhase.Stopped,
                _ => ProcessInvocationPhase.Exited,
            };

    private static ProcessCompletionKind CompletionKindFromHelperError(Diagnostic diagnostic)
    {
        string code = diagnostic.Code.Value;
        if (code.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessCompletionKind.TimedOut;
        }

        if (code.Contains("Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessCompletionKind.Cancelled;
        }

        if (code.Contains("Stopped", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("VmStop", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("VmStopped", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessCompletionKind.Stopped;
        }

        if (code.Contains("Killed", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessCompletionKind.Killed;
        }

        return ProcessCompletionKind.Faulted;
    }

    private static bool IsTerminal(ProcessInvocationStatus status) =>
        status.Result is not null ||
        IsTerminal(status.ProcessPhase);

    private static bool IsTerminal(ProcessInvocationPhase phase) =>
        phase is ProcessInvocationPhase.Exited or ProcessInvocationPhase.Failed or ProcessInvocationPhase.Stopped;

    private static bool ShouldStream(ProcessIoSpec io, ProcessOutputStream stream) =>
        stream == ProcessOutputStream.Stdout ? io.StandardOutput.Stream : io.StandardError.Stream;

    private static bool TryCreateOutputChunk(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        AppleVirtualizationProcessOutputEvent? output,
        out ProcessOutputChunk chunk)
    {
        if (output is null || !string.Equals(output.ProcessId, entry.Resource.Id.Value, StringComparison.Ordinal))
        {
            chunk = default;
            return false;
        }

        chunk = new ProcessOutputChunk(
            entry.TargetHandle,
            output.Stream,
            output.Sequence,
            output.ObservedAt,
            output.Bytes,
            output.Flags);
        return true;
    }

    private static IReadOnlyList<Diagnostic> AppendDiagnostic(IReadOnlyList<Diagnostic> existing, Diagnostic diagnostic)
    {
        Diagnostic[] diagnostics = new Diagnostic[existing.Count + 1];
        for (int i = 0; i < existing.Count; i++)
        {
            diagnostics[i] = existing[i];
        }

        diagnostics[^1] = diagnostic;
        return diagnostics;
    }

    private static IReadOnlyList<Condition> ConditionsFromStatus(IReadOnlyList<Condition> conditions)
    {
        if (conditions.Count == 0)
        {
            return Array.Empty<Condition>();
        }

        Condition[] copy = new Condition[conditions.Count];
        for (int i = 0; i < conditions.Count; i++)
        {
            copy[i] = conditions[i];
        }

        return copy;
    }

    private readonly record struct ProcessProjectionRequirement(
        bool Required,
        bool Verified,
        string? ProjectionId,
        string? GuestPath);

    private static ProcessCapturedOutput BoundStoredOutput(
        ProcessCapturedOutput output,
        ProcessIoSpec io)
    {
        bool mergedStandardError = output.MergedStandardError;
        return output with
        {
            Stdout = BoundStoredStream(output.Stdout, io.StandardOutput),
            Stderr = mergedStandardError
                ? new ProcessStreamOutput()
                : BoundStoredStream(output.Stderr, io.StandardError),
            MergedStandardError = mergedStandardError,
        };
    }

    private static ProcessStreamOutput BoundStoredStream(
        ProcessStreamOutput output,
        ProcessOutputSpec spec)
    {
        long observed = Math.Max(output.BytesObserved, output.CapturedBytes.Length);
        long limit = spec.MaxCapturedBytes is null
            ? long.MaxValue
            : Math.Max(0, spec.MaxCapturedBytes.Value);
        int capturedLength = !spec.Capture || limit == 0
            ? 0
            : (int)Math.Min(output.CapturedBytes.Length, limit);
        ReadOnlyMemory<byte> captured = capturedLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : output.CapturedBytes[..capturedLength].ToArray();
        long discarded = Math.Max(output.BytesDiscarded, observed - capturedLength);
        bool boundTruncated = spec.Capture && observed > capturedLength;
        return output with
        {
            CapturedBytes = captured,
            BytesObserved = observed,
            BytesCaptured = capturedLength,
            BytesDiscarded = discarded,
            Truncated = output.Truncated || boundTruncated,
        };
    }

    private bool TryHandleHelperError(
        AppleVirtualizationLedgerEntry<ProcessInvocation, ProcessInvocationStatus> entry,
        AppleVirtualizationHelperEnvelope response,
        string operation,
        [NotNullWhen(true)] out Diagnostic? diagnostic)
    {
        if (response.ResponseStatus == AppleVirtualizationHelperResponseStatus.Error)
        {
            diagnostic = ProcessDiagnostics.ToDiagnostic(response.Error, operation);
            Update(entry, entry.Status with
            {
                Diagnostics = AppendDiagnostic(entry.Status.Diagnostics, diagnostic),
                LastTransitionAt = DateTimeOffset.UtcNow,
            });
            return true;
        }

        diagnostic = null;
        return false;
    }

    private static void ThrowIfHelperError(AppleVirtualizationHelperEnvelope response, string operation)
    {
        if (response.ResponseStatus == AppleVirtualizationHelperResponseStatus.Error)
        {
            throw ProcessDiagnostics.ToException(ProcessDiagnostics.ToDiagnostic(response.Error, operation));
        }
    }

    /// <summary>What is known of a process while it runs, besides its status.</summary>
    private sealed class GuestProcess(AppleVirtualizationProcessHostRoute route, ProcessInvocationSpec spec, RunInSandbox? sandbox)
    {
        public AppleVirtualizationProcessHostRoute Route => route;
        public ProcessInvocationSpec Spec => spec;

        /// <summary>What it is in its sandbox, or null for one that is in none.</summary>
        public RunInSandbox? Sandbox => sandbox;

        /// <summary>Held by whoever takes output from the guest.</summary>
        public SemaphoreSlim Output { get; } = new(1, 1);

        /// <summary>How many are reading. They set the pace: a command waits when nobody takes its output.</summary>
        public int Readers;

        /// <summary>It got input.</summary>
        public SemaphoreSlim Wrote { get; } = new(0);

        /// <summary>Ends when all output was given to the one who asked for it at the start; null when nobody did.</summary>
        public Task? Delivery { get; set; }

        public ConcurrentQueue<ProcessOutputChunk> Unread { get; } = new();
        public ProcessOutputCapture Capture { get; } = new(spec.Io, spec.Policy.OutputDrainTimeout);
        public long? LastSequence { get; set; }
        public volatile bool OutputEnded;

        /// <summary>It was ended because its time was over.</summary>
        public volatile bool TimedOut;

        private readonly CancellationTokenSource _finished = new();

        /// <summary>Cancelled when its result is known.</summary>
        public CancellationToken Finished => _finished.Token;

        public void Finish() => _finished.Cancel();
    }

    private sealed class ProcessOutputCapture
    {
        private readonly ProcessIoSpec _io;
        private readonly TimeSpan _outputDrainTimeout;
        private readonly StreamCapture _stdout;
        private readonly StreamCapture _stderr;
        private bool _hasEvents;

        public StartFailure StartFailure { get; } = new();

        public ProcessOutputCapture(ProcessIoSpec io, TimeSpan outputDrainTimeout)
        {
            _io = io;
            _outputDrainTimeout = outputDrainTimeout;
            _stdout = new StreamCapture(io.StandardOutput);
            _stderr = new StreamCapture(io.StandardError);
        }

        public ProcessOutputChunk Record(ProcessOutputChunk chunk)
        {
            _hasEvents = true;
            if (chunk.Stream == ProcessOutputStream.Stderr)
                StartFailure.Add(chunk.Bytes.Span);
            ProcessOutputStream stream = _io.MergeStandardError && chunk.Stream == ProcessOutputStream.Stderr
                ? ProcessOutputStream.Stdout
                : chunk.Stream;
            ProcessOutputChunk normalized = stream == chunk.Stream ? chunk : chunk with { Stream = stream };

            if (stream == ProcessOutputStream.Stdout)
            {
                _stdout.Record(normalized);
            }
            else
            {
                _stderr.Record(normalized);
            }

            return normalized;
        }

        public bool HasEvents => _hasEvents;

        public ProcessCapturedOutput ToOutput(bool outputDrainTimedOut) =>
            new()
            {
                Stdout = _stdout.ToOutput(),
                Stderr = _io.MergeStandardError ? new ProcessStreamOutput() : _stderr.ToOutput(),
                MergedStandardError = _io.MergeStandardError,
                OutputDrainTimedOut = outputDrainTimedOut,
                OutputDrainTimeout = _outputDrainTimeout,
            };
    }

    private sealed class StreamCapture
    {
        private readonly ProcessOutputSpec _spec;
        private readonly ArrayBufferWriter<byte>? _buffer;
        private readonly long _maxCapturedBytes;
        private long _bytesObserved;
        private long _bytesCaptured;
        private long _bytesDiscarded;
        private bool _truncated;

        public StreamCapture(ProcessOutputSpec spec)
        {
            _spec = spec;
            _maxCapturedBytes = spec.MaxCapturedBytes is null ? long.MaxValue : Math.Max(0, spec.MaxCapturedBytes.Value);
            _buffer = spec.Capture && _maxCapturedBytes > 0 ? new ArrayBufferWriter<byte>() : null;
        }

        public void Record(ProcessOutputChunk chunk)
        {
            int length = chunk.Bytes.Length;
            _bytesObserved += length;

            if ((chunk.Flags & ProcessOutputChunkFlags.Truncated) != 0)
            {
                _truncated = true;
            }

            if (!_spec.Capture)
            {
                _bytesDiscarded += length;
                return;
            }

            long remaining = _maxCapturedBytes - _bytesCaptured;
            int toCapture = remaining <= 0 ? 0 : (int)Math.Min(length, remaining);
            if (toCapture > 0 && _buffer is not null)
            {
                Span<byte> target = _buffer.GetSpan(toCapture);
                chunk.Bytes.Span.Slice(0, toCapture).CopyTo(target);
                _buffer.Advance(toCapture);
                _bytesCaptured += toCapture;
            }

            int discarded = length - toCapture;
            if (discarded > 0)
            {
                _bytesDiscarded += discarded;
                _truncated = true;
            }
        }

        public ProcessStreamOutput ToOutput() =>
            new()
            {
                CapturedBytes = _buffer?.WrittenMemory.ToArray() ?? ReadOnlyMemory<byte>.Empty,
                BytesObserved = _bytesObserved,
                BytesCaptured = _bytesCaptured,
                BytesDiscarded = _bytesDiscarded,
                Truncated = _truncated,
            };
    }
}

internal sealed class AppleVirtualizationProcessInvocationHandle : IProcessInvocationHandle
{
    private readonly AppleVirtualizationProcessProvider _provider;
    private int _disposed;

    public AppleVirtualizationProcessInvocationHandle(
        AppleVirtualizationProcessProvider provider,
        TargetHandle<ProcessInvocation> handle,
        ResourceRef<ProcessInvocation> resource,
        ProcessInvocationSpec spec)
    {
        _provider = provider;
        Handle = handle;
        Resource = resource;
        Spec = spec;
    }

    public TargetHandle<ProcessInvocation> Handle { get; }
    public ResourceRef<ProcessInvocation>? Resource { get; }
    public ProcessInvocationSpec Spec { get; }

    public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        _provider.WriteStdinAsync(Handle, bytes, cancellationToken);

    public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) =>
        _provider.CloseStdinAsync(Handle, cancellationToken);

    public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) =>
        _provider.SignalAsync(Handle, signal, cancellationToken);

    public ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default) =>
        _provider.StopAsync(Handle, request, cancellationToken);

    public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) =>
        _provider.ResizeTerminalAsync(Handle, size, cancellationToken);

    public ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) =>
        _provider.WaitAsync(Handle, cancellationToken);

    public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(CancellationToken cancellationToken = default) =>
        _provider.ReadOutputAsync(Handle, cancellationToken);

    /// <summary>Ends it, when it still runs, and frees what is kept of it.</summary>
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) != 0 ? ValueTask.CompletedTask : _provider.EndAsync(Handle, Resource!.Value);
}

internal static class ProcessDiagnostics
{
    private static readonly DiagnosticCode HelperErrorCode = new("AppleVirtualization.ProcessHelperError");
    private static readonly DiagnosticCode UnsupportedResizeCode = new("AppleVirtualization.ProcessResizeUnsupported");
    private static readonly DiagnosticCode GuestNotReadyCode = new("AppleVirtualization.ProcessGuestNotReady");
    private static readonly DiagnosticCode ProjectionNotReadyCode = new("AppleVirtualization.ProcessProjectionNotReady");
    private static readonly DiagnosticCode AuthorityBindingNotReadyCode = new("AppleVirtualization.ProcessAuthorityBindingNotReady");
    private static readonly DiagnosticCode RunCancelledCode = new("AppleVirtualization.ProcessRunCancelled");
    private static readonly DiagnosticCode RunTimedOutCode = new("AppleVirtualization.ProcessRunTimedOut");
    private static readonly DiagnosticCode AlreadyExitedCode = new("AppleVirtualization.ProcessAlreadyExited");

    public static Diagnostic IsolationNeedsSandbox(string unitId) =>
        new()
        {
            Severity = DiagnosticSeverity.Error,
            Code = new DiagnosticCode("AppleVirtualization.ProcessIsolationUnsupported"),
            Message = $"Execution unit '{unitId}' is no sandbox, so nothing in the guest would keep the process to its limits.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.isolation",
        };

    public static Diagnostic GuestNotReady(string unitId, string command) =>
        new()
        {
            Severity = DiagnosticSeverity.Error,
            Code = GuestNotReadyCode,
            Message = $"The Apple Virtualization guest agent is not ready for execution unit '{unitId}', so command '{command}' cannot start.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.start",
        };

    public static Diagnostic ProjectionNotReady(string projectionId, string guestPath) =>
        new()
        {
            Severity = DiagnosticSeverity.Error,
            Code = ProjectionNotReadyCode,
            Message = $"The Apple Virtualization projection '{projectionId}' is not guest-verified at '{guestPath}', so the process working directory cannot be used.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.start",
        };

    public static Diagnostic AuthorityBindingNotReady(string bindingId, string reason) =>
        new()
        {
            Severity = DiagnosticSeverity.Error,
            Code = AuthorityBindingNotReadyCode,
            Message = $"The Apple Virtualization authority binding '{bindingId}' is not usable for this process: {reason}",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.isolation.authorityBindings",
        };

    public static Diagnostic RunCancelled(string processId) =>
        new()
        {
            Severity = DiagnosticSeverity.Warning,
            Code = RunCancelledCode,
            Message = $"The Apple Virtualization process '{processId}' run was cancelled by the caller.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.run",
        };

    public static Diagnostic RunTimedOut(string processId, TimeSpan? timeout) =>
        new()
        {
            Severity = DiagnosticSeverity.Error,
            Code = RunTimedOutCode,
            Message = timeout is { } value
                ? $"The Apple Virtualization process '{processId}' exceeded its timeout of {value}."
                : $"The Apple Virtualization process '{processId}' timed out.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = "process.run",
        };

    public static Diagnostic AlreadyExited(string processId, string operation) =>
        new()
        {
            Severity = DiagnosticSeverity.Warning,
            Code = AlreadyExitedCode,
            Message = $"The Apple Virtualization process '{processId}' already reached a terminal state before '{operation}'.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = operation,
        };

    public static Diagnostic ToDiagnostic(AppleVirtualizationHelperError? error, string operation)
    {
        if (error is null)
        {
            return new Diagnostic
            {
                Severity = DiagnosticSeverity.Error,
                Code = HelperErrorCode,
                Message = "The Apple Virtualization helper returned an error response without an error payload.",
                ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
                TargetPath = operation,
            };
        }

        return new Diagnostic
        {
            Severity = error.Severity,
            Code = new DiagnosticCode(error.Code),
            Message = error.Message,
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = error.Operation ?? operation,
            Detail = error.Detail.IsEmpty || error.DetailSchema is null
                ? null
                : new ProviderExtensionData(
                    AppleVirtualizationProviderDescriptor.ProviderId,
                    error.DetailSchema.Value,
                    AppleVirtualizationHelperProtocol.JsonContentType,
                    error.Detail),
        };
    }

    public static Condition ToCondition(Diagnostic diagnostic) =>
        new(
            "AppleVirtualizationProcess",
            ConditionStatus.False,
            diagnostic.Code.Value,
            diagnostic.Message,
            DateTimeOffset.UtcNow,
            default,
            diagnostic.Severity);

    public static InvalidOperationException ToException(Diagnostic? diagnostic, string fallbackTargetPath = "process") =>
        ToException(diagnostic ?? new Diagnostic
        {
            Severity = DiagnosticSeverity.Error,
            Code = HelperErrorCode,
            Message = "The Apple Virtualization process operation failed.",
            ProviderId = AppleVirtualizationProviderDescriptor.ProviderId,
            TargetPath = fallbackTargetPath,
        });

    public static InvalidOperationException ToException(Diagnostic diagnostic) =>
        new(diagnostic.Code.Value + ": " + diagnostic.Message);

    public static NotSupportedException UnsupportedResize() =>
        new(
            UnsupportedResizeCode.Value +
            ": terminal resize requires end-to-end guest-agent PTY support; the helper protocol shape exists but provider behavior remains unsupported.");
}
