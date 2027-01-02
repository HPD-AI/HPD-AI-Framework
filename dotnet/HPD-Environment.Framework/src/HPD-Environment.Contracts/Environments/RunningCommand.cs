using System.Text;

namespace HPD.Environment.Contracts;

/// <summary>
/// A program that <see cref="AgentEnvironmentExtensions.StartAsync"/> started, and that runs until it ends, is stopped, or this is disposed.
/// Its output is taken as it comes, whether anybody asks for it or not.
/// </summary>
public sealed class RunningCommand : IAsyncDisposable
{
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(2), DisposeLimit = TimeSpan.FromSeconds(15);

    private readonly IProcessInvocationHandle _process;
    private readonly Taker _output;
    private readonly CancellationTokenSource _run;
    private readonly Task<CommandResult> _end;
    private volatile bool _stopped;
    private int _disposed;

    private RunningCommand(IProcessInvocationHandle process, Taker output, CancellationTokenSource run)
    {
        (_process, _output, _run) = (process, output, run);
        _end = EndAsync();
    }

    internal static async ValueTask<RunningCommand> StartAsync(
        IProcessProvider processes, ProcessInvocationSpec spec, int maxOutputBytes, CancellationToken cancellationToken)
    {
        var output = new Taker(maxOutputBytes);
        // Some providers end the program with the token of its start. This one is ours, and the caller's reaches it only until the program runs.
        var run = new CancellationTokenSource();
        try
        {
            using (cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), run))
                return new RunningCommand(await processes.StartAsync(spec, output, run.Token).ConfigureAwait(false), output, run);
        }
        catch
        {
            run.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>
    /// Waits until the program has written this, to either of its outputs, and gives the line that has it, or what there is of the line.
    /// What was written before counts too, as far as it is kept, and stays for everybody else.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The program ended and had not written it.</exception>
    public async Task<string> WaitForOutputAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var found = _output.Find(text, out var forget);
        try
        {
            await Task.WhenAny(found, _end).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (found.IsCompletedSuccessfully)
                return await found.ConfigureAwait(false);
            var end = await _end.ConfigureAwait(false);
            string why = end.ExitCode is { } code ? $"exit code {code}" : end.Ended.ToString();
            string[] parts = [end.Output.Trim(), end.Error.Trim(), .. end.Notes];
            string said = string.Join("\n", parts.Where(static one => one.Length > 0));
            throw new AgentEnvironmentException(EnvironmentErrorCodes.CommandEnded,
                $"The program ended ({why}) and had not written '{text}'.{(said.Length == 0 ? "" : $" It said: {(said.Length > 2000 ? "..." + said[^2000..] : said)}")}");
        }
        finally
        {
            forget();
        }
    }

    /// <summary>Gives the program input, as UTF-8.</summary>
    public ValueTask WriteAsync(string text, CancellationToken cancellationToken = default) =>
        _process.WriteStdinAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    /// <summary>Tells the program that no more input comes.</summary>
    public ValueTask CloseInputAsync(CancellationToken cancellationToken = default) => _process.CloseStdinAsync(cancellationToken);

    /// <summary>Waits until the program ends. Cancelling ends the wait and not the program.</summary>
    public Task<CommandResult> WaitAsync(CancellationToken cancellationToken = default) => _end.WaitAsync(cancellationToken);

    /// <summary>Asks the program to stop, ends it when it does not, and gives what it wrote.</summary>
    public async Task<CommandResult> StopAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(null, cancellationToken).ConfigureAwait(false);
        return await WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the program, when it still runs, and frees what is kept of it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        using (var limit = new CancellationTokenSource(DisposeLimit))
        {
            try
            {
                await StopAsync(DisposeGrace, limit.Token).ConfigureAwait(false);
                await _end.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or OperationCanceledException)
            {
                // Its sandbox has just ended, or does not answer. The program does not outlive it.
            }
        }

        await _process.DisposeAsync().ConfigureAwait(false);
        _ = _end.ContinueWith(static (_, run) => ((CancellationTokenSource)run!).Dispose(), _run, TaskScheduler.Default);
    }

    private async Task StopAsync(TimeSpan? grace, CancellationToken cancellationToken)
    {
        if (_end.IsCompleted)
            return;
        _stopped = true;
        await _process.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill, GracePeriod: grace), cancellationToken).ConfigureAwait(false);
    }

    private async Task<CommandResult> EndAsync()
    {
        var result = CommandResult.Of(await _process.WaitAsync(CancellationToken.None).ConfigureAwait(false));
        // What says why it did not start is no output of its own.
        if (result.Ended is ProcessCompletionKind.FailedToStart)
            return result with { Output = "", Error = "" };
        var (output, error, truncated) = _output.Read();
        bool stopped = _stopped && result.Ended is not ProcessCompletionKind.TimedOut;
        return result with
        {
            Ended = stopped ? ProcessCompletionKind.Stopped : result.Ended,
            ExitCode = stopped ? null : result.ExitCode,
            Output = output,
            Error = error,
            Truncated = truncated,
        };
    }

    /// <summary>Takes all output at once, so that no program waits for a reader, and keeps the end of it.</summary>
    private sealed class Taker(int maximum) : IProcessOutputSink
    {
        private const int LongestLine = 65_536;
        private readonly object _lock = new();
        private readonly Stream _output = new(maximum), _error = new(maximum);
        private readonly List<(string Text, TaskCompletionSource<string> Found)> _asked = [];

        public ValueTask OnOutputAsync(ProcessOutputChunk chunk, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                foreach (string line in (chunk.Stream is ProcessOutputStream.Stderr ? _error : _output).Add(chunk.Bytes))
                {
                    for (int i = _asked.Count - 1; i >= 0; i--)
                    {
                        if (!line.Contains(_asked[i].Text, StringComparison.Ordinal))
                            continue;
                        _asked[i].Found.TrySetResult(line.TrimEnd('\r'));
                        _asked.RemoveAt(i);
                    }
                }
            }

            return ValueTask.CompletedTask;
        }

        public Task<string> Find(string text, out Action forget)
        {
            var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if ((_output.LineWith(text) ?? _error.LineWith(text)) is { } line)
                    found.SetResult(line);
                else
                    _asked.Add((text, found));
            }

            forget = () =>
            {
                lock (_lock)
                    _asked.RemoveAll(one => one.Found == found);
            };
            return found.Task;
        }

        public (string Output, string Error, bool Truncated) Read()
        {
            lock (_lock)
                return (_output.Text(), _error.Text(), _output.Cut || _error.Cut);
        }

        private sealed class Stream(int maximum)
        {
            private readonly Queue<ReadOnlyMemory<byte>> _pieces = new();
            private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
            private readonly StringBuilder _line = new();
            private long _length;

            public bool Cut { get; private set; }

            /// <returns>The lines that are new or longer now, the last one perhaps not at its end.</returns>
            public List<string> Add(ReadOnlyMemory<byte> bytes)
            {
                // The piece is only lent.
                _pieces.Enqueue(bytes.ToArray());
                _length += bytes.Length;
                Cut |= _length > maximum;
                while (_length - _pieces.Peek().Length >= maximum)
                    _length -= _pieces.Dequeue().Length;

                char[] text = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
                _line.Append(text, 0, _decoder.GetChars(bytes.Span, text, flush: false));
                string[] lines = _line.ToString().Split('\n');
                _line.Clear().Append(lines[^1]);
                if (_line.Length > LongestLine)
                    _line.Remove(0, _line.Length - LongestLine / 2);
                return [.. lines.Where(static line => line.Length > 0)];
            }

            public string? LineWith(string text)
            {
                string all = Text();
                int at = all.IndexOf(text, StringComparison.Ordinal);
                if (at < 0)
                    return null;
                int start = at == 0 ? 0 : all.LastIndexOf('\n', at - 1) + 1, end = all.IndexOf('\n', at + text.Length);
                return all[start..(end < 0 ? all.Length : end)].TrimEnd('\r');
            }

            public string Text()
            {
                byte[] all = new byte[_length];
                int at = 0;
                foreach (var piece in _pieces)
                {
                    piece.Span.CopyTo(all.AsSpan(at));
                    at += piece.Length;
                }

                return OutputText.Read(all.AsSpan(Math.Max(0, all.Length - maximum)), endsCut: true, beginsCut: Cut);
            }
        }
    }
}
