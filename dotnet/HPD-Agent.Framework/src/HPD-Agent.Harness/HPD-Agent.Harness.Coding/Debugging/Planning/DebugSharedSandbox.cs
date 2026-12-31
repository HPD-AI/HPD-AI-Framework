using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

/// <summary>
/// Runs a program and the debugger that attaches to it in one sandbox. Every process that is started on its own gets process ids and a
/// temporary directory of its own, so a debugger started later could not see the program.
/// </summary>
/// <remarks>
/// One shell starts the program in the background and waits for a line on its input: the command of the debugger, which is known only once the
/// program has said which process to attach to. From then on the shell's input and output are the debugger's. The program writes to the
/// shell's error stream, on which the shell also says when either of the two has ended.
/// </remarks>
internal sealed class DebugSharedSandbox : IProcessProvider
{
    private readonly IProcessProvider _inner;
    private readonly IProcessInvocationHandle _process;
    private readonly string _mark;
    private readonly Part _program;
    private readonly Part _debugger;
    private int _debuggerStarted;

    private DebugSharedSandbox(IProcessProvider inner, IProcessInvocationHandle process, string mark)
    {
        _inner = inner;
        _process = process;
        _mark = mark;
        _program = new Part(process, Channel.CreateUnbounded<ProcessOutputChunk>(), ownsProcess: true);
        // The debugger has to wait while nobody reads its answers.
        _debugger = new Part(process, Channel.CreateBounded<ProcessOutputChunk>(64), ownsProcess: false);
        _ = PumpAsync();
    }

    /// <summary>The program. Stopping it stops everything in the sandbox.</summary>
    internal IProcessInvocationHandle Program => _program;

    public ProviderId ProviderId => _inner.ProviderId;

    /// <summary>Starts the program in a sandbox that the debugger can join.</summary>
    internal static async ValueTask<DebugSharedSandbox> StartProgramAsync(
        IProcessProvider provider, ProcessInvocationSpec program, CancellationToken cancellationToken)
    {
        var mark = "hpd-debug-" + Guid.NewGuid().ToString("N");
        IProcessInvocationHandle process = await provider.StartAsync(program with
        {
            Command = new ProcessCommandSpec
            {
                FileName = "sh",
                Arguments = ["-c", Script(mark, CommandLine(program.Command))],
                WorkingDirectory = program.Command.WorkingDirectory,
            },
            Io = new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                LogPolicy = new ProcessLogPolicy { RetainOutputEvents = false },
            },
        }, output: null, cancellationToken).ConfigureAwait(false);
        return new DebugSharedSandbox(provider, process, mark);
    }

    /// <summary>Starts the debugger beside the program.</summary>
    public async ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (Interlocked.Exchange(ref _debuggerStarted, 1) != 0)
            throw new InvalidOperationException("The program already has its debugger.");
        await _process.WriteStdinAsync(Encoding.UTF8.GetBytes(CommandLine(spec.Command) + "\n"), cancellationToken).ConfigureAwait(false);
        return _debugger;
    }

    public ValueTask<ProcessInvocationResult> RunAsync(
        ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) =>
        _inner.RunAsync(spec, output, cancellationToken);

    public ValueTask SignalAsync(
        TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) =>
        _inner.SignalAsync(process, signal, cancellationToken);

    public ValueTask ResizeTerminalAsync(
        TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) =>
        _inner.ResizeTerminalAsync(process, size, cancellationToken);

    public ValueTask<ProcessInvocationResult> WaitAsync(
        TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) =>
        _inner.WaitAsync(process, cancellationToken);

    public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(
        TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) =>
        _inner.ReadOutputAsync(process, cancellationToken);

    // The program must not wait for the input, which is the debugger's. The shell is process 1 of its sandbox, which only obeys signals it handles.
    private static string Script(string mark, string program) => $$"""
        trap 'exit 143' TERM INT
        { {{program}}; printf '\n{{mark}} program %d\n' "$?"; } </dev/null >&2 &
        IFS= read -r debugger || exit 1
        eval "$debugger"
        printf '\n{{mark}} debugger %d\n' "$?" >&2
        wait
        """;

    private static string CommandLine(ProcessCommandSpec command)
    {
        var line = new StringBuilder("(");
        if (command.WorkingDirectory is { } directory)
            line.Append("cd ").Append(Quote(directory)).Append(" && ");
        foreach (var (name, value) in command.Environment)
            if (value is null)
                line.Append("unset ").Append(Variable(name)).Append(" && ");
            else
                line.Append("export ").Append(Variable(name)).Append('=').Append(Quote(value)).Append(" && ");
        line.Append("exec ").Append(Quote(command.FileName));
        foreach (var argument in command.Arguments)
            line.Append(' ').Append(Quote(argument));
        return line.Append(')').ToString();
    }

    private static string Variable(string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(static letter => char.IsAsciiLetterOrDigit(letter) || letter == '_')
            ? name
            : throw new InvalidOperationException($"'{name}' cannot be the name of an environment variable.");

    private static string Quote(string text) =>
        text.AsSpan().IndexOfAny('\n', '\0') < 0
            ? "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'"
            : throw new InvalidOperationException("The command of a debugger must be on one line.");

    private async Task PumpAsync()
    {
        Exception? failure = null;
        try
        {
            var ends = new EndMarks(_mark);
            await foreach (var chunk in _process.ReadOutputAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (chunk.Stream == ProcessOutputStream.Stdout)
                {
                    // Before the debugger there is only the program.
                    await (Volatile.Read(ref _debuggerStarted) == 0 ? _program : _debugger).WriteAsync(Copy(chunk, chunk.Bytes)).ConfigureAwait(false);
                    continue;
                }

                foreach (var (bytes, ended, exitCode) in ends.Read(chunk.Bytes.Span))
                {
                    if (!bytes.IsEmpty)
                    {
                        await _program.WriteAsync(Copy(chunk, bytes) with { Stream = ProcessOutputStream.Stdout }).ConfigureAwait(false);
                        // What a debugger complains about is among this; it is only looked at when the debugger fails.
                        if (Volatile.Read(ref _debuggerStarted) != 0)
                            await _debugger.WriteAsync(Copy(chunk, bytes)).ConfigureAwait(false);
                    }
                    if (ended is "program") _program.End(exitCode);
                    if (ended is "debugger") _debugger.End(exitCode);
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        _program.Close(failure);
        _debugger.Close(failure);
    }

    private static ProcessOutputChunk Copy(ProcessOutputChunk chunk, ReadOnlyMemory<byte> bytes) =>
        chunk with { Bytes = bytes.ToArray(), Flags = chunk.Flags & ~ProcessOutputChunkFlags.BorrowedBuffer };

    /// <summary>Takes the shell's own lines out of what the program writes, also when one arrives in pieces.</summary>
    internal sealed class EndMarks(string mark)
    {
        private readonly byte[] _start = Encoding.ASCII.GetBytes($"\n{mark} ");
        private byte[] _held = [];

        internal IReadOnlyList<(ReadOnlyMemory<byte> Bytes, string? Ended, int ExitCode)> Read(ReadOnlySpan<byte> next)
        {
            var found = new List<(ReadOnlyMemory<byte>, string?, int)>();
            byte[] all = [.. _held, .. next];
            ReadOnlyMemory<byte> rest = all;
            while (true)
            {
                var at = rest.Span.IndexOf(_start);
                if (at < 0)
                {
                    var keep = PartialStart(rest.Span);
                    if (rest.Length > keep) found.Add((rest[..^keep], null, 0));
                    _held = rest[^keep..].ToArray();
                    return found;
                }

                var line = rest[(at + _start.Length)..];
                var end = line.Span.IndexOf((byte)'\n');
                if (end < 0)
                {
                    if (at > 0) found.Add((rest[..at], null, 0));
                    _held = rest[at..].ToArray();
                    return found;
                }

                var words = Encoding.ASCII.GetString(line.Span[..end]).Split(' ');
                found.Add((rest[..at], words[0], int.Parse(words[1], System.Globalization.CultureInfo.InvariantCulture)));
                rest = line[(end + 1)..];
            }
        }

        private int PartialStart(ReadOnlySpan<byte> text)
        {
            for (var length = Math.Min(text.Length, _start.Length - 1); length > 0; length--)
                if (text[^length..].SequenceEqual(_start.AsSpan(0, length)))
                    return length;
            return 0;
        }
    }

    /// <summary>One of the two processes, as if it had been started on its own.</summary>
    private sealed class Part(IProcessInvocationHandle process, Channel<ProcessOutputChunk> output, bool ownsProcess) : IProcessInvocationHandle
    {
        private readonly TaskCompletionSource<int?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TargetHandle<ProcessInvocation> Handle => process.Handle;
        public ResourceRef<ProcessInvocation>? Resource => process.Resource;
        public ProcessInvocationSpec Spec => process.Spec;

        internal async ValueTask WriteAsync(ProcessOutputChunk chunk)
        {
            try { await output.Writer.WriteAsync(chunk).ConfigureAwait(false); }
            catch (ChannelClosedException) { } // it has ended; a process it left behind still writes
        }

        internal void End(int exitCode)
        {
            _ended.TrySetResult(exitCode);
            output.Writer.TryComplete();
        }

        internal void Close(Exception? failure)
        {
            _ended.TrySetResult(null);
            output.Writer.TryComplete(failure);
        }

        public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
            process.WriteStdinAsync(bytes, cancellationToken);

        public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) => process.CloseStdinAsync(cancellationToken);

        public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) =>
            process.SignalAsync(signal, cancellationToken);

        public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) =>
            process.ResizeTerminalAsync(size, cancellationToken);

        public async ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default)
        {
            if (!ownsProcess)
            {
                if (_ended.Task.IsCompleted) return;
                try
                {
                    // A debugger ends when nobody can talk to it any more. The program may still have something to say.
                    await process.CloseStdinAsync(cancellationToken).ConfigureAwait(false);
                    await _ended.Task.WaitAsync(request.GracePeriod ?? TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                }
            }
            await process.StopAsync(request, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) =>
            await _ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false) is { } exitCode
                ? new ProcessInvocationResult
                {
                    ExitCode = exitCode,
                    CompletionKind = ProcessCompletionKind.Exited,
                    Output = new ProcessCapturedOutput { Stdout = new ProcessStreamOutput(), Stderr = new ProcessStreamOutput() },
                }
                : await process.WaitAsync(cancellationToken).ConfigureAwait(false);

        public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }

        public ValueTask DisposeAsync() => ownsProcess ? process.DisposeAsync() : ValueTask.CompletedTask;
    }
}
