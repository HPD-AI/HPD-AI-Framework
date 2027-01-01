using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A browser whose answers a test gives.</summary>
internal sealed class FakeBrowser(Func<FakeBrowser, JsonElement, string?>? answer = null, BrowserProtocol protocol = BrowserProtocol.Cdp, BrowserOwner owner = BrowserOwner.Agents) : IBrowser
{
    private readonly Channel<byte[]> _says = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource<string> _ended = new();

    public List<JsonElement> Sent { get; } = [];
    public IEnumerable<string> Methods { get { lock (Sent) return Sent.Select(m => m.GetProperty("method").GetString()!).ToArray(); } }

    public BrowserProtocol Protocol => protocol;
    public BrowserOwner Owner => owner;
    public IBrowserFiles? Files => null;
    public Task<string> Ended => _ended.Task;

    public void Say(string message) => _says.Writer.TryWrite(Encoding.UTF8.GetBytes(message));

    public void End(string why)
    {
        _ended.TrySetResult(why);
        _says.Writer.TryComplete();
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        if (_ended.Task.IsCompleted) throw new IOException("gone");
        var sent = JsonDocument.Parse(message).RootElement.Clone();
        lock (Sent) Sent.Add(sent);
        if (answer?.Invoke(this, sent) is { } result) Say($$"""{"id":{{sent.GetProperty("id")}},"result":{{result}}}""");
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var m in _says.Reader.ReadAllAsync(cancellationToken)) yield return m;
    }

    public ValueTask DisposeAsync() { End("it was closed."); return ValueTask.CompletedTask; }
}
