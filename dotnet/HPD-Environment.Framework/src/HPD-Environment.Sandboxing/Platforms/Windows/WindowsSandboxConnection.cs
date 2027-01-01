namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.IO.Pipelines;
using System.Runtime.Versioning;

/// <summary>
/// A connection to a port in a sandbox, which nothing outside of it can open: a program inside (<c>hpd-sandbox-relay</c>) does, and this is its
/// input and output.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSandboxConnection : Stream
{
    private readonly WindowsRestrictedProcess _process;
    private readonly Pipe _arrived = new();
    private readonly Stream _reading;
    private int _disposed;

    private WindowsSandboxConnection(WindowsRestrictedProcess process)
    {
        _process = process;
        _reading = _arrived.Reader.AsStream();
        // Such a pipe can only be read by a thread that waits, and the shared ones are for others.
        new Thread(Receive) { IsBackground = true, Name = "hpd-sandbox-connection" }.Start();
    }

    /// <param name="programs">The folder with the program, which the sandbox can read.</param>
    /// <param name="temporary">Where it may write.</param>
    /// <exception cref="IOException">Nothing answers there.</exception>
    public static Task<Stream> OpenAsync(WindowsConfinement sandbox, string programs, string temporary, int port, CancellationToken cancellationToken)
    {
        var process = WindowsNetworkRelay.StartProgram(sandbox, programs, temporary, SandboxPorts.Name(port));
        // It says one short line at most.
        var reason = Task.Factory.StartNew(() => new StreamReader(process.StandardError!).ReadToEnd(),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return SandboxPorts.AnsweredAsync(new WindowsSandboxConnection(process), port, cancellationToken, reason);
    }

    private void Receive()
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                int read = _process.StandardOutput.Read(_arrived.Writer.GetSpan(32 * 1024));
                if (read == 0)
                    break;
                _arrived.Writer.Advance(read);
                // Waits while nobody reads, and so does the program inside.
                if (_arrived.Writer.FlushAsync().AsTask().GetAwaiter().GetResult().IsCompleted)
                    break;
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            failure = Volatile.Read(ref _disposed) != 0 ? null : error;
        }

        _arrived.Writer.Complete(failure);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reading.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _reading.ReadAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => _reading.Read(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _process.StandardInput.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _process.StandardInput.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => _process.StandardInput.Write(buffer, offset, count);

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // Its end ends the reads that are under way, which closing the pipe would wait for.
            _process.StopProcessTree();
            _reading.Dispose();
            _process.Dispose();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
