namespace HPD.Environment.Runtime;

using System.Threading.Channels;
using HPD.Environment.Contracts;

/// <summary>
/// The input and output of one running service, for the one that owns it. A service that writes faster than its owner reads has to wait, as at
/// any pipe.
/// </summary>
internal sealed class ServicePipe
{
    private const int MostUnread = 64;

    private readonly string _service;
    private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateBounded<ReadOnlyMemory<byte>>(MostUnread);
    private readonly TaskCompletionSource<IProcessInvocationHandle> _process = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ReadOnlyMemory<byte> _rest;
    private int _taken;

    public ServicePipe(string service)
    {
        _service = service;
        Owner = new CarriedConnection(ReadAsync, WriteAsync, CloseAsync);
    }

    private CarriedConnection Owner { get; }

    /// <summary>The owner's side, which there is one of.</summary>
    public Stream Take() => Interlocked.Exchange(ref _taken, 1) == 0 ? Owner : throw new SandboxRequestException(
        SandboxErrorCodes.RequestInvalid, $"The pipe of service '{_service}' was opened already, and there is one.");

    public void Started(IProcessInvocationHandle process) => _process.TrySetResult(process);

    public async ValueTask ReceiveAsync(ProcessOutputChunk chunk, CancellationToken cancellationToken)
    {
        if (chunk.Bytes.IsEmpty)
            return;
        var bytes = (chunk.Flags & ProcessOutputChunkFlags.BorrowedBuffer) != 0 ? chunk.Bytes.ToArray() : chunk.Bytes;
        // It ends when nobody reads anymore, and the output is dropped.
        while (await _output.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false) && !_output.Writer.TryWrite(bytes));
    }

    /// <summary>No more comes from the service. What it wrote before can still be read.</summary>
    public void End()
    {
        _output.Writer.TryComplete();
        _process.TrySetCanceled();
    }

    private async ValueTask<int> ReadAsync(Memory<byte> into, CancellationToken cancellationToken)
    {
        while (_rest.IsEmpty)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                return 0;
            _output.Reader.TryRead(out _rest);
        }

        int size = Math.Min(_rest.Length, into.Length);
        _rest[..size].CopyTo(into);
        _rest = _rest[size..];
        return size;
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        try
        {
            if (_output.Reader.Completion.IsCompleted)
                throw new IOException("It was stopped.");
            await (await _process.Task.WaitAsync(cancellationToken).ConfigureAwait(false)).WriteStdinAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"Service '{_service}' has ended, or reads no more.", error);
        }
    }

    // The service sees the end of its input, and what it still writes is dropped.
    private async Task CloseAsync()
    {
        _output.Writer.TryComplete();
        try { await (await _process.Task.ConfigureAwait(false)).CloseStdinAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            // It has ended already.
        }
    }
}
