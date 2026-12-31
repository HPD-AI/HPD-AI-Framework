using System.Text.Json;
using HPD.Agent;
using HPD.Agent.MCP;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// An MCP server driving the task's desktop in place of the computer harness, so other tools meet the same tasks, model,
/// turns and judges. The server runs in the desktop's own session, beside the apps, as on a real desktop: a process of its
/// own in the unit would not see the apps' processes, which such servers expect to. A socket in the unit carries its stdio.
/// </summary>
internal static class McpDesktop
{
    private const string Socket = "/tmp/mcp.sock";

    /// <summary>The manifest's one server, as an app of the desktop.</summary>
    public static DesktopApp Server(string manifest)
    {
        var server = Read(manifest);
        string[] environment = [.. (server.Environment ?? []).Select(e => $"{e.Key}={e.Value}")];
        return new DesktopApp("mcp", ["socat", $"UNIX-LISTEN:{Socket}", $"EXEC:{string.Join(' ', ["env", .. environment, server.Command!, .. server.Arguments])}"]);
    }

    /// <summary>The directory of the server's program, which the unit must be able to read.</summary>
    public static string ReadablePath(string manifest) => Path.GetDirectoryName(Read(manifest).Command)!;

    private static McpServerConfig Read(string manifest)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var server = json.RootElement.GetProperty("servers").EnumerateArray().Single();
        return new McpServerConfig
        {
            Command = server.GetProperty("command").GetString(),
            Arguments = [.. server.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!)],
            Environment = server.TryGetProperty("environment", out var e) ? e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()) : null,
        };
    }

    public static AgentConfig WithMcpDesktop(this AgentConfig agent, string manifest) => agent.WithMcp(manifest);

    /// <summary>Connects to the server the desktop runs, in place of starting the one the manifest names.</summary>
    public static async ValueTask<IAgentCompanion> ConnectAsync(IOpenDesktop desktop, CancellationToken ct) => new Connection(
        await desktop.StartClientAsync(new DesktopClient("socat") { Arguments = ["-", $"UNIX-CONNECT:{Socket},retry=100,interval=0.2"] }, ct).ConfigureAwait(false));

    private sealed class Connection(IProcessInvocationHandle client) : Stream, IAgentCompanion
    {
        private readonly IAsyncEnumerator<ProcessOutputChunk> _output = client.ReadOutputAsync().GetAsyncEnumerator();
        private ReadOnlyMemory<byte> _rest;
        private volatile bool _ended;

        public Stream Pipe => this;
        public ValueTask<string?> FindEndAsync(CancellationToken cancellationToken = default) => new(_ended ? "Its desktop's connection ended." : null);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_rest.IsEmpty)
            {
                if (_ended || !await _output.MoveNextAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    _ended = true;
                    return 0;
                }
                if (_output.Current.Stream == ProcessOutputStream.Stdout)
                    _rest = _output.Current.Bytes.ToArray();
            }
            var size = Math.Min(_rest.Length, buffer.Length);
            _rest[..size].CopyTo(buffer);
            _rest = _rest[size..];
            return size;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => client.WriteStdinAsync(buffer, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            _ended = true;
            await client.DisposeAsync().ConfigureAwait(false);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
