namespace HPD.Agent.ToolHarness.Coding.Tests;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HPD.Environment.Contracts;

/// <summary>Processes that speak the language server protocol: every message goes to <paramref name="answer"/>, which publishes, complains or ends.</summary>
internal sealed class FakeLanguageServer(Action<FakeLanguageServer.Running, string, JsonNode> answer) : IProcessProvider
{
    public ConcurrentQueue<Running> Started { get; } = [];

    /// <summary>What a program that the harness runs beside the server prints.</summary>
    public string Prints { get; init; } = "";

    public ProviderId ProviderId { get; } = new("hpd.execution.test");

    /// <summary>A server that starts, and leaves the rest to <paramref name="answer"/>.</summary>
    public static FakeLanguageServer ThatStarts(Action<Running, string, JsonNode> answer, string capabilities = "{}") => new((server, method, message) =>
    {
        if (method == "initialize")
            server.Answer(message, $$"""{"capabilities":{{capabilities}}}""");
        else if (method == "shutdown")
            server.Answer(message, "null");
        else
            answer(server, method, message);
    });

    public ValueTask<IProcessInvocationHandle> StartAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default)
    {
        var process = new Running(spec, answer);
        Started.Enqueue(process);
        return ValueTask.FromResult<IProcessInvocationHandle>(process);
    }

    public ValueTask<ProcessInvocationResult> RunAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Result(0, Prints));

    public ValueTask SignalAsync(TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask ResizeTerminalAsync(TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<ProcessInvocationResult> WaitAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    private static ProcessInvocationResult Result(int exitCode, string output) => new()
    {
        ExitCode = exitCode,
        CompletionKind = ProcessCompletionKind.Exited,
        Output = new ProcessCapturedOutput
        {
            Stdout = new ProcessStreamOutput { CapturedBytes = Encoding.UTF8.GetBytes(output) },
            Stderr = new ProcessStreamOutput(),
        },
    };

    internal sealed class Running(ProcessInvocationSpec spec, Action<Running, string, JsonNode> answer) : IProcessInvocationHandle
    {
        private readonly Channel<ProcessOutputChunk> _output = Channel.CreateUnbounded<ProcessOutputChunk>();
        private readonly TaskCompletionSource<ProcessInvocationResult> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte> _input = [];
        private long _sequence;

        /// <summary>The messages the server got.</summary>
        public ConcurrentQueue<(string Method, JsonNode Message)> Messages { get; } = [];

        /// <summary>What the server was answered.</summary>
        public ConcurrentQueue<JsonNode> Answers { get; } = [];

        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }

        public TargetHandle<ProcessInvocation> Handle { get; } = new(
            new TargetRoute { Kind = new TargetKind("process"), Scope = spec.Target.Route.Scope, ProviderId = spec.Target.Route.ProviderId },
            TargetHandleLifetime.LiveCapability,
            TargetHandleAuthority.Observe | TargetHandleAuthority.Control | TargetHandleAuthority.Invoke);

        public ResourceRef<ProcessInvocation>? Resource => null;
        public ProcessInvocationSpec Spec { get; } = spec;

        public void Answer(JsonNode request, string result) => Send($$"""{"jsonrpc":"2.0","id":{{request["id"]}},"result":{{result}}}""");

        public void Refuse(JsonNode request, string reason) =>
            Send($$$"""{"jsonrpc":"2.0","id":{{{request["id"]}}},"error":{"code":-32802,"message":"{{{reason}}}"}}""");

        public void Send(string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            Write(ProcessOutputStream.Stdout, [.. Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), .. body]);
        }

        public void Complain(string text) => Write(ProcessOutputStream.Stderr, Encoding.UTF8.GetBytes(text));

        public void End(int exitCode)
        {
            _end.TrySetResult(Result(exitCode, ""));
            _output.Writer.TryComplete();
        }

        public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            if (_end.Task.IsCompleted)
                throw new IOException("Broken pipe");
            _input.AddRange(bytes.Span);
            while (Encoding.ASCII.GetString([.. _input]) is var text && text.IndexOf("\r\n\r\n", StringComparison.Ordinal) is > 0 and var header)
            {
                var length = int.Parse(text["Content-Length: ".Length..text.IndexOf("\r\n", StringComparison.Ordinal)]);
                if (_input.Count < header + 4 + length)
                    break;
                var message = JsonNode.Parse(_input.GetRange(header + 4, length).ToArray())!;
                _input.RemoveRange(0, header + 4 + length);
                if (message["method"]?.GetValue<string>() is not { } method)
                {
                    Answers.Enqueue(message);
                    continue;
                }
                Messages.Enqueue((method, message));
                answer(this, method, message);
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default)
        {
            Stopped = true;
            End(0);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) => new(_end.Task.WaitAsync(cancellationToken));

        public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken))
                yield return chunk;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private void Write(ProcessOutputStream stream, byte[] bytes) => _output.Writer.TryWrite(new ProcessOutputChunk(
            Handle, stream, Interlocked.Increment(ref _sequence), DateTimeOffset.UtcNow, bytes, ProcessOutputChunkFlags.None));
    }
}
