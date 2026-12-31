using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.MCPServer;

/// <summary>A local server inside the test. Its one tool, <c>where</c>, says which server answered.</summary>
internal sealed class FakeMcpServer : Stream, IAgentCompanion
{
    private readonly Pipe _toClient = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly List<byte> _line = [];
    private readonly string _name;
    private readonly bool _answers;
    private volatile string? _end;

    /// <param name="answers">Whether it answers what it is asked, or is driven by <see cref="PublishAsync"/>.</param>
    public FakeMcpServer(string name = "server", bool answers = true) => (_name, _answers) = (name, answers);

    public List<string> Methods { get; } = [];
    public List<string> Lines { get; } = [];
    public int Disposals;
    public bool BlockWrites { get; set; }
    public bool Running => _end is null;

    public Stream Pipe => this;
    public ValueTask<string?> FindEndAsync(CancellationToken cancellationToken = default) => new(_end);

    public async Task PublishAsync(ReadOnlyMemory<byte> bytes) => await _toClient.Writer.WriteAsync(bytes);
    public Task PublishAsync(string text) => PublishAsync(Encoding.UTF8.GetBytes(text));

    public void End(string reason)
    {
        _end ??= reason;
        _toClient.Writer.Complete();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        await _toClient.Reader.AsStream(leaveOpen: true).ReadAsync(buffer, cancellationToken);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (BlockWrites)
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        await _writing.WaitAsync(cancellationToken);
        try
        {
            foreach (byte value in buffer.ToArray())
            {
                if (value != '\n')
                {
                    _line.Add(value);
                    continue;
                }
                var line = Encoding.UTF8.GetString([.. _line]);
                _line.Clear();
                Lines.Add(line);
                if (_answers)
                    await AnswerAsync(line);
            }
        }
        finally { _writing.Release(); }
    }

    private async Task AnswerAsync(string line)
    {
        using var document = JsonDocument.Parse(line);
        var method = document.RootElement.GetProperty("method").GetString()!;
        Methods.Add(method);
        if (!document.RootElement.TryGetProperty("id", out var id))
            return;
        var result = method switch
        {
            "server/discover" => """{"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{},"resources":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"fake","version":"1"}},"ttlMs":0,"cacheScope":"private"}""",
            "tools/list" => """{"resultType":"complete","tools":[{"name":"where","description":"Says where it runs.","inputSchema":{"type":"object"}}],"ttlMs":0,"cacheScope":"private"}""",
            "resources/list" => $$"""{"resultType":"complete","resources":[{"name":"{{_name}}","uri":"file:///{{_name}}"}],"ttlMs":60000,"cacheScope":"public"}""",
            "tools/call" => $$"""{"resultType":"complete","content":[{"type":"text","text":"{{_name}}"}]}""",
            _ => throw new InvalidOperationException($"Unexpected MCP method '{method}'."),
        };
        await PublishAsync($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""" + "\n");
    }

    public override ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Disposals);
        End("It was disposed.");
        return default;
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
