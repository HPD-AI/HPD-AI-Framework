using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WebDriverBiDi.Protocol;

/// <summary>Speaks to a browser over its pipe; messages end with a zero byte. The translator in the browser turns BiDi into its own protocol.</summary>
sealed class ChromePipe(Stream input, Stream output)
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _waiting = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile Exception? _ended;
    private int _id;
    public Func<string, Task>? OnBiDi;
    public string? Session;
    public Task Reading = Task.CompletedTask;

    public void Start() => Reading = Task.Run(async () =>
    {
        var held = new ArrayBufferWriter<byte>(1 << 16);
        var buffer = new byte[1 << 16];
        try
        {
            for (int read; (read = await output.ReadAsync(buffer)) > 0;)
            {
                var rest = buffer.AsMemory(0, read);
                for (int end; (end = rest.Span.IndexOf((byte)0)) >= 0; rest = rest[(end + 1)..])
                {
                    held.Write(rest.Span[..end]);
                    await On(held.WrittenMemory);
                    held.Clear();
                }
                held.Write(rest.Span);
            }
        }
        catch (Exception e) { _ended = e; }
        _ended ??= new IOException("the browser ended");
        foreach (var waiting in _waiting.Values)
            waiting.TrySetException(_ended);
    });

    private async Task On(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var message = document.RootElement;
        if (message.TryGetProperty("id", out var id))
        {
            if (!_waiting.TryRemove(id.GetInt32(), out var waiting)) return;
            if (message.TryGetProperty("error", out var error)) waiting.TrySetException(new InvalidOperationException(error.ToString()));
            else waiting.TrySetResult(message.GetProperty("result").Clone());
        }
        else if (message.GetProperty("method").ValueEquals("Runtime.bindingCalled") && message.GetProperty("params") is var called &&
                 called.GetProperty("name").ValueEquals("sendBidiResponse") && OnBiDi is { } on)
            await on(called.GetProperty("payload").GetString()!);
    }

    public async Task<JsonElement> Send(string method, JsonObject? parameters = null, string? session = null)
    {
        var id = Interlocked.Increment(ref _id);
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = done;
        if (_ended is { } ended) throw ended;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? [] };
        if (session is not null) message["sessionId"] = session;
        await _write.WaitAsync();
        try { await input.WriteAsync(Encoding.UTF8.GetBytes(message.ToJsonString() + "\0")); await input.FlushAsync(); }
        finally { _write.Release(); }
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    public async Task StartTranslator(string source)
    {
        var target = (await Send("Target.createTarget", new() { ["url"] = "about:blank#MAPPER_TARGET", ["hidden"] = true, ["background"] = true })).GetProperty("targetId").GetString()!;
        Session = (await Send("Target.attachToTarget", new() { ["targetId"] = target, ["flatten"] = true })).GetProperty("sessionId").GetString()!;
        await Send("Target.exposeDevToolsProtocol", new() { ["bindingName"] = "cdp", ["targetId"] = target, ["inheritPermissions"] = true });
        await Send("Runtime.enable", null, Session);
        await Send("Runtime.addBinding", new() { ["name"] = "sendBidiResponse" }, Session);
        await Send("Runtime.evaluate", new() { ["expression"] = source }, Session);
        var made = await Send("Runtime.evaluate", new() { ["expression"] = $"window.runMapperInstance('{target}')", ["awaitPromise"] = true }, Session);
        if (made.TryGetProperty("exceptionDetails", out var error)) throw new InvalidOperationException(error.ToString());
    }
}

sealed class PipeConnectionToSandbox(ChromePipe pipe) : Connection
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _open;
    public override ConnectionKind ConnectionKind => ConnectionKind.Pipes;
    protected override bool IsConnectionOpen => _open;
    protected override Task StartConnectionAsync(CancellationToken cancellationToken)
    {
        pipe.OnBiDi = async text =>
        {
            var length = Encoding.UTF8.GetByteCount(text);
            var owner = MemoryPool<byte>.Shared.Rent(length);
            Encoding.UTF8.GetBytes(text, owner.Memory.Span);
            await NotifyDataReceivedObserverAsync(owner, length);
        };
        _open = true;
        return Task.CompletedTask;
    }
    protected override Task StopConnectionAsync(CancellationToken cancellationToken) { _open = false; pipe.OnBiDi = null; _closed.TrySetResult(); return Task.CompletedTask; }
    protected override async Task SendConnectionDataAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        await pipe.Send("Runtime.evaluate", new() { ["expression"] = $"onBidiMessage({JsonSerializer.Serialize(Encoding.UTF8.GetString(data.Span))})" }, pipe.Session);
    protected override async Task ReceiveDataAsync()
    {
        await Task.WhenAny(_closed.Task, pipe.Reading, Task.Delay(Timeout.Infinite, ConnectionCancellationToken));
        if (_open) { _open = false; await NotifyRemoteDisconnectedObserversAsync(); }
    }
    protected override ValueTask DisposeAsyncCore() { pipe.OnBiDi = null; _closed.TrySetResult(); return ValueTask.CompletedTask; }
}
