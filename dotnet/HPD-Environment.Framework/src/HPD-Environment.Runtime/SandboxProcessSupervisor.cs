namespace HPD.Environment.Runtime;

using System.Text;
using HPD.Environment.Contracts;

/// <summary>
/// Starts a unit's processes in declaration order, gates each on readiness, restarts them per policy and stops them
/// in reverse order. Provider-neutral: it drives any <see cref="IProcessProvider"/> through sidecar invocations, so
/// a process has exactly the unit's user, isolation and network and no extra authority.
/// </summary>
public sealed class SandboxProcessSupervisor : ISandboxProcessMonitor, IAsyncDisposable
{
    private static readonly TimeSpan DefaultReadinessTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PortProbeInterval = TimeSpan.FromMilliseconds(50);
    private const int MostPorts = 16;

    private readonly IProcessProvider _provider;
    private readonly TargetHandle<ExecutionUnit> _target;
    private readonly ProcessIsolationPolicy _isolation;
    private readonly Action<string>? _diagnostics;
    private readonly List<Supervised> _processes = [];
    private readonly object _gate = new();
    private int _stopped;

    private SandboxProcessSupervisor(
        IProcessProvider provider, TargetHandle<ExecutionUnit> target, ProcessIsolationPolicy isolation,
        Action<string>? diagnostics)
    {
        _provider = provider;
        _target = target;
        _isolation = isolation;
        _diagnostics = diagnostics;
    }

    public event Action<SandboxProcessStatus>? ProcessChanged;

    public IReadOnlyList<SandboxProcessStatus> Processes
    {
        get { lock (_gate) return _processes.Select(s => s.Status).ToArray(); }
    }

    /// <summary>
    /// Starts every process and waits for each to be ready before starting the next. A process that is not ready
    /// in time stops the ones already started and fails with <see cref="SandboxErrorCodes.ProcessNotReady"/>.
    /// </summary>
    public static async Task<SandboxProcessSupervisor> StartAsync(
        IProcessProvider provider,
        TargetHandle<ExecutionUnit> target,
        ProcessIsolationPolicy isolation,
        IReadOnlyList<SandboxProcessRequest> processes,
        Action<string>? diagnostics = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(isolation);
        ArgumentNullException.ThrowIfNull(processes);
        Validate(processes);
        if (provider is not IProcessPortProvider && processes.Any(static process => process.Ports.Count > 0))
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, $"Processes of '{provider.ProviderId.Value}' cannot offer ports.");
        var supervisor = new SandboxProcessSupervisor(provider, target, isolation, diagnostics);
        try
        {
            foreach (var request in processes)
            {
                var process = new Supervised(supervisor, request);
                lock (supervisor._gate) supervisor._processes.Add(process);
                process.Run();
                await process.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
            }
            return supervisor;
        }
        catch
        {
            await supervisor.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Connects to a port that one of the processes named.</summary>
    public async ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default)
    {
        Supervised? process;
        lock (_gate) process = _processes.FirstOrDefault(candidate => candidate.Request.Ports.Contains(port));
        if (process is null)
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid, $"No process of the sandbox names port {port} in {nameof(SandboxProcessRequest.Ports)}.");
        var status = process.Status;
        if (status.State != SandboxProcessState.Ready)
            throw new SandboxRequestException(
                SandboxErrorCodes.ProcessNotReady,
                $"Port {port} belongs to process '{status.Name}', which is {status.State}{(status.Message is { } message ? $": {message}" : "")}.");
        return await ReachAsync(port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the pipe of a process that has one.</summary>
    public Stream OpenPipe(string name)
    {
        Supervised? process;
        lock (_gate) process = _processes.FirstOrDefault(candidate => candidate.Request.Name == name);
        if (process is not { Request.Pipe: true })
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid, $"The sandbox has no process '{name}' with {nameof(SandboxProcessRequest.Pipe)}.");
        var status = process.Status;
        return status.State == SandboxProcessState.Ready && process.Pipe is { } pipe ? pipe.Take() : throw new SandboxRequestException(
            SandboxErrorCodes.ProcessNotReady, $"Process '{name}' is {status.State}{(status.Message is { } message ? $": {message}" : "")}.");
    }

    private ValueTask<Stream> ReachAsync(int port, CancellationToken cancellationToken) =>
        ((IProcessPortProvider)_provider).ConnectAsync(_target, port, cancellationToken);

    /// <summary>Stops processes in reverse declaration order. Idempotent.</summary>
    public async ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        Supervised[] reverse;
        lock (_gate) reverse = _processes.AsEnumerable().Reverse().ToArray();
        foreach (var process in reverse)
            await process.StopAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => StopAsync();

    private void Changed(SandboxProcessStatus status)
    {
        try { ProcessChanged?.Invoke(status); }
        catch (Exception error) { _diagnostics?.Invoke($"process-changed handler failed: {error.Message}"); }
    }

    private ProcessInvocationSpec Spec(SandboxProcessRequest process, IReadOnlyList<string> command, bool background) => new()
    {
        Target = _target,
        Ports = background ? process.Ports : [],
        Role = background ? ProcessRole.Sidecar : ProcessRole.Exec,
        Command = new ProcessCommandSpec
        {
            FileName = command[0],
            Arguments = command.Skip(1).ToArray(),
            WorkingDirectory = process.WorkingDirectory,
            Environment = process.Environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal),
            TemporaryHome = process.TemporaryHome,
        },
        Io = new ProcessIoSpec
        {
            StandardInput = background && process.Pipe ? new ProcessInputSpec { Kind = ProcessInputKind.Stream } : ProcessInputSpec.None,
            StandardOutput = new ProcessOutputSpec { Capture = false, Stream = background && process.Pipe || _diagnostics is not null },
            StandardError = new ProcessOutputSpec { Capture = false, Stream = background && process.Pipe || _diagnostics is not null },
        },
        Policy = new ProcessInvocationPolicy
        {
            AllowBackground = background,
            StopProcessTree = true,
            StopOnRunCancellation = !background,
            Timeout = background ? null : TimeSpan.FromSeconds(10),
        },
        Isolation = _isolation,
        PersistResource = false,
        ObservationRetention = ObservationRetentionPolicy.None,
    };

    private sealed class Supervised(SandboxProcessSupervisor owner, SandboxProcessRequest request)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _loop = Task.CompletedTask;
        private IProcessInvocationHandle? _current;
        private int _incarnation;

        public SandboxProcessRequest Request => request;

        /// <summary>That of the process that runs now.</summary>
        public ProcessPipe? Pipe { get; private set; }

        public SandboxProcessStatus Status { get; private set; } =
            new(request.Name, SandboxProcessState.Starting, 0, ChangedAt: DateTimeOffset.UtcNow);

        public void Run() => _loop = Task.Run(LoopAsync);

        public async Task WaitReadyAsync(CancellationToken cancellationToken)
        {
            var timeout = request.ReadinessTimeout ?? DefaultReadinessTimeout;
            try
            {
                await _ready.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new SandboxRequestException(
                    SandboxErrorCodes.ProcessNotReady,
                    $"Process '{request.Name}' was not ready within {timeout.TotalSeconds:0.#} s ({Status.State}{(Status.Message is { } m ? ": " + m : "")}).");
            }
        }

        public async Task StopAsync()
        {
            _stop.Cancel();
            // A process that waits for somebody to read could not end.
            Pipe?.End();
            var process = Volatile.Read(ref _current);
            if (process is not null)
            {
                try
                {
                    await process.StopAsync(
                        new ProcessStopRequest(StopKind.GracefulThenKill, "sandbox session released", TimeSpan.FromSeconds(3)),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { owner._diagnostics?.Invoke($"process '{request.Name}' did not stop in time"); }
            if (Status.State != SandboxProcessState.Failed)
                Set(SandboxProcessState.Stopped, Status.Restarts, Status.LastExitCode, "stopped with the session");
            _ready.TrySetException(new SandboxRequestException(SandboxErrorCodes.ProcessNotReady, $"Process '{request.Name}' was stopped before it was ready."));
        }

        private async Task LoopAsync()
        {
            int restarts = 0;
            var token = _stop.Token;
            while (!token.IsCancellationRequested)
            {
                Set(restarts == 0 ? SandboxProcessState.Starting : SandboxProcessState.Restarting, restarts, Status.LastExitCode, null);
                ProcessInvocationResult? result = null;
                string? failure = null;
                var pipe = Pipe = request.Pipe ? new ProcessPipe(request.Name) : null;
                var output = new ProcessOutput(request.Name, pipe, owner._diagnostics);
                try
                {
                    var process = await owner._provider.StartAsync(
                        owner.Spec(request, request.Command, background: true),
                        output,
                        // Not the stop token: a provider may tie the process's wait to it, and stopping must be a
                        // graceful stop of the process, not a cancelled wait followed by a disposal that kills it.
                        CancellationToken.None).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                    {
                        await process.StopAsync(
                            new ProcessStopRequest(StopKind.GracefulThenKill, "sandbox session released", TimeSpan.FromSeconds(3)),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    Volatile.Write(ref _current, process);
                    pipe?.Started(process);
                    int incarnation = Interlocked.Increment(ref _incarnation);
                    _ = ProbeReadinessAsync(incarnation, restarts, token);
                    try { result = await process.WaitAsync(CancellationToken.None).ConfigureAwait(false); }
                    finally
                    {
                        Volatile.Write(ref _current, null);
                        Interlocked.Increment(ref _incarnation);
                        await process.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (SandboxRequestException refused) when (refused.Code is SandboxErrorCodes.CapabilityUnsupported or SandboxErrorCodes.RequestInvalid)
                {
                    // It would be refused every time.
                    Set(SandboxProcessState.Failed, restarts, null, refused.Message);
                    pipe?.End();
                    _ready.TrySetException(refused);
                    return;
                }
                catch (Exception error) { failure = error.Message; }
                if (token.IsCancellationRequested)
                {
                    pipe?.End();
                    break;
                }

                int? exit = result?.ExitCode;
                bool clean = failure is null && exit == 0 &&
                    result!.CompletionKind is ProcessCompletionKind.Exited or ProcessCompletionKind.Completed;
                string message = failure ?? NotStarted(result!) ?? $"exited ({result!.CompletionKind}{(exit is { } c ? $", code {c}" : "")})";
                if (output.LastErrors is { Length: > 0 } errors)
                    message = $"{message}: {errors}";
                // Who reads the end of the pipe can ask why it ended, so that is said first.
                bool restart = request.Restart switch
                {
                    SandboxProcessRestart.Always => true,
                    SandboxProcessRestart.OnFailure => !clean,
                    _ => false,
                };
                if (!restart)
                {
                    Set(clean ? SandboxProcessState.Stopped : SandboxProcessState.Failed, restarts, exit, message);
                    pipe?.End();
                    Fail(message);
                    return;
                }
                if (restarts >= request.MaxRestarts)
                {
                    Set(SandboxProcessState.Failed, restarts, exit, $"{message}; restart limit {request.MaxRestarts} reached");
                    pipe?.End();
                    Fail(message);
                    return;
                }
                restarts++;
                Set(SandboxProcessState.Restarting, restarts, exit, message);
                pipe?.End();
                var backoff = TimeSpan.FromMilliseconds(Math.Min(5000, 250 * (1 << Math.Min(restarts - 1, 5))));
                try { await Task.Delay(backoff, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task ProbeReadinessAsync(int incarnation, int restarts, CancellationToken token)
        {
            try
            {
                if (request.ReadinessCommand is null && request.Ports.Count == 0 && !request.Pipe)
                    await Task.Delay(SettleInterval, token).ConfigureAwait(false);
                if (request.ReadinessCommand is { } probe)
                {
                    while (!await AsksAsync(() => SucceedsAsync(probe, token), incarnation, restarts, token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref _incarnation) != incarnation) return;
                        await Task.Delay(ProbeInterval, token).ConfigureAwait(false);
                    }
                }
                foreach (int port in request.Ports)
                {
                    while (!await AsksAsync(() => AnswersAsync(port, token), incarnation, restarts, token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref _incarnation) != incarnation) return;
                        await Task.Delay(PortProbeInterval, token).ConfigureAwait(false);
                    }
                }
                if (Set(SandboxProcessState.Ready, restarts, Status.LastExitCode, null, incarnation))
                    _ready.TrySetResult();
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>
        /// Asks once. That it could not be asked may pass, so it does not end the asking, and the status says why for when the time runs out.
        /// </summary>
        private async Task<bool> AsksAsync(Func<Task<bool>> ask, int incarnation, int restarts, CancellationToken token)
        {
            try
            {
                bool answer = await ask().ConfigureAwait(false);
                Set(Status.State, restarts, Status.LastExitCode, null, incarnation);
                return answer;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                string message = $"its readiness could not be checked: {error.Message}";
                bool isNew = Status.Message != message;
                if (Set(Status.State, restarts, Status.LastExitCode, message, incarnation) && isNew)
                    owner._diagnostics?.Invoke($"process '{request.Name}': {message}");
                return false;
            }
        }

        private static string? NotStarted(ProcessInvocationResult result) => result.CompletionKind is not ProcessCompletionKind.FailedToStart ? null
            : result.Diagnostics.Select(static one => one.Message).FirstOrDefault(static one => one is not null) ?? "The program could not be started.";

        private async Task<bool> SucceedsAsync(IReadOnlyList<string> probe, CancellationToken token)
        {
            var result = await owner._provider.RunAsync(owner.Spec(request, probe, background: false), null, token).ConfigureAwait(false);
            if (NotStarted(result) is { } why)
                throw new InvalidOperationException(why);
            return result.ExitCode == 0 && result.CompletionKind is ProcessCompletionKind.Exited or ProcessCompletionKind.Completed;
        }

        private async Task<bool> AnswersAsync(int port, CancellationToken token)
        {
            try
            {
                await using var connection = await owner.ReachAsync(port, token).ConfigureAwait(false);
                return true;
            }
            catch (IOException) { return false; }
        }

        private void Fail(string message) =>
            _ready.TrySetException(new SandboxRequestException(
                SandboxErrorCodes.ProcessNotReady, $"Process '{request.Name}' {message} before it was ready."));

        /// <summary>With an incarnation, says nothing and returns false once that process has ended. The loop says what comes after it.</summary>
        private bool Set(SandboxProcessState state, int restarts, int? exit, string? message, int? incarnation = null)
        {
            SandboxProcessStatus next;
            lock (owner._gate)
            {
                if (incarnation is { } asked && Volatile.Read(ref _incarnation) != asked)
                    return false;
                if (Status.State == state && Status.Restarts == restarts && Status.LastExitCode == exit && Status.Message == message)
                    return true;
                next = Status = new SandboxProcessStatus(request.Name, state, restarts, exit, message, DateTimeOffset.UtcNow);
            }
            owner.Changed(next);
            return true;
        }
    }

    private sealed class ProcessOutput(string name, ProcessPipe? pipe, Action<string>? diagnostics) : IProcessOutputSink
    {
        private const int MostErrors = 2048;
        private byte[] _errors = [];

        /// <summary>The end of what a process with a pipe wrote as errors, to say why it ended.</summary>
        public string LastErrors => Encoding.UTF8.GetString(Volatile.Read(ref _errors)).Trim().TrimStart('\uFFFD');

        private void Keep(ReadOnlySpan<byte> written)
        {
            var last = written.Length > MostErrors ? written[^MostErrors..] : written;
            var before = _errors.AsSpan();
            if (before.Length + last.Length > MostErrors)
                before = before[(before.Length + last.Length - MostErrors)..];
            Volatile.Write(ref _errors, [.. before, .. last]);
        }

        public ValueTask OnOutputAsync(ProcessOutputChunk chunk, CancellationToken cancellationToken = default)
        {
            if (pipe is not null && chunk.Stream == ProcessOutputStream.Stdout)
                return pipe.ReceiveAsync(chunk, cancellationToken);
            if (pipe is not null)
                Keep(chunk.Bytes.Span);
            if (!chunk.Bytes.IsEmpty)
                diagnostics?.Invoke($"[{name}] {Encoding.UTF8.GetString(chunk.Bytes.Span).TrimEnd()}");
            return default;
        }
    }

    /// <summary>Checks what can be known before anything starts.</summary>
    private static void Validate(IReadOnlyList<SandboxProcessRequest> processes)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ports = new HashSet<int>();
        foreach (var process in processes)
        {
            string? wrong =
                string.IsNullOrWhiteSpace(process.Name) || process.Name.Length > 64 || process.Name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    ? "must have a name of 1-64 letters, digits, '-', '_' or '.'"
                : !names.Add(process.Name) ? "is declared twice"
                : process.Command.Count == 0 || process.Command.Any(a => a.Contains('\0')) ? "needs a NUL-free command"
                : process.ReadinessCommand is { } ready && (ready.Count == 0 || ready.Any(a => a.Contains('\0'))) ? "has an invalid readiness command"
                : process.Ports.Count > MostPorts ? $"offers more than {MostPorts} ports"
                : process.Ports.Any(port => port is < 1 or > ushort.MaxValue) ? "offers a port that is not between 1 and 65535"
                : process.Ports.Any(port => !ports.Add(port)) ? "offers a port that is offered already"
                : process.MaxRestarts < 0 ? "cannot have a negative MaxRestarts"
                : process.ReadinessTimeout is { } timeout && timeout <= TimeSpan.Zero ? "must have a positive readiness timeout"
                : null;
            if (wrong is not null)
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Process '{process.Name}' {wrong}.");
        }
    }
}
