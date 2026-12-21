using System.Net.Sockets;
using System.Text;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// One process started through an account's session launcher. Disposing it ends the connection, which kills the
/// process group if it is still running.
/// </summary>
internal sealed class SessionLauncherConnection : IAsyncDisposable
{
    private readonly Socket? _socket;
    private readonly Stream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public int Pid { get; private set; }

    private SessionLauncherConnection(Socket? socket, Stream stream)
    {
        _socket = socket;
        _stream = stream;
    }

    /// <summary>Connects to the launcher at <paramref name="socketPath"/> and starts the process.</summary>
    public static async Task<SessionLauncherConnection> StartAsync(string socketPath, SessionStart start, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
        }
        catch (SocketException e)
        {
            socket.Dispose();
            throw new IOException($"no session launcher answers at {socketPath} ({e.SocketErrorCode}): is the account logged in, with the launcher installed?", e);
        }
        return await StartAsync(socket, new NetworkStream(socket, ownsSocket: false), start, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Windows: connects to the agent account's launcher pipe (<see cref="WindowsSessionPipe"/>), checked to be the
    /// account's and served from <paramref name="sessionId"/>, and starts the process.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task<SessionLauncherConnection> StartOnPipeAsync(string account, System.Security.Principal.SecurityIdentifier agent,
        int? sessionId, SessionStart start, CancellationToken ct)
    {
        var pipe = await WindowsSessionPipe.ConnectAsync(account, agent, sessionId, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return await StartAsync(null, pipe, start, ct).ConfigureAwait(false);
    }

    /// <summary>Starts the process over an already connected stream (tests).</summary>
    internal static async Task<SessionLauncherConnection> StartAsync(Socket? socket, Stream stream, SessionStart start, CancellationToken ct)
    {
        var connection = new SessionLauncherConnection(socket, stream);
        try
        {
            await SessionLauncherProtocol.WriteAsync(stream, SessionFrame.Start, start.Encode(), ct).ConfigureAwait(false);
            var reply = await SessionLauncherProtocol.ReadAsync(stream, ct).ConfigureAwait(false);
            switch (reply)
            {
                case { Kind: SessionFrame.Started } started:
                    connection.Pid = SessionLauncherProtocol.Int(started.Payload);
                    return connection;
                case { Kind: SessionFrame.Error } error:
                    throw new IOException($"the session launcher could not start {start.Arguments[0]}: {Encoding.UTF8.GetString(error.Payload)}");
                case null:
                    throw new IOException("the session launcher closed the connection (refused by its peer check?)");
                default:
                    throw new InvalidDataException($"the session launcher answered {reply.Value.Kind} to a start");
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Output and the exit, in order, until the process has exited or the connection ends.</summary>
    public async IAsyncEnumerable<SessionEvent> ReadEventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            (SessionFrame Kind, byte[] Payload)? frame;
            try { frame = await SessionLauncherProtocol.ReadAsync(_stream, ct).ConfigureAwait(false); }
            catch (IOException) { frame = null; }
            if (frame is not { } f) { yield return new SessionEvent.Lost(); yield break; }
            switch (f.Kind)
            {
                case SessionFrame.Stdout: yield return new SessionEvent.Output(false, f.Payload); break;
                case SessionFrame.Stderr: yield return new SessionEvent.Output(true, f.Payload); break;
                case SessionFrame.Exited:
                    var (code, signal) = SessionLauncherProtocol.Exit(f.Payload);
                    yield return new SessionEvent.Exited(code, signal);
                    yield break;
            }
        }
    }

    public Task WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct) => Send(SessionFrame.Stdin, bytes, ct);

    public Task CloseStdinAsync(CancellationToken ct) => Send(SessionFrame.StdinEnd, ReadOnlyMemory<byte>.Empty, ct);

    public Task SignalAsync(int signal, CancellationToken ct) => Send(SessionFrame.Signal, SessionLauncherProtocol.Int(signal), ct);

    private async Task Send(SessionFrame kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await SessionLauncherProtocol.WriteAsync(_stream, kind, payload, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { _socket?.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
        await _stream.DisposeAsync().ConfigureAwait(false);
        _socket?.Dispose();
    }
}

internal abstract record SessionEvent
{
    public sealed record Output(bool StandardError, byte[] Bytes) : SessionEvent;
    public sealed record Exited(int? Code, int? Signal) : SessionEvent;
    /// <summary>The connection ended without an exit (the launcher died, or the session went away).</summary>
    public sealed record Lost : SessionEvent;
}
