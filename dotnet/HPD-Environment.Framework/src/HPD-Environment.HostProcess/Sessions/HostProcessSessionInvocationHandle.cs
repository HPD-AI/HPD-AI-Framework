using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Environment.Contracts;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// A Host Process invocation that runs in another account's GUI session, started by that account's session
/// launcher (<see cref="ProcessInteractivePolicy.SessionAccount"/>): the process is the launcher's child, so its
/// output, exit and signals travel over the launcher connection, and ending the connection kills it.
/// </summary>
internal sealed class HostProcessSessionInvocationHandle : IProcessInvocationHandle
{
    private readonly ProcessInvocationSpec _spec;
    private readonly IProcessOutputSink? _sink;
    private readonly Func<SessionStart, CancellationToken, Task<SessionLauncherConnection>> _connect;
    private readonly Channel<ProcessOutputChunk> _output = Channel.CreateUnbounded<ProcessOutputChunk>();
    private readonly TaskCompletionSource<ProcessInvocationResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Captured _stdout = new(), _stderr = new();
    private SessionLauncherConnection? _connection;
    private Task? _pump;
    private DateTimeOffset _startedAt;
    private long _sequence;
    private volatile bool _stopping;

    /// <summary>A process started through the launcher at <paramref name="socketPath"/> (macOS).</summary>
    public HostProcessSessionInvocationHandle(ProcessInvocationSpec spec, IProcessOutputSink? sink, string socketPath)
        : this(spec, sink, (start, ct) => SessionLauncherConnection.StartAsync(socketPath, start, ct))
    {
    }

    /// <summary>A process started through <paramref name="connect"/>: the launcher's transport (Windows: its pipe).</summary>
    public HostProcessSessionInvocationHandle(ProcessInvocationSpec spec, IProcessOutputSink? sink,
        Func<SessionStart, CancellationToken, Task<SessionLauncherConnection>> connect)
    {
        _spec = spec;
        _sink = sink;
        _connect = connect;
        Handle = new TargetHandle<ProcessInvocation>(
            new TargetRoute
            {
                Kind = new TargetKind("host-process.session-process"),
                Scope = spec.Target.Route.Scope,
                ProviderId = HostProcessProviderDescriptor.ProviderId,
            },
            TargetHandleLifetime.LiveCapability,
            TargetHandleAuthority.Observe | TargetHandleAuthority.Control | TargetHandleAuthority.Read,
            ProviderGeneration: 0);
    }

    public TargetHandle<ProcessInvocation> Handle { get; }
    public ResourceRef<ProcessInvocation>? Resource => null;
    public ProcessInvocationSpec Spec => _spec;

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        var stdin = _spec.Io.StandardInput.Kind is not ProcessInputKind.None;
        var start = new SessionStart(
            [_spec.Command.FileName, .. _spec.Command.Arguments],
            [.. _spec.Command.Environment],
            string.IsNullOrWhiteSpace(_spec.Command.WorkingDirectory) ? null : _spec.Command.WorkingDirectory,
            stdin,
            _spec.Io.MergeStandardError);
        _startedAt = DateTimeOffset.UtcNow;
        try
        {
            _connection = await _connect(start, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            _completion.TrySetResult(Result(ProcessCompletionKind.FailedToStart, null, e.Message));
            _output.Writer.TryComplete();
            throw;
        }
        _pump = Task.Run(() => PumpAsync(_connection, cancellationToken), CancellationToken.None);
        if (_spec.Io.StandardInput.Kind == ProcessInputKind.InlineBytes)
        {
            try
            {
                await _connection.WriteStdinAsync(_spec.Io.StandardInput.InlineBytes, cancellationToken).ConfigureAwait(false);
                await _connection.CloseStdinAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The program has ended before it read all of it, and the connection with it.
            }
        }
    }

    private async Task PumpAsync(SessionLauncherConnection connection, CancellationToken cancellationToken)
    {
        using var timeout = _spec.Policy.Timeout is { } t ? new CancellationTokenSource(t) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout?.Token ?? CancellationToken.None);
        var kind = ProcessCompletionKind.Faulted;
        int? code = null;
        string? diagnostic = null;
        try
        {
            await foreach (var ev in connection.ReadEventsAsync(linked.Token).ConfigureAwait(false))
                switch (ev)
                {
                    case SessionEvent.Output o:
                        await OnOutputAsync(o.StandardError ? ProcessOutputStream.Stderr : ProcessOutputStream.Stdout, o.Bytes, linked.Token).ConfigureAwait(false);
                        break;
                    case SessionEvent.Exited x:
                        code = x.Code;
                        kind = x.Signal is not null ? (_stopping ? ProcessCompletionKind.Stopped : ProcessCompletionKind.Killed)
                            : x.Code == 0 ? ProcessCompletionKind.Completed : ProcessCompletionKind.Exited;
                        if (x.Signal is { } s) diagnostic = $"ended by signal {s}";
                        break;
                    case SessionEvent.Lost:
                        kind = _stopping ? ProcessCompletionKind.Killed : ProcessCompletionKind.Faulted;
                        diagnostic ??= "the session launcher connection ended before the process exited";
                        break;
                }
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            kind = ProcessCompletionKind.TimedOut;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            kind = ProcessCompletionKind.Cancelled;
            if (_spec.Policy.StopOnRunCancellation) await connection.DisposeAsync().ConfigureAwait(false);
        }
        _output.Writer.TryComplete();
        _completion.TrySetResult(Result(kind, code, diagnostic));
    }

    private async ValueTask OnOutputAsync(ProcessOutputStream stream, byte[] bytes, CancellationToken ct)
    {
        var spec = stream == ProcessOutputStream.Stdout ? _spec.Io.StandardOutput : _spec.Io.StandardError;
        (stream == ProcessOutputStream.Stdout ? _stdout : _stderr).Add(bytes, spec.Capture ? spec.MaxCapturedBytes ?? int.MaxValue : 0);
        if (!spec.Stream) return;
        var chunk = new ProcessOutputChunk(Handle, stream, Interlocked.Increment(ref _sequence) - 1, DateTimeOffset.UtcNow, bytes, ProcessOutputChunkFlags.None);
        if (_sink is not null) await _sink.OnOutputAsync(chunk, ct).ConfigureAwait(false);
        else await _output.Writer.WriteAsync(chunk, ct).ConfigureAwait(false);
    }

    private ProcessInvocationResult Result(ProcessCompletionKind kind, int? code, string? diagnostic)
    {
        var now = DateTimeOffset.UtcNow;
        return new ProcessInvocationResult
        {
            SystemProcessId = _connection?.Pid,
            ProviderProcessId = _connection?.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ExitCode = code,
            CompletionKind = kind,
            StartedAt = _startedAt,
            ExitedAt = now,
            Duration = now - _startedAt,
            Output = new ProcessCapturedOutput
            {
                Stdout = _stdout.Output(),
                Stderr = _stderr.Output(),
                MergedStandardError = _spec.Io.MergeStandardError,
                OutputDrainTimeout = _spec.Policy.OutputDrainTimeout,
            },
            Diagnostics = diagnostic is null ? [] :
            [
                new Condition("SessionProcess", ConditionStatus.True, kind.ToString(), diagnostic, now, new ResourceGeneration(0),
                    kind is ProcessCompletionKind.FailedToStart or ProcessCompletionKind.Faulted ? DiagnosticSeverity.Error : DiagnosticSeverity.Info),
            ],
        };
    }

    private SessionLauncherConnection Connection() =>
        _connection ?? throw new InvalidOperationException("The session process has not started.");

    public async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        await Connection().WriteStdinAsync(bytes, cancellationToken).ConfigureAwait(false);

    public async ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) =>
        await Connection().CloseStdinAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default)
    {
        var name = signal.Name.ToUpperInvariant();
        var number = (name.StartsWith("SIG", StringComparison.Ordinal) ? name[3..] : name) switch
        {
            "HUP" => 1, "INT" => 2, "QUIT" => 3, "KILL" => 9, "USR1" => OperatingSystem.IsMacOS() ? 30 : 10,
            "USR2" => OperatingSystem.IsMacOS() ? 31 : 12, "TERM" => 15,
            var n when int.TryParse(n, out var v) => v,
            _ => throw new NotSupportedException($"signal {signal.Name}"),
        };
        await Connection().SignalAsync(number, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default)
    {
        var connection = Connection();
        if (_completion.Task.IsCompleted) return;
        _stopping = true;
        if (request.Kind is StopKind.Kill)
        {
            await connection.SignalAsync(9, cancellationToken).ConfigureAwait(false);
            return;
        }
        await connection.SignalAsync(15, cancellationToken).ConfigureAwait(false);
        try
        {
            await _completion.Task.WaitAsync(request.GracePeriod ?? _spec.Policy.Stop.GracePeriod, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (request.Kind is StopKind.GracefulThenKill) await connection.SignalAsync(9, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Session processes have no terminal.");

    public async ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) =>
        await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        if (_connection is { } c) await c.DisposeAsync().ConfigureAwait(false);
        if (_pump is not null)
        {
            try { await _pump.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private sealed class Captured
    {
        private readonly MemoryStream _bytes = new();
        private readonly object _lock = new();
        private long _observed;
        private bool _truncated;

        public void Add(byte[] bytes, int max)
        {
            lock (_lock)
            {
                _observed += bytes.Length;
                var room = (int)Math.Max(0, Math.Min(bytes.Length, max - _bytes.Length));
                _bytes.Write(bytes, 0, room);
                if (room < bytes.Length && max > 0) _truncated = true;
            }
        }

        public ProcessStreamOutput Output()
        {
            lock (_lock)
                return new ProcessStreamOutput
                {
                    CapturedBytes = _bytes.ToArray(),
                    BytesObserved = _observed,
                    BytesCaptured = _bytes.Length,
                    BytesDiscarded = Math.Max(0, _observed - _bytes.Length),
                    Truncated = _truncated,
                };
        }
    }
}
