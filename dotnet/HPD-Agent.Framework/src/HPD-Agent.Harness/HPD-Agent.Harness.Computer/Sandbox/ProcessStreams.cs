using HPD.Agent.ToolHarness.Computer.Remote;
using System.Threading.Channels;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

// Stream adapters over an Environment process handle (the Coding harness has its own internal pair,
// LanguageServer/EnvironmentProcessStreams.cs; kept separate so this package does not depend on it).

/// <summary>Writes to the process's stdin.</summary>
internal sealed class ProcessStdin(IProcessInvocationHandle process) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        process.WriteStdinAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        await process.WriteStdinAsync(buffer, cancellationToken).ConfigureAwait(false);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { process.CloseStdinAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
        }
        base.Dispose(disposing);
    }
}

/// <summary>Reads the process stdout; stderr chunks go to the diagnostics callback (the helper logs there).</summary>
internal sealed class ProcessStdout : Stream, IHelperOutput
{
    private readonly IProcessInvocationHandle _process;
    private readonly Action<string>? _stderr;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _pump;
    private byte[] _current = [];
    private int _offset;
    private string _said = "";
    private string? _failed;

    /// <inheritdoc/>
    public string Ending => string.Join(": ", new[] { "the helper process ended", _failed, _said.Trim() is { Length: > 0 } said ? said[Math.Max(0, said.Length - 400)..].ReplaceLineEndings(" ") : null }.Where(p => p is not null));

    public ProcessStdout(IProcessInvocationHandle process, Action<string>? stderr)
    {
        _process = process;
        _stderr = stderr;
        _pump = PumpAsync();
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_offset >= _current.Length)
        {
            if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) || !_chunks.Reader.TryRead(out _current!))
                return 0; // the process ended: end of stream
            _offset = 0;
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var chunk in _process.ReadOutputAsync(_stop.Token).ConfigureAwait(false))
            {
                if (chunk.Bytes.IsEmpty) continue;
                if (chunk.Stream == ProcessOutputStream.Stdout) await _chunks.Writer.WriteAsync(chunk.Bytes.ToArray(), _stop.Token).ConfigureAwait(false);
                else
                {
                    var text = System.Text.Encoding.UTF8.GetString(chunk.Bytes.Span);
                    // Its last words say why it ended.
                    var said = _said + text;
                    _said = said.Length > 2000 ? said[^2000..] : said;
                    _stderr?.Invoke(text);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { _failed = e.Message; _stderr?.Invoke($"helper output ended: {e.Message}"); }
        finally { _chunks.Writer.TryComplete(); }
    }

    private int _disposed;

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop.Cancel();
            _chunks.Writer.TryComplete();
            try { _pump.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
