using System.Diagnostics;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using ModelContextProtocol.Client;

namespace HPD.Agent.MCP;

/// <summary>
/// A server on the application's machine, with the rights of the application: for a server that the application allowed there by name, or a
/// runtime without environments.
/// </summary>
internal sealed class McpHostServer : IAgentCompanion
{
    private const int MostErrors = 2048;
    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private readonly StringBuilder _errors = new();
    private readonly Task _readErrors;
    private volatile bool _outputEnded;
    private volatile string? _reason;
    private int _disposed;

    private McpHostServer(Process process)
    {
        _process = process;
        Pipe = new Duplex(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, () => _outputEnded = true);
        _readErrors = ReadErrorsAsync();
    }

    public Stream Pipe { get; }

    public static McpHostServer Start(AgentCompanionRequest request)
    {
        var command = HostCommand.Resolve(request.Command);
        var start = new ProcessStartInfo(command[0], command.Skip(1))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = request.WorkingDirectory ?? "",
        };
        start.Environment.Clear();
        foreach (var (name, value) in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            start.Environment[name] = value;
        // A batch file names its own program without a path too, and Windows would look for it in the current folder first.
        if (OperatingSystem.IsWindows())
            start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        foreach (var (name, value) in request.Environment)
            start.Environment[name] = value;
        return new McpHostServer(Process.Start(start) ?? throw new InvalidOperationException($"'{command[0]}' did not start."));
    }

    public async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return _reason ?? "It was ended.";
        if (!_process.HasExited)
        {
            if (!_outputEnded)
                return null;
            // Its output ends a moment before it does. One that goes on without output cannot answer any more either.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EndTimeout);
            try { await _process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return "It closed its output."; }
        }

        // What it wrote last may still be on its way. A program it left behind can hold the pipe open.
        await Task.WhenAny(_readErrors, Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken)).ConfigureAwait(false);
        string errors;
        lock (_errors)
            errors = _errors.ToString().Trim();
        return $"It ended with code {_process.ExitCode}{(errors.Length > 0 ? $": {errors}" : ".")}";
    }

    public async ValueTask DisposeAsync()
    {
        // Who closes one that ended by itself can still ask why.
        _reason ??= await FindEndAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        // The end of its input tells it to end.
        try { _process.StandardInput.Close(); }
        catch (IOException) { }
        using (var limit = new CancellationTokenSource(EndTimeout))
        {
            try { await _process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        // Also when it has ended: on Windows the ones it started are found by it as long as it is held.
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        _process.Dispose();
    }

    private async Task ReadErrorsAsync()
    {
        var buffer = new char[1024];
        try
        {
            while (await _process.StandardError.ReadAsync(buffer).ConfigureAwait(false) is var read and > 0)
            {
                lock (_errors)
                {
                    _errors.Append(buffer, 0, read);
                    if (_errors.Length > MostErrors)
                        _errors.Remove(0, _errors.Length - MostErrors);
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private sealed class Duplex(Stream output, Stream input, Action outputEnded) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => input.WriteAsync(buffer, cancellationToken);
        public override Task FlushAsync(CancellationToken cancellationToken) => input.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => Ended(output.Read(buffer, offset, count));
        public override void Write(byte[] buffer, int offset, int count) => input.Write(buffer, offset, count);
        public override void Flush() => input.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Ended(await output.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        private int Ended(int read)
        {
            if (read == 0)
                outputEnded();
            return read;
        }
    }
}
