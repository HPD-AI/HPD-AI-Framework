using System.Runtime.CompilerServices;
using System.Text;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Serialization;

namespace HPD.Agent.TUI.Tests.Infrastructure;

/// <summary>How a test cuts the observations that are open, the same way in either hosting mode.</summary>
public interface IObservationFaults
{
    /// <summary>How many observation reads have started since the host was created.</summary>
    int Started { get; }

    /// <summary>How many observation reads are in progress.</summary>
    int Open { get; }

    /// <summary>Cuts every open read as a lost connection does: the reader sees an I/O failure and must reconnect.</summary>
    void Drop();

    /// <summary>Ends every open read the way the server ends a reader that fell behind: a terminal fell-behind at the last cursor read.</summary>
    void FellBehind();
}

/// <summary>The kinds of fault a test can inject into an open observation.</summary>
public enum ObservationFaultKind
{
    Drop,
    FellBehind
}

/// <summary>Registers the reads in progress and cuts them on request; shared by the in-process wrapper and the HTTP handler.</summary>
internal sealed class ObservationFaultRegistry : IObservationFaults
{
    private readonly object _gate = new();
    private readonly List<Action<ObservationFaultKind>> _open = [];
    private int _started;


    public int Started => Volatile.Read(ref _started);

    public int Open
    {
        get
        {
            lock (_gate)
                return _open.Count;
        }
    }

    public void Drop() => Cut(ObservationFaultKind.Drop);

    public void FellBehind() => Cut(ObservationFaultKind.FellBehind);

    internal IDisposable Register(Action<ObservationFaultKind> cut)
    {
        Interlocked.Increment(ref _started);
        lock (_gate)
            _open.Add(cut);
        return new Registration(this, cut);
    }

    private void Cut(ObservationFaultKind kind)
    {
        Action<ObservationFaultKind>[] open;
        lock (_gate)
            open = [.. _open];
        foreach (var cut in open)
            cut(kind);
    }

    private sealed class Registration(ObservationFaultRegistry owner, Action<ObservationFaultKind> cut) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                owner._open.Remove(cut);
        }
    }
}

/// <summary>An in-process observation whose open read a test can cut.</summary>
internal sealed class FaultableObservation(IThreadSetObservation inner, ObservationFaultRegistry faults) : IThreadSetObservation
{
    public ThreadSetScope Scope => inner.Scope;

    public AgentEventCodec EventCodec => inner.EventCodec;

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public async IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
        ThreadSetReadStart? from = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var cut = new CancellationTokenSource();
        var kind = ObservationFaultKind.Drop;
        using var registration = faults.Register(requested =>
        {
            kind = requested;
            cut.Cancel();
        });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cut.Token);
        var cursor = ThreadSetCursor.Start;
        await using var deliveries = inner.ReadAsync(from, linked.Token).GetAsyncEnumerator(linked.Token);
        while (true)
        {
            ThreadSetDelivery item;
            try
            {
                if (!await deliveries.MoveNextAsync().ConfigureAwait(false))
                    yield break;
                item = deliveries.Current;
            }
            catch (OperationCanceledException) when (cut.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw kind == ObservationFaultKind.Drop
                    ? new IOException("The observation was cut by the test.")
                    : new ThreadSetObservationFellBehindException(cursor);
            }
            cursor = item.Cursor;
            yield return item;
        }
    }
}

/// <summary>
/// Sits under the remote client's <see cref="HttpClient"/>: a thread's SSE <c>/events</c> response can be cut as a lost
/// connection, or ended with the fell-behind terminal event the server writes (at the last id the stream carried).
/// </summary>
internal sealed class SseFaultHandler(HttpMessageHandler inner, ObservationFaultRegistry faults) : DelegatingHandler(inner)
{
    /// <summary>Holds each event-stream request back before it reaches the server (a slow connection).</summary>
    public TimeSpan ConnectDelay { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ConnectDelay > TimeSpan.Zero && IsThreadEvents(request))
            await Task.Delay(ConnectDelay, cancellationToken).ConfigureAwait(false);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!IsThreadEvents(request) || !response.IsSuccessStatusCode)
            return response;

        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var faultable = new FaultableSseStream(body, faults);
        var content = new StreamContent(faultable);
        foreach (var header in response.Content.Headers)
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = content;
        return response;
    }

    /// <summary>A thread's SSE route, <c>.../threads/{id}/events</c> (not the server's event catalog).</summary>
    private static bool IsThreadEvents(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get &&
        request.RequestUri!.AbsolutePath.Contains("/threads/", StringComparison.Ordinal) &&
        request.RequestUri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal);

    private sealed class FaultableSseStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationTokenSource _cut = new();
        private readonly IDisposable _registration;
        private readonly StringBuilder _line = new();
        private ObservationFaultKind _kind;
        private string? _lastId;
        private byte[]? _terminal;
        private int _terminalOffset;

        public FaultableSseStream(Stream inner, ObservationFaultRegistry faults)
        {
            _inner = inner;
            _registration = faults.Register(kind =>
            {
                _kind = kind;
                try
                {
                    _cut.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_terminal is not null)
                return CopyTerminal(buffer.Span);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cut.Token);
            try
            {
                var read = await _inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
                Track(buffer.Span[..read]);
                return read;
            }
            catch (OperationCanceledException) when (_cut.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                if (_kind == ObservationFaultKind.Drop)
                    throw new IOException("The connection was cut by the test.");
                // The server's terminal event: the last id the stream carried is the cursor to resume from.
                _terminal = Encoding.UTF8.GetBytes(
                    $"event: fell-behind\ndata: {{\"cursor\":\"{_lastId}\"}}\n\n");
                return CopyTerminal(buffer.Span);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int CopyTerminal(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, _terminal!.Length - _terminalOffset);
            _terminal.AsSpan(_terminalOffset, count).CopyTo(destination);
            _terminalOffset += count;
            return count;
        }

        private void Track(ReadOnlySpan<byte> bytes)
        {
            foreach (var chunk in Encoding.UTF8.GetString(bytes))
            {
                if (chunk == '\n')
                {
                    var line = _line.ToString().TrimEnd('\r');
                    _line.Clear();
                    if (line.StartsWith("id:", StringComparison.Ordinal))
                        _lastId = line[3..].Trim();
                }
                else
                {
                    _line.Append(chunk);
                }
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _registration.Dispose();
                _cut.Dispose();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
