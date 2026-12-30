using System.Text;
using System.Text.Json;
using HPD.Agent.MCP;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace HPD.Agent.Tests.MCPServer;

public sealed class McpPipeTransportTests
{
    [Fact]
    public async Task ReadsNewlineFramingAcrossChunks()
    {
        var server = new FakeMcpServer(answers: false);
        await using var transport = new McpPipeTransport("local", server);

        await server.PublishAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"res");
        await server.PublishAsync("ult\":{}}\r\n");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.IsType<JsonRpcResponse>(await transport.MessageReader.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task FramingHandlesSplitUtf8MultipleMessagesCrLfAndEmptyLines()
    {
        var server = new FakeMcpServer(answers: false);
        await using var transport = new McpPipeTransport("local", server);
        var payload = Encoding.UTF8.GetBytes(
            "\n{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"text\":\"é\"}}\r\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}\n");
        var split = Array.IndexOf(payload, (byte)0xC3) + 1;

        await server.PublishAsync(payload.AsMemory(0, split));
        await server.PublishAsync(payload.AsMemory(split));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = Assert.IsType<JsonRpcResponse>(await transport.MessageReader.ReadAsync(timeout.Token));
        Assert.Equal("é", first.Result!["text"]!.GetValue<string>());
        Assert.IsType<JsonRpcResponse>(await transport.MessageReader.ReadAsync(timeout.Token));
    }

    [Theory]
    [InlineData("not-json\n", 1024)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1}", 1024)]
    [InlineData("12345", 4)]
    [InlineData("12345\n", 4)]
    public async Task MalformedOversizedOrMidMessageClosureCompletesWithTypedFailure(string output, int maximumBytes)
    {
        var server = new FakeMcpServer(answers: false);
        await using var transport = new McpPipeTransport("local", server, maximumBytes);
        await server.PublishAsync(output);
        server.End("done");

        await Assert.ThrowsAsync<McpPipeTransportException>(() =>
            transport.MessageReader.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ConcurrentSendsRemainIndividuallyFramedAndCancellationPropagates()
    {
        var server = new FakeMcpServer(answers: false);
        await using var transport = new McpPipeTransport("local", server);
        await Task.WhenAll(
            transport.SendMessageAsync(Parse("""{"jsonrpc":"2.0","id":1,"method":"one"}""")),
            transport.SendMessageAsync(Parse("""{"jsonrpc":"2.0","id":2,"method":"two"}""")));

        Assert.Equal(["one", "two"], server.Lines.Select(Method).Order());

        server.BlockWrites = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.SendMessageAsync(Parse("""{"jsonrpc":"2.0","id":3,"method":"cancel"}"""), cancellation.Token));

        static string Method(string line)
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.GetProperty("method").GetString()!;
        }
    }

    [Fact]
    public async Task DisposalEndsTheServer()
    {
        var server = new FakeMcpServer(answers: false);
        var transport = new McpPipeTransport("local", server);

        await transport.DisposeAsync();
        await transport.DisposeAsync();

        Assert.Equal(1, server.Disposals);
        await transport.MessageReader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.SendMessageAsync(Parse("""{"jsonrpc":"2.0","id":1,"method":"ping"}""")));
    }

    private static JsonRpcMessage Parse(string json) =>
        (JsonRpcMessage?)JsonSerializer.Deserialize(json, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))
        ?? throw new InvalidOperationException("Invalid test JSON-RPC message.");
}
