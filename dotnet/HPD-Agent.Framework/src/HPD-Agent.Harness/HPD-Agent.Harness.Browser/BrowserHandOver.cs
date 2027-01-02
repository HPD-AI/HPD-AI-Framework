using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HPD.Agent.Serialization;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Events;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// The agent asks a person to do something on a page itself, such as a captcha or a second factor. The host shows the page with <see cref="BrowserHandOver.Find"/>, and answers with a
/// <see cref="BrowserHandOverResponseEvent"/> when the person is done or cannot do it.
/// </summary>
[DurableEvent]
[EventType("BROWSER_HAND_OVER_REQUEST")]
public sealed record BrowserHandOverRequestEvent(string RequestId, string Why, string? Address, string? Title) : AgentEvent, IAgentRequestEvent<BrowserHandOverResponseEvent>
{
    public override EventKind Kind { get; init; } = EventKind.Control;
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;
    public string SourceName => "HPD.Browser";
}

/// <param name="Done">Whether the person did what was asked.</param>
/// <param name="Text">What they want to say to the agent.</param>
[DurableEvent]
[EventType("BROWSER_HAND_OVER_RESPONSE")]
public sealed record BrowserHandOverResponseEvent(string RequestId, bool Done, string? Text = null) : AgentEvent, IAgentResponseEvent
{
    public override EventKind Kind { get; init; } = EventKind.Control;
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;
    public override EventDirection Direction { get; init; } = EventDirection.Upstream;
    public string SourceName => "HPD.Browser.Host";
}

/// <summary>The page as a person is shown it.</summary>
/// <param name="Jpeg">The picture; empty while the page asks something in a window of the browser's.</param>
/// <param name="Width">The size of the page in its own points, in which <see cref="BrowserHandOver.PointerAsync"/> takes places. The picture can have more.</param>
/// <param name="Asks">What the page asks in a window of the browser's, which <see cref="BrowserHandOver.AnswerAsync"/> answers: nothing else is possible until then.</param>
public sealed record BrowserHandOverView(ReadOnlyMemory<byte> Jpeg, int Width, int Height, string? Address, string? Title, string? Asks = null);

public enum BrowserPointer { Move, Down, Up }

/// <summary>
/// The page while a person has it. It is in the process where the agent runs: the host brings pictures to the person and their hand to the page. Whoever can reach it has the agent's browser, with all logins in it,
/// so the host has to check who asks.
/// </summary>
public sealed class BrowserHandOver
{
    private static readonly ConcurrentDictionary<string, BrowserHandOver> Open = new(StringComparer.Ordinal);

    /// <summary>A page seldom changes faster than that in a way that a person has to see. After what they do it is looked at at once.</summary>
    private static readonly TimeSpan Looks = TimeSpan.FromMilliseconds(200);

    private readonly BrowserConversation _conversation;
    private readonly SemaphoreSlim _hand = new(1, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly StringBuilder _typed = new();
    private readonly HashSet<string> _before;
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _secret;

    private BrowserHandOver(BrowserConversation conversation)
    {
        _conversation = conversation;
        _before = [.. conversation.TabsEver.Select(static t => t.Id)];
    }

    /// <summary>The page of a request that is open in this process; null when there is none.</summary>
    public static BrowserHandOver? Find(string requestId) => Open.GetValueOrDefault(requestId);

    internal static async Task<BrowserHandOverResponseEvent> RunAsync(BrowserConversation conversation, string why, Func<BrowserHandOverRequestEvent, CancellationToken, Task<BrowserHandOverResponseEvent>> ask, CancellationToken cancellationToken)
    {
        var (given, id) = (new BrowserHandOver(conversation), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        Open[id] = given;
        conversation.HandedOver = true;
        try { return await ask(new(id, why, conversation.Current?.Seen?.Address, conversation.Current?.Seen?.Title), cancellationToken).ConfigureAwait(false); }
        finally
        {
            Open.TryRemove(id, out _);
            await given._ended.CancelAsync().ConfigureAwait(false);
            // What is under way ends first, so that no key of theirs comes after the agent's next one.
            await given._hand.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            given.Forget();
            conversation.HandedOver = false;
        }
    }

    /// <summary>The tab they see: a page that opens another one, as many do to sign in, goes on there and comes back.</summary>
    private PageActor Actor()
    {
        if (_conversation.Tabs.Where(t => !_before.Contains(t.Id)).MaxBy(static t => t.Number) is { } opened) { _before.Add(opened.Id); _conversation.Current = opened; }
        return new(_conversation.Hub, _conversation, _conversation.TabNamed(null));
    }

    /// <summary>The page as it is now, and then each time it looks different, until the person is done.</summary>
    public async IAsyncEnumerable<BrowserHandOverView> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        string? last = null;
        while (!either.IsCancellationRequested)
        {
            var moved = Volatile.Read(ref _moved).Task;
            BrowserHandOverView? view = null;
            try { view = await LookAsync(either.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (either.IsCancellationRequested) { break; }
            // A page that is on its way to another one has no picture.
            catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { }
            if (view is not null)
            {
                var looks = $"{Convert.ToHexString(SHA256.HashData(view.Jpeg.Span))} {view.Width} {view.Height} {view.Address} {view.Title} {view.Asks}";
                if (looks != last) { last = looks; yield return view; }
            }
            await Task.WhenAny(moved, Task.Delay(Looks, CancellationToken.None)).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<BrowserHandOverView> LookAsync(CancellationToken cancellationToken)
    {
        var actor = Actor();
        var tab = actor.Tab;
        if (tab.Dialog is { IsCompletedSuccessfully: true, Result: var asks }) return new(default, 0, 0, tab.Seen?.Address, tab.Seen?.Title, asks.Message);
        await actor.WhereAsync(cancellationToken).ConfigureAwait(false);
        var screen = await actor.ScreenAsync(cancellationToken).ConfigureAwait(false);
        var (image, _, _) = await actor.TakeAsync(screen.Sight, 1, screen.Sight, true, cancellationToken).ConfigureAwait(false);
        return new(image, (int)screen.Sight.Width, (int)screen.Sight.Height, tab.Seen?.Address, tab.Seen?.Title);
    }

    /// <summary>One after the other, and only as long as the person has it.</summary>
    private async Task HandAsync(Func<PageActor, Task> does, CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        try { await _hand.WaitAsync(either.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new InvalidOperationException("The page was given back."); }
        try
        {
            if (_ended.IsCancellationRequested) throw new InvalidOperationException("The page was given back.");
            await does(Actor()).ConfigureAwait(false);
        }
        // It is not theirs to mend: they see the page as it is.
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { }
        finally
        {
            _hand.Release();
            Interlocked.Exchange(ref _moved, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>Moves the pointer, presses a button and lets it go, each by itself, so that something can be dragged too.</summary>
    /// <param name="x">In the page's own points, from the left of what is seen.</param>
    /// <param name="button"><c>left</c>, <c>middle</c> or <c>right</c>.</param>
    /// <param name="count">2 for the second press of a double click.</param>
    public Task PointerAsync(BrowserPointer what, double x, double y, string button = "left", int count = 1, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(x));
        if (button is not ("left" or "middle" or "right")) throw new ArgumentException("left, middle or right.", nameof(button));
        ArgumentOutOfRangeException.ThrowIfNotEqual(count is >= 1 and <= 3, true);
        return HandAsync(actor => { if (what == BrowserPointer.Down) Forget(); return actor.PointerAsync(what, x, y, button, count, cancellationToken); }, cancellationToken);
    }

    /// <summary>Turns the wheel over a place, by points to the right and down.</summary>
    public Task WheelAsync(double x, double y, double right, double down, CancellationToken cancellationToken = default) => HandAsync(actor => actor.WheelAsync(x, y, right, down, KeyModifiers.None, cancellationToken), cancellationToken);

    /// <summary>Writes letters into what has the keyboard.</summary>
    public Task TypeAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return HandAsync(async actor =>
        {
            if (_typed.Length == 0) _secret = await actor.TheirsAsync(cancellationToken).ConfigureAwait(false);
            _typed.Append(text);
            if (_secret) _conversation.Blanks.Add(Theirs, _typed.ToString());
            await actor.LettersAsync(text, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Presses keys together, e.g. <c>enter</c>, <c>backspace</c> or <c>ctrl+a</c>.</summary>
    /// <exception cref="ArgumentException">There is no such key.</exception>
    public Task KeyAsync(string keys, CancellationToken cancellationToken = default)
    {
        KeyChord chord;
        try { chord = KeyChord.Parse(keys); }
        catch (Exception e) when (e is BrowserException or FormatException or KeyNotFoundException) { throw new ArgumentException(e.Message, nameof(keys)); }
        return HandAsync(async actor => { Forget(); await actor.ChordAsync(new(actor.Tab.Id), chord, await actor.OnMacAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false); }, cancellationToken);
    }

    /// <summary>Answers what the page asks in a window of the browser's.</summary>
    public Task AnswerAsync(bool accept, string? text = null, CancellationToken cancellationToken = default) => HandAsync(actor => actor.AnswerAsync(accept, text, cancellationToken), cancellationToken);

    private const string Theirs = "of the person";

    /// <summary>What they wrote into a field for something secret is told to nobody. Here one text ends.</summary>
    private void Forget() { _typed.Clear(); _secret = false; }
}
