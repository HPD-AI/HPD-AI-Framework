using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>
/// What everybody who uses a browser shares: its one connection, its tabs, and whose they are. There is one for each <see cref="IBrowser"/>.
/// </summary>
internal sealed class BrowserHub
{
    private static readonly ConditionalWeakTable<IBrowser, BrowserHub> Hubs = [];

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly ConcurrentDictionary<string, BrowserConversation> _conversations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BrowserTab> _tabs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BrowserTab> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _documents = new(StringComparer.Ordinal);
    private bool _connected;

    private BrowserHub(IBrowser browser)
    {
        Browser = browser;
        Client = new(browser, Hear);
    }

    public IBrowser Browser { get; }
    public BrowserClient Client { get; }

    /// <summary>The events this browser does not report. Waiting for one of them is refused; it is never an empty answer.</summary>
    public ConcurrentDictionary<string, string> Unheard { get; } = new(StringComparer.Ordinal);

    /// <summary>The hub of a browser, connected.</summary>
    public static async Task<BrowserHub> ForAsync(IBrowser browser, CancellationToken cancellationToken = default)
    {
        // A fresh context would not have the person's logins, and the steps of connecting hold every new tab, theirs too.
        if (browser.Owner == BrowserOwner.User) throw new NotSupportedException("A person's own browser cannot be used yet.");
        var hub = Hubs.GetValue(browser, static b => new(b));
        await hub._connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (hub._connected) return hub;
            await new BrowserSteps(hub).RunAsync(SessionWork.Connect, new(), cancellationToken).ConfigureAwait(false);
            hub._connected = true;
            return hub;
        }
        finally { hub._connecting.Release(); }
    }

    /// <summary>A part of the browser with cookies, storage and tabs of its own, and no downloads.</summary>
    public async Task<BrowserConversation> OpenConversationAsync(CancellationToken cancellationToken = default)
    {
        var steps = new BrowserSteps(this);
        var values = new StepValues();
        await steps.RunAsync(SessionWork.OpenContext, values, cancellationToken).ConfigureAwait(false);
        var id = values.Last.GetProperty(Client.Protocol == BrowserProtocol.Cdp ? "browserContextId" : "userContext").GetString()!;
        var conversation = new BrowserConversation(this, id);
        _conversations[id] = conversation;
        try
        {
            values["context"] = id;
            await steps.RunAsync(SessionWork.DownloadsDenied, values, cancellationToken).ConfigureAwait(false);
            return conversation;
        }
        catch
        {
            await conversation.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Ends when a frame gets another document, or is gone. Firefox does not always answer a script whose document is replaced while it runs, so
    /// whoever waits for one waits for this too.
    /// </summary>
    internal Task Replaced(string frame) => _documents.GetOrAdd(frame, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>
    /// Held while a tab of a BiDi browser opens or closes. Firefox waits for the tab that was in front to go behind the new one, and opening fails
    /// when that one is closed meanwhile, by whichever conversation.
    /// </summary>
    internal SemaphoreSlim TabChange { get; } = new(1, 1);

    internal BrowserTab? Tab(string id) => _tabs.GetValueOrDefault(id);

    internal void Forget(BrowserConversation conversation)
    {
        _conversations.TryRemove(conversation.Id, out _);
        foreach (var tab in conversation.Tabs) Remove(tab, "its conversation has ended");
    }

    private void Remove(BrowserTab tab, string why)
    {
        tab.End(why);
        _tabs.TryRemove(tab.Id, out _);
    }

    // ------------------------------------------------------------------ what the browser says. On the thread that reads: nothing here waits

    private void Hear(BrowserMessage m)
    {
        string? Text(string name) => m.Params.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? Frame() => Text("context") ?? Text("targetId") ?? (m.Params.TryGetProperty("frame", out var f) && f.TryGetProperty("id", out var id) ? id.GetString() : null);

        foreach (var kind in BrowserEvents.Kinds(Client.Protocol, m.Method))
        {
            if (kind is BrowserEvent.DocumentChanged or BrowserEvent.TabClosed && Frame() is { } changed && _documents.TryRemove(changed, out var document)) document.TrySetResult();
            switch (kind)
            {
                case BrowserEvent.TargetAttached:
                    Attached(m.Params.GetProperty("targetInfo"), Text("sessionId")!, m.Session);
                    break;
                case BrowserEvent.TabOpened when Client.Protocol == BrowserProtocol.Bidi && Text("parent") is null:
                    Added(new(Text("context")!, null), Text("userContext"));
                    break;
                case BrowserEvent.TabClosed when (Text("targetId") ?? Text("context")) is { } id && Tab(id) is { } closed:
                    Remove(closed, "it was closed");
                    break;
                case BrowserEvent.TabCrashed when Tab(Text("targetId")!) is { } crashed:
                    crashed.Crash();
                    break;
                case BrowserEvent.TargetDetached when _sessions.TryRemove(Text("sessionId")!, out var left):
                    left.Frames.TryRemove(Text("sessionId")!, out _);
                    break;
            }
        }
    }

    private void Attached(JsonElement target, string session, string? from)
    {
        var (id, type) = (target.GetProperty("targetId").GetString()!, target.GetProperty("type").GetString()!);
        BrowserTab? tab = null;
        if (type == "page") Added(tab = new(id, session), target.TryGetProperty("browserContextId", out var context) ? context.GetString() : null);
        else if (from is not null && _sessions.TryGetValue(from, out var parent) && type == "iframe") parent.Frames[session] = id;
        if (tab is not null) _sessions[session] = tab;
        else if (from is not null && _sessions.TryGetValue(from, out var owner)) _sessions[session] = owner;
        _ = PrepareAsync(tab, session, type);
    }

    private void Added(BrowserTab tab, string? context)
    {
        _tabs[tab.Id] = tab;
        if (context is not null && _conversations.TryGetValue(context, out var conversation)) conversation.Add(tab);
        if (Client.Protocol == BrowserProtocol.Bidi) tab.Ready(null);
    }

    /// <summary>The browser holds what is new until this has run. Nothing else may be sent to a tab before.</summary>
    private async Task PrepareAsync(BrowserTab? tab, string session, string type)
    {
        try
        {
            await new BrowserSteps(this).RunAsync(SessionWork.PrepareTab, new() { ["session"] = session, ["type"] = type }, default).ConfigureAwait(false);
            tab?.Ready(null);
        }
        // A worker can end before it is let go. A tab says it to whoever wants to use it.
        catch (Exception e) { tab?.Ready(e); }
    }
}

/// <summary>A tab of a browser.</summary>
/// <param name="id">The target on CDP, the browsing context on BiDi; also the id of its main frame.</param>
/// <param name="session">CDP: where its commands go.</param>
internal sealed class BrowserTab(string id, string? session)
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile BrowserException? _gone;

    public string Id => id;
    public string? Session => session;

    /// <summary>What an agent calls it, e.g. <c>t2</c>. A name is not given twice in a conversation.</summary>
    public string Name { get; internal set; } = "";

    /// <summary>CDP: its frames that run in a process of their own, by session.</summary>
    public ConcurrentDictionary<string, string> Frames { get; } = new(StringComparer.Ordinal);

    public bool Closed => _gone is not null;

    /// <summary>Returns when commands can be sent to it.</summary>
    /// <exception cref="BrowserException">It was closed, or its page crashed.</exception>
    public async Task UseAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(BrowserTiming.Command, cancellationToken).ConfigureAwait(false))
            throw new BrowserException(Refusal.DeliveryUncertain, "The tab did not answer in time. Nothing was done in it.");
    }

    /// <summary>Whether commands can be sent to it within this time.</summary>
    /// <exception cref="BrowserException">It was closed, or its page crashed.</exception>
    public async Task<bool> IsReadyAsync(TimeSpan within, CancellationToken cancellationToken)
    {
        if (_gone is { } before) throw before;
        try { await _ready.Task.WaitAsync(within, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
        if (_gone is { } now) throw now;
        return true;
    }

    internal void Ready(Exception? error)
    {
        if (error is null) _ready.TrySetResult();
        else _ready.TrySetException(error);
        _ = _ready.Task.Exception;                    // said to whoever uses the tab, if anybody does
    }

    internal void End(string why)
    {
        _gone ??= new(Refusal.TabNotYours, $"The tab is not there any more: {why}.");
        _ready.TrySetResult();
    }

    internal void Crash()
    {
        _gone ??= new(Refusal.TabCrashed, Refusal.TabCrashed.Explanation());
        _ready.TrySetResult();
    }
}

/// <summary>The document a ref is of.</summary>
internal sealed record RefPlace(string Tab, Page.PagePlace Place);

/// <summary>What one conversation has of a browser: a context of its own, and the tabs in it. It can name no other.</summary>
internal sealed class BrowserConversation(BrowserHub hub, string id) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, BrowserTab> _tabs = new(StringComparer.Ordinal);
    private int _disposed;

    public string Id => id;
    public BrowserHub Hub => hub;

    /// <summary>The next number for an element. Each is given once, whichever tab, frame or page it is of.</summary>
    public int NextRef { get; set; } = 1;

    /// <summary>Held while a page numbers its elements.</summary>
    public SemaphoreSlim Numbering { get; } = new(1, 1);

    // Sorted by the first number: they are given one after the other.
    private readonly List<(int From, int To, RefPlace Place)> _numbered = [];

    /// <summary>Keeps which document has the elements with these numbers, up to the second and without it.</summary>
    public void Numbered(int from, int to, RefPlace place)
    {
        NextRef = Math.Max(NextRef, to);
        if (to <= from) return;
        lock (_numbered)
            if (_numbered.Count > 0 && _numbered[^1] is var last && last.To == from && last.Place.Tab == place.Tab && last.Place.Place.Frame == place.Place.Frame) _numbered[^1] = (last.From, to, place);
            else _numbered.Add((from, to, place));
    }

    /// <summary>The document an element was in when it got its ref; null when nobody gave it this one.</summary>
    public RefPlace? PlaceOf(string name)
    {
        if (!int.TryParse(name.AsSpan(1), out var number)) return null;
        lock (_numbered)
            return _numbered.FindLast(n => n.From <= number) is { Place: { } place } found && number < found.To ? place : null;
    }

    /// <summary>The open ones, those a page opened among them.</summary>
    public IReadOnlyList<BrowserTab> Tabs => [.. _tabs.Values.Where(static t => !t.Closed)];

    private int _named;

    /// <summary>The tab that was last worked in.</summary>
    public BrowserTab? Current { get => field is { Closed: false } tab ? tab : null; set; }

    internal void Add(BrowserTab tab)
    {
        tab.Name = $"t{Interlocked.Increment(ref _named)}";
        _tabs[tab.Id] = tab;
    }

    /// <summary>What an agent calls the tab with this id; null when it is closed.</summary>
    public string? NameOf(string tab) => _tabs.GetValueOrDefault(tab) is { Closed: false } open ? open.Name : null;

    public async Task<BrowserTab> OpenTabAsync(string? url = null, CancellationToken cancellationToken = default)
    {
        var values = new StepValues();
        if (url is not null) values["url"] = url;
        await new BrowserSteps(hub, this).RunAsync(BrowserAction.OpenTab, values, cancellationToken).ConfigureAwait(false);
        return _tabs[(string)values["tab"]!];
    }

    /// <summary>The conversation's tab with this id.</summary>
    /// <exception cref="BrowserException">It has none.</exception>
    public BrowserTab Tab(string tab) => _tabs.GetValueOrDefault(tab) ?? throw new BrowserException(Refusal.TabNotYours, Refusal.TabNotYours.Explanation());

    /// <summary>Closes the context with its tabs, cookies and storage.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        hub.Forget(this);
        if (hub.Client.End is not null) return;       // it ended with everything in it
        try { await new BrowserSteps(hub).RunAsync(SessionWork.CloseContext, new() { ["context"] = id }, default).ConfigureAwait(false); }
        catch (BrowserException) when (hub.Client.End is not null) { }
    }
}
