using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Environment.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HPD.Agent.MCP;

/// <summary>Speaks to a local server over its input and output, wherever it runs. The server ends with the session.</summary>
internal sealed class McpPipeClientTransport(string name, IAgentCompanion server) : IClientTransport
{
    public string Name => name;

    public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ITransport>(new McpPipeTransport(name, server));
    }
}

internal sealed class McpPipeTransportException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>One JSON-RPC message per line, in both directions.</summary>
internal sealed class McpPipeTransport : ITransport
{
    internal const int MaximumMessageBytes = 4 * 1024 * 1024;

    private readonly string _name;
    private readonly IAgentCompanion _server;
    private readonly int _maximumMessageBytes;
    private readonly Channel<JsonRpcMessage> _messages = Channel.CreateUnbounded<JsonRpcMessage>();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Task _readTask;
    private int _disposed;

    internal McpPipeTransport(string name, IAgentCompanion server, int maximumMessageBytes = MaximumMessageBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessageBytes);
        (_name, _server, _maximumMessageBytes) = (name, server, maximumMessageBytes);
        _readTask = Task.Run(() => ReadMessagesAsync(_disposeCts.Token), CancellationToken.None);
    }

    public string? SessionId { get; set; }

    public ChannelReader<JsonRpcMessage> MessageReader => _messages.Reader;

    public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var json = JsonSerializer.Serialize(message, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _server.Pipe.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), cancellationToken).ConfigureAwait(false);
            await _server.Pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        await _readTask.ConfigureAwait(false);
        _disposeCts.Dispose();
    }

    private async Task ReadMessagesAsync(CancellationToken cancellationToken)
    {
        var line = new ArrayBufferWriter<byte>();
        var buffer = new byte[16 * 1024];
        try
        {
            while (await _server.Pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is var read and > 0)
            {
                var rest = buffer.AsMemory(0, read);
                for (int end; (end = rest.Span.IndexOf((byte)'\n')) >= 0; rest = rest[(end + 1)..])
                {
                    Append(line, rest.Span[..end]);
                    Receive(line.WrittenSpan);
                    line.Clear();
                }
                Append(line, rest.Span);
            }

            if (line.WrittenCount != 0)
                throw new McpPipeTransportException($"MCP server '{_name}' ended in the middle of a JSON-RPC message.");
            _messages.Writer.TryComplete();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { _messages.Writer.TryComplete(); }
        catch (Exception error)
        {
            _messages.Writer.TryComplete(error as McpPipeTransportException ??
                new McpPipeTransportException($"MCP server '{_name}' wrote something that is not the protocol to its output.", error));
        }
    }

    private void Append(ArrayBufferWriter<byte> line, ReadOnlySpan<byte> bytes)
    {
        if (line.WrittenCount + bytes.Length > _maximumMessageBytes)
            throw new McpPipeTransportException($"MCP server '{_name}' sent a message larger than {_maximumMessageBytes} bytes.");
        line.Write(bytes);
    }

    private void Receive(ReadOnlySpan<byte> bytes)
    {
        if (bytes.TrimEnd((byte)'\r') is not { IsEmpty: false } message)
            return;
        _messages.Writer.TryWrite((JsonRpcMessage?)JsonSerializer.Deserialize(
            message, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage))) ?? throw new JsonException("The message is null."));
    }
}
