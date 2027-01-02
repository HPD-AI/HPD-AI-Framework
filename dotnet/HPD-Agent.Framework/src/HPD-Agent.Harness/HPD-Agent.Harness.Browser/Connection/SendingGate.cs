using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>
/// Asks before the browser sends what a page did not send by itself. What a button does cannot be seen on it; what is sent can, and both protocols can stop it. One for each conversation.
/// </summary>
/// <remarks>
/// Not seen by either protocol: a WebSocket, a service worker. Not looked at: a GET that changes something. And what is sent outside of a hold goes its way.
/// </remarks>
internal sealed class SendingGate(BrowserHub hub, BrowserConversation conversation)
{
    private const int MostKnown = 5000;

    /// <summary>What a page sends so soon after a hold may come of the step, and is not taken for the page's own.</summary>
    internal static readonly TimeSpan Aftermath = TimeSpan.FromSeconds(3);

    /// <summary>For how long something that came too late may be sent once more without a question.</summary>
    internal static readonly TimeSpan Again = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly HashSet<string> _own = new(StringComparer.Ordinal), _asked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _passes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _places = new(StringComparer.Ordinal);      // the address in each frame
    private readonly ConcurrentDictionary<string, byte> _filled = new(StringComparer.Ordinal);
    private volatile SendingHold? _hold;
    private long _quietAt;

    /// <summary>The one that is open; there is one at a time.</summary>
    internal SendingHold? Hold => _hold;

    /// <summary>How many things its pages are known to send by themselves, for tests.</summary>
    internal int Known { get { lock (_lock) return _own.Count; } }

    /// <summary>
    /// From now on requests other than GET and HEAD stop until it is known whether they may go. All tabs of the conversation are held, and those opened meanwhile: pressing in one can make another send.
    /// </summary>
    /// <param name="tab">The one the step is in. When it cannot be held, this fails; another one that hangs or has just closed is no reason not to go on.</param>
    /// <param name="ask">Asks the person. One question at a time. Its token ends when there is nothing left to ask about.</param>
    /// <param name="cancellationToken">When it ends, everything that is held or comes is refused, until the hold is disposed.</param>
    /// <param name="secret">Which values are not shown, beside those whose name says it.</param>
    public async Task<SendingHold> HoldAsync(BrowserTab tab, Func<HeldSending, CancellationToken, Task<SendingAnswer>> ask, CancellationToken cancellationToken, Func<SentField, bool>? secret = null)
    {
        await tab.UseAsync(cancellationToken).ConfigureAwait(false);
        var hold = new SendingHold(hub, this, ask, secret, cancellationToken);
        if (Interlocked.CompareExchange(ref _hold, hold, null) is not null) throw new InvalidOperationException("The conversation is held already. Its steps run one after the other.");
        try
        {
            await hold.BeginAsync(tab, conversation.Tabs).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return hold;
        }
        catch
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Something was put into a field of this frame. Until it has another document, what it sends to other sites is asked about too.</summary>
    public void FilledIn(string frame) => _filled[frame] = 0;

    /// <summary>Whether a page of the conversation waits for an answer. One that does can hold up those it was opened from.</summary>
    internal bool PageAsks => conversation.Tabs.Any(static t => t.Dialog.IsCompletedSuccessfully);

    internal void Ended(SendingHold hold)
    {
        Volatile.Write(ref _quietAt, Stopwatch.GetTimestamp());
        Interlocked.CompareExchange(ref _hold, null, hold);
    }

    // ------------------------------------------------------------------ what the browser says. On the thread that reads: nothing here waits

    /// <summary>Whether an event is of any use here.</summary>
    public static bool Wants(BrowserEvent kind, JsonElement said) => kind switch
    {
        BrowserEvent.Held => !said.TryGetProperty("isBlocked", out var blocked) || blocked.ValueKind == JsonValueKind.True,
        // On BiDi one event is both.
        BrowserEvent.Request => !(said.TryGetProperty("isBlocked", out var blocked) && blocked.ValueKind == JsonValueKind.True) && !SentRequest.OnlyReads(said),
        BrowserEvent.RequestFailed or BrowserEvent.DocumentChanged or BrowserEvent.TabClosed or BrowserEvent.TabCrashed or BrowserEvent.TargetDetached => true,
        _ => false,
    };

    /// <summary>A request that stopped for a hold, in a tab of somebody who holds nothing. On BiDi a hold is for the whole browser.</summary>
    public static void LetGo(BrowserHub hub, BrowserMessage m)
    {
        if ((Text(m.Params, "requestId") ?? Text(m.Params.GetProperty("request"), "request")) is { } id) _ = Task.Run(() => TryAsync(hub, SessionWork.LetGoSending, id, m.Session));
    }

    public void Hear(BrowserEvent kind, BrowserMessage m, BrowserTab tab)
    {
        var said = m.Params;
        switch (kind)
        {
            case BrowserEvent.Held when _hold is { } hold:
                hold.Take(m, tab);
                break;
            case BrowserEvent.Held:
                LetGo(hub, m);
                if (!SentRequest.OnlyReads(said)) Learn(m);
                break;
            case BrowserEvent.Request when _hold is null: Learn(m); break;
            // What could not reach the site did go out; it is the page that gives up.
            case BrowserEvent.RequestFailed when (said.TryGetProperty("canceled", out var c) && c.ValueKind == JsonValueKind.True) || Text(said, "errorText")?.Contains("ABORT", StringComparison.Ordinal) == true:
                _hold?.GaveUp(Text(said, "requestId") ?? Text(said.GetProperty("request"), "request"));
                break;
            case BrowserEvent.DocumentChanged:
                var (frame, address) = said.TryGetProperty("frame", out var f) ? (Text(f, "id"), Text(f, "url")) : (Text(said, "context"), Text(said, "url"));
                if (frame is null) break;
                _places[frame] = address ?? "";
                _filled.TryRemove(frame, out _);
                break;
            case BrowserEvent.TabClosed or BrowserEvent.TabCrashed or BrowserEvent.TargetDetached:
                var gone = Text(said, "targetId") ?? Text(said, "context");
                if (gone is not null && kind == BrowserEvent.TabClosed) { _places.TryRemove(gone, out _); _filled.TryRemove(gone, out _); }
                _hold?.Left(gone, Text(said, "sessionId"), tab);
                break;
        }
    }

    private static string? Text(JsonElement of, string name) => of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Keeps what a page sent when nobody had done anything.</summary>
    private void Learn(BrowserMessage m)
    {
        if (SentRequest.Of(m.Params) is not { } request) return;
        var at = Stopwatch.GetTimestamp();
        _ = Task.Run(async () =>
        {
            await ReadAsync(hub, request, m.Session).ConfigureAwait(false);
            if (request.Shape is not { } shape) return;
            lock (_lock)
            {
                // It went, so it does not go once more.
                _passes.Remove(shape);
                var quiet = Volatile.Read(ref _quietAt);
                // What a person was asked about stays theirs to decide: the page may just try again what they refused.
                if (_own.Count < MostKnown && !_asked.Contains(shape) && (quiet == 0 || Stopwatch.GetElapsedTime(quiet, at) > Aftermath)) _own.Add(shape);
            }
        });
    }

    // ------------------------------------------------------------------ what a hold asks for

    internal string? PlaceOf(string? frame) => frame is not null && _places.TryGetValue(frame, out var place) ? place : null;

    /// <summary>Whether it may go without a question.</summary>
    internal bool Free(SentRequest request, BrowserTab tab)
    {
        if (!request.OpensPage && (request.Frame is null || !_filled.ContainsKey(request.Frame)) && Elsewhere(tab.Id) && (request.Frame is null || Elsewhere(request.Frame))) return true;
        if (request.Shape is not { } shape) return false;
        lock (_lock)
        {
            if (_own.Contains(shape)) return true;
            return _passes.Remove(shape, out var until) && Stopwatch.GetTimestamp() < until;
        }

        // A frame whose address is not known, or that has none of the web, is not elsewhere.
        bool Elsewhere(string frame) => Uri.TryCreate(PlaceOf(frame), UriKind.Absolute, out var at) && at.Scheme is "http" or "https" && Site(at) != Site(request.Address);
    }

    /// <summary>
    /// The last two parts of a name. For shops under one <c>co.uk</c> that is too wide, and then a question too many is asked; a list of all such endings would be needed to tell, and one too short asks too few.
    /// </summary>
    internal static string Site(Uri address) =>
        address.HostNameType == UriHostNameType.Dns ? string.Join('.', address.IdnHost.TrimEnd('.').Split('.')[^Math.Min(2, address.IdnHost.TrimEnd('.').Split('.').Length)..]) : address.Host;

    internal void Asked(string? shape)
    {
        if (shape is null) return;
        lock (_lock) { if (_asked.Count < MostKnown) _asked.Add(shape); }
    }

    internal void Pass(string? shape, bool once)
    {
        if (shape is null) return;
        lock (_lock)
            if (once) _passes[shape] = Stopwatch.GetTimestamp() + (long)(Again.TotalSeconds * Stopwatch.Frequency);
            else _passes.Remove(shape);
    }

    // ------------------------------------------------------------------ commands

    internal static async Task<StepValues> RunAsync(BrowserHub hub, SessionWork work, string? session, params (string Name, string Value)[] more)
    {
        var values = new StepValues { ["session"] = session };
        foreach (var (name, value) in more) values[name] = value;
        await new BrowserSteps(hub).RunAsync(work, values, default).ConfigureAwait(false);
        return values;
    }

    /// <summary>Whether the browser did it. It does not when the request is gone.</summary>
    internal static async Task<bool> TryAsync(BrowserHub hub, SessionWork work, string request, string? session)
    {
        try { await RunAsync(hub, work, session, ("request", request)).ConfigureAwait(false); return true; }
        catch (BrowserException) { return false; }
    }

    /// <summary>Reads what is sent, when the event did not have it. What cannot be read stays null.</summary>
    internal static async Task ReadAsync(BrowserHub hub, SentRequest request, string? session)
    {
        if (request.Body is not null || (hub.Client.Protocol == BrowserProtocol.Bidi && hub.Collector is null)) return;
        try
        {
            var answer = (await RunAsync(hub, SessionWork.ReadSending, session, ("request", request.NetworkId), ("collector", hub.Collector ?? "")).ConfigureAwait(false)).Last;
            if (answer.TryGetProperty("bytes", out var bytes)) request.Body = SentRequest.Bytes(bytes);
            else if (answer.TryGetProperty("postData", out var text))
                request.Body = answer.TryGetProperty("base64Encoded", out var encoded) && encoded.ValueKind == JsonValueKind.True ? text.GetBytesFromBase64() : Encoding.UTF8.GetBytes(text.GetString()!);
        }
        catch (BrowserException) { }
    }
}

/// <summary>How something that was asked about ended.</summary>
internal enum SendingEnd
{
    /// <summary>It is not decided yet.</summary>
    Open,

    /// <summary>Allowed, and let go.</summary>
    Sent,

    /// <summary>The person said no, or there was nobody to ask.</summary>
    Refused,

    /// <summary>Allowed, but the page had given up by then. Nothing was sent. The same may go through once without a question.</summary>
    GaveUp,

    /// <summary>The tab closed, the browser ended, or the step did, before there was an answer. Nothing was sent.</summary>
    Unanswered,
}

/// <param name="Words">What the person said with it.</param>
/// <param name="Error">Why there was no answer, when asking itself failed.</param>
internal sealed record AskedSending(HeldSending Sending, SendingEnd End, string? Words = null, Exception? Error = null);

/// <summary>While it is open, a conversation sends nothing new without a question. Disposing it refuses what was not allowed by then.</summary>
internal sealed class SendingHold : IAsyncDisposable
{
    private readonly BrowserHub _hub;
    private readonly SendingGate _gate;
    private readonly Func<HeldSending, CancellationToken, Task<SendingAnswer>> _ask;
    private readonly Func<SentField, bool>? _secret;
    private readonly CancellationTokenSource _ending = new();
    private readonly CancellationTokenRegistration _cancelled;
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<Held, Task> _held = [];
    private readonly ConcurrentDictionary<BrowserTab, byte> _leaving = [];
    private readonly Dictionary<string, Question> _questions = new(StringComparer.Ordinal);
    private readonly List<Question> _order = [];
    private readonly Dictionary<string, Task> _armed = new(StringComparer.Ordinal);
    private bool _closed;
    private string? _intercept;
    private int _disposed;
    private long _asked, _askingSince;

    internal SendingHold(BrowserHub hub, SendingGate gate, Func<HeldSending, CancellationToken, Task<SendingAnswer>> ask, Func<SentField, bool>? secret, CancellationToken cancellationToken)
    {
        (_hub, _gate, _ask, _secret) = (hub, gate, ask, secret);
        _cancelled = cancellationToken.Register(static ending => ((CancellationTokenSource)ending!).Cancel(), _ending);
        _ = WatchAsync();

        // Nobody tells of the requests of a browser that is gone.
        async Task WatchAsync()
        {
            if (await Task.WhenAny(hub.Browser.Ended, _over.Task).ConfigureAwait(false) != _over.Task) await _ending.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>For how long after it was let go Firefox may still say that it was gone. It took 3 ms.</summary>
    private static readonly TimeSpan LateWord = TimeSpan.FromMilliseconds(100);

    private sealed class Held(SentRequest request, string? session, BrowserTab tab)
    {
        public SentRequest Request => request;
        public string? Session => session;
        public BrowserTab Tab => tab;
        public volatile bool GaveUp, Left;
        private readonly TaskCompletionSource _given = new(TaskCreationOptions.RunContinuationsAsynchronously), _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ends when the page gives it up.</summary>
        public Task Given => _given.Task;

        public void GiveUp() { GaveUp = true; _given.TrySetResult(); }

        /// <summary>Ends when its tab or frame is no more.</summary>
        public Task Gone => _left.Task;

        public void Leave() { Left = true; _left.TrySetResult(); }
        public Question? Question;
    }

    private sealed class Question(HeldSending sending)
    {
        public HeldSending Sending => sending;
        public CancellationTokenSource Pointless { get; } = new();
        public Task<SendingAnswer?> Answer = null!;
        public Exception? Error;
        public SendingEnd End;
        public string? Words;
    }

    /// <summary>What a person was asked about, in order. Complete once the hold is disposed.</summary>
    public IReadOnlyList<AskedSending> Asked { get { lock (_lock) return [.. _order.Select(static q => new AskedSending(q.Sending, q.End, q.Words, q.Error))]; } }

    /// <summary>Whether a person is being asked right now. A command to the page can wait for the same answer: a page that sends and waits stands still.</summary>
    public bool Asking => Volatile.Read(ref _askingSince) != 0;

    /// <summary>How long asking has taken so far. It is the person's time and not the call's.</summary>
    public TimeSpan Waited
    {
        get
        {
            lock (_lock) return TimeSpan.FromSeconds((double)(_asked + (_askingSince == 0 ? 0 : Stopwatch.GetTimestamp() - _askingSince)) / Stopwatch.Frequency);
        }
    }

    /// <summary>Whether something is held that is not decided.</summary>
    public bool Undecided => !_held.IsEmpty;

    /// <summary>Returns when nothing is held that is not decided. More can come after it.</summary>
    public async Task SettledAsync(CancellationToken cancellationToken)
    {
        while (_held.Values.ToArray() is { Length: > 0 } now) await Task.WhenAll(now).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task BeginAsync(BrowserTab tab, IReadOnlyList<BrowserTab> tabs)
    {
        if (_hub.Client.Protocol == BrowserProtocol.Bidi)
        {
            _intercept = (await SendingGate.RunAsync(_hub, SessionWork.HoldSending, null).ConfigureAwait(false)).Last.GetProperty("intercept").GetString();
            return;
        }

        var others = tabs.SelectMany(static t => t.Frames.Keys.Prepend(t.Session!)).Where(s => s != tab.Session).Select(ArmAsync).ToArray();
        await ArmAsync(tab.Session!).ConfigureAwait(false);
        try { await Task.WhenAll(others).ConfigureAwait(false); }
        catch (BrowserException) { /* gone meanwhile, or not to be reached: then the page cannot be either */ }
    }

    /// <summary>CDP: holds a tab or a frame. For one that is new, before it runs.</summary>
    internal Task ArmAsync(string session)
    {
        lock (_lock)
        {
            if (_closed) return Task.CompletedTask;
            return _armed.TryGetValue(session, out var already) ? already : _armed[session] = SendingGate.RunAsync(_hub, SessionWork.HoldSending, session);
        }
    }

    // ------------------------------------------------------------------ on the thread that reads

    internal void Take(BrowserMessage m, BrowserTab tab)
    {
        if (SendingIsFree(m)) { SendingGate.LetGo(_hub, m); return; }
        var held = new Held(SentRequest.Of(m.Params)!, m.Session, tab);
        if (_leaving.ContainsKey(tab)) held.Leave();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held[held] = done.Task;
        _ = Task.Run(async () =>
        {
            try { await DecideAsync(held).ConfigureAwait(false); }
            // Whatever went wrong, it is not sent.
            catch (Exception) { await SendingGate.TryAsync(_hub, SessionWork.RefuseSending, held.Request.Id, held.Session).ConfigureAwait(false); }
            finally
            {
                _held.TryRemove(held, out _);
                done.TrySetResult();
            }
        });

        static bool SendingIsFree(BrowserMessage m) => SentRequest.OnlyReads(m.Params) || SentRequest.Of(m.Params) is null;
    }

    internal void GaveUp(string? request)
    {
        // The question stays: the answer is good for the next try.
        foreach (var held in _held.Keys)
            if (held.Request.NetworkId == request) held.GiveUp();
    }

    internal void Left(string? frame, string? session, BrowserTab tab)
    {
        foreach (var held in _held.Keys)
            if ((session is not null && held.Session == session) || (frame is not null && held.Request.Frame == frame) || (frame == tab.Id && held.Tab == tab)) held.Leave();
        TakeBack();
    }

    /// <summary>Refuses what a tab is about to send, before it is closed: Chrome lets go of what is held in a tab that it is told to close.</summary>
    public async Task LeaveAsync(BrowserTab tab)
    {
        _leaving[tab] = 0;
        var its = _held.Where(h => h.Key.Tab == tab).ToArray();
        foreach (var (held, _) in its) held.Leave();
        TakeBack();
        await Task.WhenAll(its.Select(static h => h.Value)).ConfigureAwait(false);
    }

    private void TakeBack()
    {
        lock (_lock)
            foreach (var question in _order.Where(static q => !q.Answer.IsCompleted))
                if (_held.Keys.Where(h => h.Question == question).ToArray() is { Length: > 0 } about && Array.TrueForAll(about, static h => h.Left)) question.Pointless.CancelAsync();
    }

    // ------------------------------------------------------------------ one request

    private async Task DecideAsync(Held held)
    {
        var request = held.Request;
        await SendingGate.ReadAsync(_hub, request, held.Session).ConfigureAwait(false);
        if (!held.Left && _gate.Free(request, held.Tab)) { await SendingGate.TryAsync(_hub, SessionWork.LetGoSending, request.Id, held.Session).ConfigureAwait(false); return; }

        var question = AskedOnce(held);
        var answer = await Task.WhenAny(question.Answer, held.Gone).ConfigureAwait(false) == held.Gone ? null : await question.Answer.ConfigureAwait(false);
        var goes = answer is { Allowed: true } && !held.GaveUp;
        var sent = goes && await SendingGate.TryAsync(_hub, SessionWork.LetGoSending, request.Id, held.Session).ConfigureAwait(false);
        // Firefox answers for one that is gone as for any other, and tells it only then.
        if (sent && _hub.Client.Protocol == BrowserProtocol.Bidi) sent = await Task.WhenAny(held.Given, Task.Delay(LateWord)).ConfigureAwait(false) != held.Given;
        // Also one that is gone: Firefox would keep it.
        if (!goes) await SendingGate.TryAsync(_hub, SessionWork.RefuseSending, request.Id, held.Session).ConfigureAwait(false);
        lock (_lock)
        {
            question.Words = answer?.Words;
            // A page that gives up often tries again while the person thinks: then the first is gone and the second goes.
            if (question.End != SendingEnd.Sent) question.End = sent ? SendingEnd.Sent : answer is null ? SendingEnd.Unanswered : answer.Allowed ? SendingEnd.GaveUp : SendingEnd.Refused;
            if (answer is { Allowed: true }) _gate.Pass(request.Shape, once: question.End == SendingEnd.GaveUp);
        }
    }

    private Question AskedOnce(Held held)
    {
        var shape = held.Request.Shape;
        lock (_lock)
        {
            if (shape is not null && _questions.TryGetValue(shape, out var same)) return held.Question = same;
            var question = new Question(held.Request.Shown(_secret, _gate.PlaceOf(held.Request.Frame)));
            if (shape is not null) _questions[shape] = question;
            _order.Add(question);
            _gate.Asked(shape);
            held.Question = question;
            question.Answer = Task.Run(() => AskAsync(question));
            return question;
        }
    }

    /// <summary>Null when there was no answer.</summary>
    private async Task<SendingAnswer?> AskAsync(Question question)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token, question.Pointless.Token);
        try
        {
            await _one.WaitAsync(ending.Token).ConfigureAwait(false);
            lock (_lock) _askingSince = Stopwatch.GetTimestamp();
            var asking = _ask(question.Sending, ending.Token);
            try { return await asking.WaitAsync(ending.Token).ConfigureAwait(false); }
            // An answer that was given just before the end counts.
            catch (OperationCanceledException) when (asking.IsCompletedSuccessfully) { return await asking.ConfigureAwait(false); }
            finally
            {
                lock (_lock) { _asked += Stopwatch.GetTimestamp() - _askingSince; _askingSince = 0; }
                _one.Release();
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception e)
        {
            question.Error = e;
            return null;
        }
    }

    // ------------------------------------------------------------------ the end

    /// <summary>Lets go of what was allowed, refuses the rest, and then ends the hold: Chrome lets go of what is still held when it ends.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Task[] armed;
        lock (_lock) { _closed = true; armed = [.. _armed.Values]; }
        await _ending.CancelAsync().ConfigureAwait(false);
        try
        {
            // An end that came before its beginning would leave the tab held.
            foreach (var one in armed) await Quietly(one).ConfigureAwait(false);
            await SettledAsync(default).ConfigureAwait(false);
            if (_hub.Client.End is null)
                if (_intercept is not null) await Quietly(SendingGate.RunAsync(_hub, SessionWork.UnholdSending, null, ("intercept", _intercept))).ConfigureAwait(false);
                // A page that asks stands still, and takes notice of a new hold only when it has gone on and sent something. So it stays held until the next one, and what comes until then is let go.
                else if (!_gate.PageAsks) await Task.WhenAll(_armed.Keys.Select(s => Quietly(SendingGate.RunAsync(_hub, SessionWork.UnholdSending, s)))).ConfigureAwait(false);
            // What was stopped before the browser took notice.
            await SettledAsync(default).ConfigureAwait(false);
        }
        finally
        {
            _gate.Ended(this);
            _over.TrySetResult();
            await _cancelled.DisposeAsync().ConfigureAwait(false);
        }

        static async Task Quietly(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (BrowserException) { /* it is gone, and what it held with it */ }
        }
    }
}
