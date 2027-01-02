using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Page;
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
    private readonly ConcurrentDictionary<string, string> _parents = new(StringComparer.Ordinal);      // BiDi: the frame or tab around a frame
    private readonly OrderedDictionary<ConversationKey, (Task<BrowserConversation> Conversation, long UsedAt)> _kept = [];
    private bool _connected;

    private BrowserHub(IBrowser browser)
    {
        Browser = browser;
        Client = new(browser, Hear);
    }

    public IBrowser Browser { get; }
    public BrowserClient Client { get; }

    /// <summary>Those that are open, for tests.</summary>
    internal IReadOnlyList<BrowserConversation> Conversations => [.. _conversations.Values];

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
            await hub.FollowAsync(cancellationToken).ConfigureAwait(false);
            hub._connected = true;
            return hub;
        }
        finally { hub._connecting.Release(); }
    }

    /// <summary>BiDi: what keeps the contents of requests until they are read. Null: they cannot be.</summary>
    internal string? Collector { get; private set; }

    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        var values = new StepValues();
        // Without it every request that stops is asked about, which is no reason to have no browser.
        try { await new BrowserSteps(this).RunAsync(SessionWork.FollowSending, values, cancellationToken).ConfigureAwait(false); }
        catch (BrowserException refused) when (Client.End is null) { Unheard["network.getData"] = refused.Message; return; }
        if (values.Last.ValueKind == JsonValueKind.Object && values.Last.TryGetProperty("collector", out var collector)) Collector = collector.GetString();
    }

    /// <summary>Whose a download is, until it ends.</summary>
    private readonly ConcurrentDictionary<string, BrowserConversation> _loading = new(StringComparer.Ordinal);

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

    /// <summary>Conversations beyond this many are forgotten once they are idle, and beyond <see cref="Most"/> in any case: each has storage and tabs in the browser.</summary>
    internal const int Kept = 64, Most = 1024;

    internal static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);

    /// <summary>What an agent has in each browser that it used in this thread.</summary>
    public static IReadOnlyList<(BrowserHub Hub, BrowserConversation Conversation)> Of(ConversationKey key)
    {
        List<(BrowserHub, BrowserConversation)> all = [];
        foreach (var (_, hub) in Hubs)
            lock (hub._kept) if (hub.Client.End is null && hub._kept.TryGetValue(key, out var kept) && kept.Conversation is { IsCompletedSuccessfully: true, Result: var has }) all.Add((hub, has));
        return all;
    }

    /// <summary>What an agent has of this browser in a thread, for as long as it is used. It stays between its turns.</summary>
    /// <param name="from">The first number for an element: the thread may show lower ones, of a browser that is gone.</param>
    public async Task<BrowserConversation> ConversationAsync(ConversationKey key, int from, CancellationToken cancellationToken = default)
    {
        Task<BrowserConversation> conversation;
        List<Task<BrowserConversation>> forgotten = [];
        lock (_kept)
        {
            // Not the caller's token: another call may be waiting for the same one.
            conversation = _kept.Remove(key, out var kept) && kept.Conversation is not ({ IsFaulted: true } or { IsCanceled: true }) ? kept.Conversation : Task.Run(() => OpenConversationAsync());
            _kept.Add(key, (conversation, System.Diagnostics.Stopwatch.GetTimestamp()));
            while (_kept.Count > Kept)
            {
                var (oldest, usedAt) = _kept.GetAt(0).Value;
                if (_kept.Count <= Most && System.Diagnostics.Stopwatch.GetElapsedTime(usedAt) < Idle) break;
                _kept.RemoveAt(0);
                forgotten.Add(oldest);
            }
        }

        foreach (var old in forgotten) _ = CloseAsync(old);
        var opened = await conversation.WaitAsync(cancellationToken).ConfigureAwait(false);
        opened.NextRef = Math.Max(opened.NextRef, from);
        return opened;

        static async Task CloseAsync(Task<BrowserConversation> old)
        {
            try { await (await old.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
            catch (BrowserException) { /* it goes with the browser */ }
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

        // Who it is about: on CDP it comes by the session, on BiDi it names the frame.
        BrowserTab? Whose()
        {
            if (m.Session is { } session) return _sessions.GetValueOrDefault(session);
            for (var frame = Frame(); frame is not null; frame = _parents.GetValueOrDefault(frame))
                if (Tab(frame) is { } tab) return tab;
            return null;
        }

        foreach (var kind in BrowserEvents.Kinds(Client.Protocol, m.Method))
        {
            if (kind is BrowserEvent.DocumentChanged or BrowserEvent.TabClosed && Frame() is { } changed && _documents.TryRemove(changed, out var document)) document.TrySetResult();
            if (kind == BrowserEvent.Held && Whose() is { Empty: true }) { BrowserLogin.Empty(this, m); continue; }
            if (SendingGate.Wants(kind, m.Params))
            {
                var tab = kind == BrowserEvent.TargetDetached ? _sessions.GetValueOrDefault(Text("sessionId")!)
                    // What is of no frame, such as a worker that several tabs share, is still somebody's.
                    : Whose() ?? (Text("userContext") is { } context && _conversations.TryGetValue(context, out var user) ? user.Tabs.FirstOrDefault() : null);
                if (tab?.Conversation is { } sends) sends.Sending.Hear(kind, m, tab);
                else if (kind == BrowserEvent.Held) SendingGate.LetGo(this, m);
            }
            switch (kind)
            {
                case BrowserEvent.TargetAttached:
                    Attached(m.Params.GetProperty("targetInfo"), Text("sessionId")!, m.Session);
                    break;
                case BrowserEvent.TabOpened when Client.Protocol == BrowserProtocol.Bidi && Text("parent") is null:
                    Added(new(Text("context")!, null) { OpenedBy = Text("originalOpener") }, Text("userContext"));
                    break;
                case BrowserEvent.TabOpened when Client.Protocol == BrowserProtocol.Bidi && Text("parent") is { } around:
                    _parents[Text("context")!] = around;
                    break;
                case BrowserEvent.TabClosed when Client.Protocol == BrowserProtocol.Bidi && _parents.TryRemove(Text("context")!, out _): break;
                case BrowserEvent.DialogOpened when Whose() is { } asks:
                    asks.Asks(new(Text("type") ?? "alert", Text("message") ?? "", Text("defaultPrompt") ?? Text("defaultValue")) { Frame = Text("context") });
                    break;
                case BrowserEvent.DragBegun when Whose()?.Carried is { } carried:
                    carried.TrySetResult(m.Params.GetProperty("data").Clone());
                    break;
                case BrowserEvent.DialogClosed when Whose() is { } answered:
                    answered.Asks(null);
                    break;
                // A page of the browser's own, such as the one Edge opens beside a download: it is no page's doing, and nobody is to be taken there.
                case BrowserEvent.DocumentChanged when m.Params.TryGetProperty("frame", out var shown) && shown.TryGetProperty("url", out var its) && its.GetString() is { } own
                    && (own.StartsWith("edge://", StringComparison.Ordinal) || own.StartsWith("chrome://", StringComparison.Ordinal) && !own.StartsWith("chrome://new", StringComparison.Ordinal)) && Tab(shown.GetProperty("id").GetString()!) is { Conversation: not null } theirs:
                    theirs.Own = true;
                    Remove(theirs, "it was the browser's own");
                    _ = Client.SendAsync("Target.closeTarget", System.Text.Encoding.UTF8.GetBytes($"{{\"targetId\":{JsonSerializer.Serialize(theirs.Id)}}}")).ContinueWith(static t => t.Exception, TaskScheduler.Default);
                    break;
                case BrowserEvent.NavigationStarted or BrowserEvent.DocumentChanged or BrowserEvent.PlaceChanged or BrowserEvent.NavigationFailed or BrowserEvent.NavigationAborted or BrowserEvent.Readable or BrowserEvent.Loaded
                    when Tab(Text("frameId") ?? Frame() ?? "") is { } moving:
                    Goes(moving.Moves, kind, m.Params);
                    break;
                case BrowserEvent.Request or BrowserEvent.Response or BrowserEvent.RequestFailed when Whose() is { } asked:
                    Heard(asked.Traffic, kind, m.Params);
                    break;
                case BrowserEvent.DownloadStarted when (Whose() ?? Tab(Text("frameId") ?? ""))?.Conversation is { } loads && (Text("guid") ?? Text("download") ?? Text("navigation")) is { } begun:
                    _loading[begun] = loads;
                    loads.Downloads.Begins(begun, Text("suggestedFilename") ?? "");
                    if (loads.Downloads.Folder is null) (Whose() ?? Tab(Text("frameId") ?? ""))!.Traffic.Add(new(NoteKinds.Download, $"The page began to download \"{Text("suggestedFilename")}\". Files are not allowed here, so it was not saved."));
                    break;
                case BrowserEvent.DownloadEnded when Text("state") != "inProgress" && (Text("guid") ?? Text("download") ?? Text("navigation")) is { } ended && _loading.TryRemove(ended, out var loaded):
                    loaded.Downloads.Ends(ended, (Text("state") ?? Text("status")) is "completed" or "complete", Text("filepath"));
                    break;
                case BrowserEvent.FileChooser when Whose()?.Chooser is { } chooser:
                    chooser.TrySetResult((m.Params.Clone(), m.Session));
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

    /// <summary>Sends the steps one after the other without waiting for their answers, and then waits for all.</summary>
    private sealed class AtOnce(BrowserHub hub) : BrowserSteps(hub)
    {
        private readonly List<Task> _answers = [];

        public new async Task RunAsync(SessionWork work, StepValues values, CancellationToken cancellationToken)
        {
            await base.RunAsync(work, values, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(_answers).ConfigureAwait(false);
        }

        public override Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken)
        {
            _answers.Add(Hub.Client.SendAsync(step.Method, parameters, (string?)values["session"], cancellationToken: cancellationToken));
            return Task.CompletedTask;
        }
    }

    private static void Goes(PageMoves moves, BrowserEvent kind, JsonElement said)
    {
        string? Word(string name) => said.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (kind)
        {
            // Within the document it goes nowhere.
            case BrowserEvent.NavigationStarted when Word("navigationType")?.Contains("ameDocument", StringComparison.Ordinal) != true: moves.Sets(); break;
            case BrowserEvent.DocumentChanged: moves.Arrives(); break;
            case BrowserEvent.PlaceChanged: moves.Turns(); break;
            // CDP says each of these with one event and a word in it.
            case BrowserEvent.NavigationFailed when !said.TryGetProperty("frame", out _): case BrowserEvent.NavigationAborted: moves.Fails(); break;
            case BrowserEvent.Readable when Word("name") is null or "DOMContentLoaded": moves.CanBeRead(); break;
            case BrowserEvent.Loaded when Word("name") is null or "load": moves.HasLoaded(); break;
        }
    }

    private static void Heard(PageTraffic traffic, BrowserEvent kind, JsonElement said)
    {
        // CDP has the id beside the request, BiDi in it.
        said.TryGetProperty("request", out var request);
        var id = (said.TryGetProperty("requestId", out var own) ? own : request.GetProperty("request")).GetString()!;
        switch (kind)
        {
            case BrowserEvent.Request: traffic.Started(id, request.GetProperty("method").GetString()!, request.GetProperty("url").GetString()!); break;
            case BrowserEvent.Response: traffic.Answered(id, (int)said.GetProperty("response").GetProperty("status").GetDouble()); break;
            default: traffic.Failed(id, said.TryGetProperty("canceled", out var canceled) && canceled.ValueKind == JsonValueKind.True ? null : said.GetProperty("errorText").GetString()); break;
        }
    }

    private void Attached(JsonElement target, string session, string? from)
    {
        var (id, type) = (target.GetProperty("targetId").GetString()!, target.GetProperty("type").GetString()!);
        BrowserTab? tab = null;
        if (type == "page") Added(tab = new(id, session) { OpenedBy = target.TryGetProperty("openerId", out var opener) ? opener.GetString() : null }, target.TryGetProperty("browserContextId", out var context) ? context.GetString() : null);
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
            // While a step is held this comes first, so that it is held before it runs.
            var held = type is "page" or "iframe" ? _sessions.GetValueOrDefault(session)?.Conversation?.Sending.Hold?.ArmAsync(session) : null;
            // All at once: a tab that a page opened answers the first only when the last has let it go.
            await new AtOnce(this).RunAsync(SessionWork.PrepareTab, new() { ["session"] = session, ["type"] = type }, default).ConfigureAwait(false);
            if (held is not null) await held.ConfigureAwait(false);
            tab?.Ready(null);
        }
        // A worker can end before it is let go. A tab says it to whoever wants to use it.
        catch (Exception e)
        {
            tab?.Ready(e);
            // Nobody can use it, so nobody is sent there.
            if (tab is not null && Client.End is null) Remove(tab, "it never answered");
        }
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
    public string Name => $"t{Number}";

    internal int Number { get; set; }

    /// <summary>Whose it is; null until it is known.</summary>
    internal BrowserConversation? Conversation { get; set; }

    /// <summary>CDP: its frames that run in a process of their own, by session.</summary>
    public ConcurrentDictionary<string, string> Frames { get; } = new(StringComparer.Ordinal);

    public bool Closed => _gone is not null;
    /// <summary>Where it was when it was last asked, whole.</summary>
    public string? Address { get; set; }

    /// <summary>CDP: gets what the browser itself carries, while something is dragged.</summary>
    internal TaskCompletionSource<JsonElement>? Carried { get; set; }

    /// <summary>CDP: what lets go of a button or key that was down when a dialog came. The browser takes it only when the dialog is gone.</summary>
    internal (string Method, byte[] Parameters)? Down { get; set; }
    public bool Crashed => _gone?.Refusal == Refusal.TabCrashed;

    public PageTraffic Traffic { get; } = new();
    public PageMoves Moves { get; } = new();

    /// <summary>The tab whose page opened it; null when nobody's did, or the browser does not say.</summary>
    public string? OpenedBy { get; init; }

    /// <summary>Where it was when it was last read.</summary>
    public PageState? Seen { get; set; }

    /// <summary>What the agent was last shown of it.</summary>
    public PageMemory Shown { get; } = new();

    /// <summary>The rows that were last collected in it, for who goes on with them.</summary>
    public Collection? Collected { get; set; }

    /// <summary>It showed something of the browser's own, and is gone. Nobody is told of it.</summary>
    public volatile bool Own;

    /// <summary>The button that a person holds down in it.</summary>
    public string? Pressed { get; set; }

    /// <summary>Nothing it asks for leaves the browser.</summary>
    public volatile bool Empty;

    /// <summary>The document for which the agent was told of its secrets.</summary>
    public int Offered { get; set; } = -1;

    /// <summary>Who waits for the page to ask for a file.</summary>
    public TaskCompletionSource<(JsonElement Said, string? Session)>? Chooser { get; set; }

    private TaskCompletionSource<PageDialog> _asks = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends when the page asks something that has to be answered first. When it does already, it has ended.</summary>
    public Task<PageDialog> Dialog => _asks.Task;

    /// <param name="answered">Only when it is still this one: the next can be there before its answer is.</param>
    internal void Asks(PageDialog? dialog, PageDialog? answered = null)
    {
        lock (_ready)
        {
            if (answered is not null && !(_asks.Task.IsCompletedSuccessfully && ReferenceEquals(_asks.Task.Result, answered))) return;
            if (_asks.Task.IsCompleted) _asks = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dialog is not null) _asks.TrySetResult(dialog);
        }
    }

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
internal sealed record RefPlace(string Tab, PagePlace Place);

/// <summary>One agent's work in one thread: its cookies, storage and tabs are its alone.</summary>
internal readonly record struct ConversationKey(string? SessionId, string? ThreadId, string? AgentId);

/// <summary>The last numbers that were given.</summary>
internal sealed class Numbers
{
    public int Ref { get; set; } = 1;
    public int Tab { get; set; }
    public int Picture { get; set; } = 1;
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>What one conversation has of a browser: a context of its own, and the tabs in it. It can name no other.</summary>
internal sealed class BrowserConversation(BrowserHub hub, string id) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, BrowserTab> _tabs = new(StringComparer.Ordinal);
    private int _disposed;

    public string Id => id;
    public BrowserHub Hub => hub;

    /// <summary>A person has it: until they give it back, the agent sees nothing of it.</summary>
    public volatile bool HandedOver;

    private Task<BrowserLogin?>? _login;

    /// <summary>Its kept login, put in place by whoever asks first, before a page is opened.</summary>
    public Task<BrowserLogin?> LoginAsync(Func<Task<BrowserLogin?>> begin) { lock (_tabs) return _login is null or { IsFaulted: true } or { IsCanceled: true } ? _login = begin() : _login; }

    /// <summary>The tabs until now were nobody's: the next one is the first.</summary>
    /// <param name="named">The number of the last one that was somebody's.</param>
    public void BeginAnew(int named) { lock (Numbers) Numbers.Tab = named; _tabs.Clear(); Told.Clear(); _current = null; }

    /// <summary>The secrets its pages were given, which are told to nobody.</summary>
    public Blanks Blanks { get; } = new();

    /// <summary>Its files, both ways.</summary>
    public BrowserDownloads Downloads => field ?? Interlocked.CompareExchange(ref field, new(hub, this), null) ?? field;

    /// <summary>The pictures that were taken, for who points into one.</summary>
    public BrowserPictures Pictures { get; } = new();

    /// <summary>Asks a person before its pages send what they do not send by themselves.</summary>
    public SendingGate Sending => field ?? Interlocked.CompareExchange(ref field, new(hub, this), null) ?? field;

    /// <summary>The next number for an element. Each is given once, whichever tab, frame or page it is of.</summary>
    public int NextRef { get => Numbers.Ref; set => Numbers.Ref = value; }

    /// <summary>What names are made of. The browsers that an agent has in one thread share them, so that a name is of one thing only.</summary>
    public Numbers Numbers { get; internal set; } = new();

    /// <summary>What the agent calls this browser; null when it has no other.</summary>
    public string? BrowserName { get; set; }

    /// <summary>What it has in other browsers.</summary>
    public IReadOnlyList<BrowserConversation> Beside { get; set; } = [];

    /// <summary>When it was last worked with, to tell which browser is meant when nobody says.</summary>
    public long Used { get; set; }

    /// <summary>The other open tabs, those in other browsers too.</summary>
    public IReadOnlyList<PageState>? Others(BrowserTab? but) =>
        Beside.Append(this).SelectMany(static c => c.Tabs.Select(t => (Tab: t, c.BrowserName))).Where(t => t.Tab != but).OrderBy(static t => t.Tab.Number).Select(static t => (t.Tab.Seen ?? new PageState(t.Tab.Name, "", "")) with { Browser = t.BrowserName }).ToArray()
            is { Length: > 0 } others ? others : null;

    /// <summary>Held while a page numbers its elements.</summary>
    public SemaphoreSlim Numbering => Numbers.Gate;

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

    /// <summary>With those that are closed.</summary>
    public IEnumerable<BrowserTab> TabsEver => _tabs.Values;

    /// <summary>Whether the browser runs on a Mac; null until somebody asked.</summary>
    public bool? Mac { get; set; }

    /// <summary>One call acts at a time.</summary>
    public SemaphoreSlim Acting { get; } = new(1, 1);

    public ReplyStore Replies { get; } = new();

    private BrowserTab? _current;

    /// <summary>The tab that was last worked in. When it is gone, the one it was opened from.</summary>
    public BrowserTab? Current
    {
        get
        {
            if (_current is not { Closed: true }) return _current;
            for (var tab = _current; tab is not null; tab = tab.OpenedBy is { } from ? _tabs.GetValueOrDefault(from) : null)
                if (!tab.Closed) return _current = tab;
            return null;
        }
        set => _current = value;
    }

    /// <summary>The tabs the agent has been told of.</summary>
    public HashSet<BrowserTab> Told { get; } = [];

    internal void Add(BrowserTab tab)
    {
        // It is told of by the event, and by whoever opened it.
        lock (Numbers) if (tab.Number == 0) tab.Number = ++Numbers.Tab;
        tab.Conversation = this;
        _tabs[tab.Id] = tab;
    }

    /// <summary>The tab an agent calls so, or the one it last worked in, or else the newest.</summary>
    /// <exception cref="BrowserException">There is none.</exception>
    public BrowserTab TabNamed(string? name)
    {
        var open = Tabs.OrderBy(static t => t.Number).ToArray();
        if (name is null && Current is null && _current is { } gone)
        {
            // Nobody knows which other one is meant. It is said once, and then the newest is as good as any.
            _current = null;
            throw new BrowserException(gone.Crashed ? Refusal.TabCrashed : Refusal.TabNotYours, gone.Crashed ? Refusal.TabCrashed.Explanation() : $"{gone.Name}, where the last step was, is closed.")
                { Hint = open.Length > 0 ? $"Name a tab. Open are {string.Join(", ", open.Select(static t => t.Name))}." : "{\"step\": \"navigate\", \"to\": \"https://...\"}" };
        }
        var tab = name is null ? Current ?? open.LastOrDefault() : Array.Find(open, t => t.Name == name);
        return tab ?? throw new BrowserException(Refusal.TabNotYours, open.Length == 0 ? "No page is open." : $"There is no tab {name}. Open are {string.Join(", ", open.Select(static t => t.Name))}.")
            { Hint = open.Length == 0 ? "{\"step\": \"navigate\", \"to\": \"https://...\"}" : null };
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
        // While its tabs are known: nothing goes out unasked because somebody stopped waiting.
        if (Sending.Hold is { } hold) await hold.DisposeAsync().ConfigureAwait(false);
        hub.Forget(this);
        if (hub.Client.End is not null) return;       // it ended with everything in it
        try { await new BrowserSteps(hub).RunAsync(SessionWork.CloseContext, new() { ["context"] = id }, default).ConfigureAwait(false); }
        catch (BrowserException) when (hub.Client.End is not null) { }
        finally { await Downloads.DeleteAsync().ConfigureAwait(false); }
    }
}
