using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What the page says of an element.</summary>
/// <param name="Kind">check, select, direct, text, readonly, list, file or other: how it is filled in.</param>
/// <param name="Value">What it holds; null when it holds nothing or must not be read.</param>
/// <param name="Refused">Why the page does not take what it holds.</param>
internal sealed record PageThing(string Ref, string? Role, string? Name, string? Text, string Kind, IReadOnlyList<string> States, string? Value, bool Secret, bool Line, bool Radio, bool Multiple, string? Refused)
{
    public On On => new() { Ref = Ref, Role = Role, Name = Name, Text = Role is null && Name is null ? Text : null };
    public bool Is(string state) => States.Contains(state);

    /// <summary>How it is called in a sentence.</summary>
    public string Said => $"{Role ?? "the thing"}{((Name ?? Text) is { } words ? $" \"{words}\"" : "")} ({Ref})";
}

/// <summary>A point in a document where a press reaches what is meant.</summary>
/// <param name="X">In that document's own pixels, and <paramref name="TopX"/> in those of the tab.</param>
/// <param name="Scaled">A frame around it is shown larger or smaller than it is.</param>
internal sealed record PagePoint(PagePlace Place, double X, double Y, double TopX, double TopY, bool Scaled, PageThing? Thing);

/// <summary>What came of a step, as far as the page shows it.</summary>
/// <param name="Words">How much that can be read is different.</param>
/// <param name="Looks">How many elements changed without that.</param>
internal sealed record PageOutcome(int Words, int Looks, bool Moved, bool Focus, bool Document, bool Address, BrowserTab? Opened, PageDialog? Dialog, int Requests)
{
    /// <summary>It said something in a window of the browser's, and that was answered.</summary>
    public bool Spoke { get; init; }

    /// <summary>A tab that it opened and that was closed again before anybody looked.</summary>
    public BrowserTab? Passed { get; init; }

    /// <summary>A file came.</summary>
    public bool Loads { get; init; }

    /// <summary>Nothing at all did, as far as anybody can tell.</summary>
    public bool Nothing => !Seen && Looks == 0 && Requests == 0;

    /// <summary>Something that can be seen came of it.</summary>
    public bool Seen => Words > 0 || Moved || Document || Address || Opened is not null || Dialog is not null || Spoke || Passed is not null || Loads;
}

/// <summary>Where things stood before a step.</summary>
internal sealed record PageMark(IReadOnlyList<PagePlace> Places, int Started, int Documents, int Moves, int Ended, long Traffic, IReadOnlySet<string> Tabs, long At)
{
    /// <summary>How many downloads the conversation had.</summary>
    public int Loads { get; init; }
}

/// <summary>
/// Acts on a tab as a person's hand would: through the browser, with a pointer and keys. Before, it asks the page whether the element is there, can be used and is not covered; after, whether anything came of it.
/// Nothing is ever forced past a check.
/// </summary>
internal sealed partial class PageActor(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : PageReader(hub, conversation, tab)
{
    /// <summary>Letter by letter, as some pages count the keys and not what the field holds. Longer texts go in at once but for their last one.</summary>
    private const int ByKey = 200;

    /// <summary>The page stands still: how long at the least, and how long a page is waited for that does not.</summary>
    private static readonly TimeSpan Still = TimeSpan.FromMilliseconds(100), Restless = TimeSpan.FromMilliseconds(800), Answers = TimeSpan.FromMilliseconds(1500), Loading = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LetGo = TimeSpan.FromMilliseconds(500);

    private const int PartWaits = 700;

    /// <summary>Whether anything was sent to the page since this was last set to false.</summary>
    public bool Sent { get; set; }

    // ------------------------------------------------------------------ asking the page

    private async Task<JsonElement> SayAsync(PagePlace place, string script, JsonObject with, CancellationToken cancellationToken) => (await AskAsync(place, script, with, cancellationToken).ConfigureAwait(false)).Page;

    private static PageThing? What(JsonElement of) => of.TryGetProperty("what", out var t) && t.ValueKind == JsonValueKind.Object ? Thing(t) : null;

    private static PageThing Thing(JsonElement t)
    {
        bool Is(string name) => t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return new(Text(t, "ref")!, Text(t, "role"), Text(t, "name"), Text(t, "text"), Text(t, "kind") ?? "other", t.TryGetProperty("states", out var states) ? [.. states.EnumerateArray().Select(static s => s.GetString()!)] : [],
            Text(t, "value"), Is("secret"), Is("line"), Is("radio"), Is("multiple"), Text(t, "refused"));
    }

    private static IReadOnlyList<On>? Things(JsonElement of) => of.TryGetProperty("things", out var all) && all.ValueKind == JsonValueKind.Array && all.GetArrayLength() > 0
        ? [.. all.EnumerateArray().Select(static t => new On { Ref = Text(t, "ref"), Role = Text(t, "role"), Name = Text(t, "name"), Text = Text(t, "name") is null ? Text(t, "text") : null })] : null;

    /// <summary>The one thing that is meant. What is named by its words may still be on its way.</summary>
    /// <param name="use">What for: press, write or tick; null when it is only read.</param>
    public async Task<PageFind> ResolveAsync(On on, string? use, CancellationToken cancellationToken)
    {
        var began = System.Environment.TickCount64;
        for (var until = began + (long)BrowserTiming.Wait.TotalMilliseconds; ; await Task.Delay(100, cancellationToken).ConfigureAwait(false))
            try
            {
                var found = await WhichAsync(on, cancellationToken, use).ConfigureAwait(false);
                // Only a part of its name fits: the one that has all of it may be on its way.
                if (found.Exact || System.Environment.TickCount64 - began > PartWaits) return found;
            }
            catch (BrowserException e) when (e.Refusal is Refusal.NotFound && System.Environment.TickCount64 < until) { }
    }

    /// <summary>A point where a press reaches the thing, in every frame around it too.</summary>
    /// <param name="hover">A disabled one will do, and something in it too.</param>
    /// <param name="strict">It was named by its ref alone, so it has to be what the agent was shown.</param>
    public async Task<PagePoint> ReadyAsync(PageFind thing, bool hover, bool strict, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing.Place, "ready", new() { ["on"] = thing.Ref, ["hover"] = hover, ["strict"] = strict }, cancellationToken).ConfigureAwait(false);
        var what = What(said);
        if (Text(said, "no") is { } no) throw Refused(no, thing.Ref, what, said);
        var (x, y) = (said.GetProperty("x").GetDouble(), said.GetProperty("y").GetDouble());
        var (topX, topY, scaled) = await TopAsync(thing.Place, x, y, what, cancellationToken).ConfigureAwait(false);
        return new(thing.Place, x, y, topX, topY, scaled, what);
    }

    /// <exception cref="BrowserException">It is something else than what the agent was shown.</exception>
    public async Task SameAsync(PageFind thing, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing.Place, "same", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false);
        if (Text(said, "no") is { } no) throw Refused(no, thing.Ref, null, said);
    }

    /// <summary>A point of a frame as one of the tab. A banner over a frame covers what is in it.</summary>
    private async Task<(double X, double Y, bool Scaled)> TopAsync(PagePlace place, double x, double y, PageThing? what, CancellationToken cancellationToken)
    {
        var scaled = false;
        for (var at = place; at.Parent is { } parent; at = parent)
        {
            var said = await SayAsync(parent, "through", new() { ["on"] = at.Within, ["x"] = x, ["y"] = y }, cancellationToken).ConfigureAwait(false);
            if (Text(said, "no") is { } no) throw Refused(no, what?.Ref ?? at.Within!, what, said);
            (x, y) = (said.GetProperty("x").GetDouble(), said.GetProperty("y").GetDouble());
            scaled |= said.GetProperty("scaled").GetBoolean();
        }
        return (x, y, scaled);
    }

    private static BrowserException Refused(string no, string name, PageThing? what, JsonElement said)
    {
        var thing = what?.Said ?? name;
        var things = Things(said);
        return no switch
        {
            "other" => new(Refusal.StaleElement, said.GetProperty("things")[0].TryGetProperty("beside", out var beside) && beside.ValueKind == JsonValueKind.String
                ? $"{name} stands beside other words now: \"{beside.GetString()}\"." : $"{name} is something else now.") { Hint = "The page has changed since you were shown it. If you mean it as it is now, do the same again.", Things = things },
            "disabled" => new(Refusal.ElementDisabled, $"{thing} is disabled.") { Hint = "The page lets it be used when something else is done first, such as a field that is missing." },
            "hidden" => new(Refusal.ElementHidden, $"{thing} is in the page and cannot be seen.") { Hint = "Something has to be opened first." },
            "moving" => new(Refusal.ElementMoving, $"{thing} does not stand still."),
            "covered" => new(Refusal.ElementCovered, $"Something lies over {thing}.") { Hint = "It is in things, with what can be pressed in it. Close it or answer it first.", Things = things },
            "option" => new(Refusal.ActionUnsupported, $"{thing} is in a list that only the browser opens.") { Hint = "Choose it with fill: {\"on\": the list, \"value\": \"its words\"}." },
            _ => Gone(name),
        };
    }

    // ------------------------------------------------------------------ before and after

    /// <summary>Notes where things stand, in the tab and in the frame that is meant.</summary>
    public async Task<PageMark> MarkAsync(PagePlace? at, CancellationToken cancellationToken)
    {
        if (Mark is { } before) await DoneAsync(before, cancellationToken).ConfigureAwait(false);
        List<PagePlace> places = [Whole];
        if (at is not null && at.Depth > 0) places.Add(at);
        foreach (var place in places) await SayAsync(place, "mark", [], cancellationToken).ConfigureAwait(false);
        var m = Tab.Moves;
        return Mark = new(places, m.Started, m.Documents, m.Places, m.Ended, Tab.Traffic.Sequence, conversation.TabsEver.Select(static t => t.Id).ToHashSet(StringComparer.Ordinal), System.Environment.TickCount64) { Loads = conversation.Downloads.Begun };
    }

    /// <summary>The last mark that nobody is done with.</summary>
    public PageMark? Mark { get; private set; }

    /// <summary>
    /// Waits until what the step set off has come: another document that can be read, or a page that stands still. A page that never does is not waited for.
    /// </summary>
    /// <param name="answers">How long what the page asks its server for is waited for.</param>
    /// <summary>While it is open, a person may be asked about what the page sends.</summary>
    public SendingHold? Hold { get; init; }

    public async Task SettleAsync(PageMark mark, CancellationToken cancellationToken, TimeSpan? answers = null)
    {
        var (patience, began) = (answers ?? Answers, System.Environment.TickCount64);
        TimeSpan Since(long at) => TimeSpan.FromMilliseconds(System.Environment.TickCount64 - at);
        var (m, arrived) = (Tab.Moves, 0L);
        while (!Tab.Closed && !Tab.Dialog.IsCompletedSuccessfully)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Hold is { Undecided: true })
            {
                // The person's time is not the page's: what comes of the step comes after the answer.
                await Hold.SettledAsync(cancellationToken).ConfigureAwait(false);
                mark = mark with { At = System.Environment.TickCount64 };
                continue;
            }
            if (m.Documents > mark.Documents)
            {
                // Somewhere else: until it can be read, and then a little for what it does by itself.
                if (Since(mark.At) > BrowserTiming.Load) return;
                if (!m.Readable) { await Task.WhenAny(m.Next, Task.Delay(100, cancellationToken)).ConfigureAwait(false); continue; }
                if (arrived == 0) arrived = System.Environment.TickCount64;
                if (await QuietAsync(Whole, cancellationToken).ConfigureAwait(false) is var still && still >= Still && (m.Loaded || Tab.Traffic.OpenSince(mark.Traffic) == 0) || Since(arrived) > Loading) return;
            }
            else if (m.Started > mark.Started && m.Ended == mark.Ended && Since(mark.At) < BrowserTiming.Load && (Tab.Traffic.OpenSince(mark.Traffic) > 0 || Since(mark.At) < Answers))
            {
                // It has set out and not arrived.
                await Task.WhenAny(m.Next, Task.Delay(50, cancellationToken)).ConfigureAwait(false);
                continue;
            }
            else
            {
                var still = TimeSpan.MaxValue;
                foreach (var place in mark.Places)
                    if (await QuietAsync(place, cancellationToken).ConfigureAwait(false) is var quiet && quiet < still) still = quiet;
                var waits = Tab.Traffic.OpenSince(mark.Traffic) > 0 && Since(mark.At) < patience;
                if (!waits && Since(began) >= Still && (still >= Still || Since(mark.At) > Restless)) return;
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TimeSpan> QuietAsync(PagePlace place, CancellationToken cancellationToken)
    {
        try { return TimeSpan.FromMilliseconds((await SayAsync(place, "quiet", [], cancellationToken).ConfigureAwait(false)).GetProperty("quiet").GetInt32()); }
        // A frame that is gone says no more; a page that is being replaced is not still.
        catch (BrowserException e) when (e.Refusal is not (Refusal.BrowserLost or Refusal.TabCrashed or Refusal.DialogOpen)) { return place.Depth > 0 ? TimeSpan.MaxValue : TimeSpan.Zero; }
        catch (BrowserException e) when (e.Refusal is Refusal.DialogOpen) { return TimeSpan.Zero; }
    }

    /// <summary>What came of the step that began with this mark.</summary>
    public async Task<PageOutcome> OutcomeAsync(PageMark mark, PageFind? thing, CancellationToken cancellationToken)
    {
        var (words, looks, moved, focus) = (0, 0, false, false);
        var m = Tab.Moves;
        if (!Tab.Closed && !Tab.Dialog.IsCompletedSuccessfully && m.Documents == mark.Documents)
            foreach (var place in mark.Places)
                try
                {
                    var said = await SayAsync(place, "after", new() { ["on"] = thing?.Place.Frame == place.Frame ? thing.Ref : null }, cancellationToken).ConfigureAwait(false);
                    if (said.TryGetProperty("fresh", out _)) { words++; continue; }              // its document is another one
                    words += said.GetProperty("words").GetInt32();
                    looks += said.GetProperty("looks").GetInt32();
                    moved |= said.GetProperty("moved").GetBoolean();
                    focus |= said.GetProperty("focus").GetBoolean();
                }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { if (place.Depth > 0) words++; }            // the frame went with the step
        var opened = conversation.Tabs.Where(t => !mark.Tabs.Contains(t.Id) && (t.OpenedBy == Tab.Id || t.OpenedBy is null)).OrderBy(static t => t.Number).LastOrDefault();
        return new(words, looks, moved, focus, m.Documents != mark.Documents, m.Places != mark.Moves, opened, Tab.Dialog is { IsCompletedSuccessfully: true } asks ? asks.Result : null, Tab.Traffic.CountSince(mark.Traffic))
            { Loads = Conversation.Downloads.Folder is not null && Conversation.Downloads.Begun > mark.Loads, Passed = Conversation.TabsEver.Where(t => t.Closed && t.OpenedBy == Tab.Id && !mark.Tabs.Contains(t.Id)).MaxBy(static t => t.Number) };
    }

    /// <summary>What changes from here on, the page does by itself.</summary>
    public async Task DoneAsync(PageMark mark, CancellationToken cancellationToken)
    {
        Mark = null;
        if (Tab.Closed || Tab.Dialog.IsCompletedSuccessfully || Tab.Moves.Documents != mark.Documents) return;
        foreach (var place in mark.Places)
            try { await SayAsync(place, "done", [], cancellationToken).ConfigureAwait(false); }
            catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { /* it is gone */ }
    }

    // ------------------------------------------------------------------ the pointer

    /// <summary>
    /// Brings the pointer there and looks once more. Its arrival can open something under it, and then another place of the thing is looked for, or it is refused with what lies over it.
    /// </summary>
    /// <param name="mark">Called when the pointer is there: what it opened by coming is not what the press came to.</param>
    public async Task<(PagePoint At, PageMark Mark)> AimAsync(PageFind thing, bool strict, Func<Task<PageMark>> mark, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            var at = await ReadyAsync(thing, false, strict, cancellationToken).ConfigureAwait(false);
            await PointAsync(at, cancellationToken).ConfigureAwait(false);
            var marked = await mark().ConfigureAwait(false);
            var said = await SayAsync(thing.Place, "arm", new() { ["on"] = thing.Ref, ["x"] = at.X, ["y"] = at.Y }, cancellationToken).ConfigureAwait(false);
            if (Text(said, "no") is null)
            {
                var (x, y, _) = await TopAsync(at.Place, at.X, at.Y, at.Thing, cancellationToken).ConfigureAwait(false);
                if (Math.Abs(x - at.TopX) + Math.Abs(y - at.TopY) <= 2) return (at, marked);
                said = default;
            }
            if (tries == 3) throw said.ValueKind == JsonValueKind.Object ? Refused(Text(said, "no")!, thing.Ref, What(said), said) : Refused("moving", thing.Ref, at.Thing, default);
        }
    }

    /// <summary>Brings the pointer to a point and leaves it there.</summary>
    public async Task HoverAsync(PagePoint at, CancellationToken cancellationToken)
    {
        await PointAsync(at, cancellationToken).ConfigureAwait(false);
        Sent = true;
    }

    private async Task PointAsync(PagePoint at, CancellationToken cancellationToken)
    {
        var values = Pointer(at);
        try { await RunAsync(BrowserAction.Hover, values, cancellationToken).ConfigureAwait(false); }
        catch (PageReplacedException) { }
        // A pointer that came and went is no press.
        Sent = false;
    }

    private StepValues Pointer(PagePoint at)
    {
        // Firefox takes a point in a frame as if the frame were shown as large as it is, so there it is one of the tab.
        var (values, cdp) = (Input(at.Scaled ? Whole : at.Place), Protocol == BrowserProtocol.Cdp);
        values["x"] = cdp ? at.TopX : Math.Floor(at.Scaled ? at.TopX : at.X);
        values["y"] = cdp ? at.TopY : Math.Floor(at.Scaled ? at.TopY : at.Y);
        return values;
    }

    /// <summary>Presses at a point. That a dialog opens or the page goes while the button is down is what the press came to.</summary>
    public async Task ClickAsync(PagePoint at, string button, int count, KeyModifiers held, CancellationToken cancellationToken)
    {
        var cdp = Protocol == BrowserProtocol.Cdp;
        var values = Pointer(at);
        values["button"] = cdp ? button : button switch { "left" => 0, "middle" => 1, _ => 2 };
        values["count"] = count;
        await RunInputAsync(BrowserAction.Click, values, held, cancellationToken).ConfigureAwait(false);
        if (Tab.Closed || Tab.Dialog.IsCompletedSuccessfully || at.Thing is not { } thing) return;
        try
        {
            // It changed in the very moment. The page has heard nothing of it.
            var said = await SayAsync(at.Place, "disarm", [], cancellationToken).ConfigureAwait(false);
            if (said.TryGetProperty("missed", out var missed) && missed.ValueKind == JsonValueKind.Array)
            {
                Sent = false;
                throw new BrowserException(Refusal.ElementCovered, $"{missed[0].GetProperty("ref").GetString()} came where {thing.Said} was, in the moment of the press, so it was stopped.")
                    { Hint = "Try again.", Things = [new() { Ref = Text(missed[0], "ref"), Role = Text(missed[0], "role"), Name = Text(missed[0], "name") }] };
            }
        }
        catch (BrowserException e) when (e.Refusal is not (Refusal.ElementCovered or Refusal.BrowserLost)) { /* its page or frame went with the press */ }
    }

    /// <summary>A dialog came while it was pressed or typed, and the rest of it was not sent.</summary>
    public bool Interrupted { get; private set; }

    private StepValues Input(PagePlace place) => new() { ["frame"] = Protocol == BrowserProtocol.Cdp ? Tab.Id : place.Frame };

    private async Task RunInputAsync(BrowserAction action, StepValues values, KeyModifiers held, CancellationToken cancellationToken)
    {
        if (held != KeyModifiers.None) { values["held"] = held; values["modifiers"] = (int)held; }
        try { await RunAsync(action, values, cancellationToken).ConfigureAwait(false); }
        catch (PageReplacedException) { }
        catch (BrowserException e) when (e.Refusal == Refusal.DialogOpen && Sent) { Interrupted = true; }
        finally
        {
            await ReleaseAsync(values).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ the keyboard

    /// <summary>What a field is and holds after it was given the keyboard, and whether the keyboard came to it.</summary>
    /// <param name="Placed">Whether the cursor could be put after what is there.</param>
    internal sealed record Keyboard(PagePlace Place, PageThing? What, bool Same, bool Takes, bool Placed = true);

    /// <summary>Gives a field the keyboard, with the cursor after what is there or all of it chosen.</summary>
    public async Task<Keyboard> FocusAsync(PageFind thing, bool all, bool cursor, CancellationToken cancellationToken)
    {
        // The frame first: a field of a frame that has no keyboard gets one of its own, and the keys go elsewhere.
        for (var (at, chain) = (thing.Place, new Stack<PagePlace>()); ; at = at.Parent)
        {
            if (at.Parent is not null) { chain.Push(at); continue; }
            foreach (var frame in chain) await SayAsync(frame.Parent!, "focus", new() { ["on"] = frame.Within, ["place"] = false }, cancellationToken).ConfigureAwait(false);
            break;
        }
        var said = await SayAsync(thing.Place, "focus", new() { ["on"] = thing.Ref, ["all"] = all, ["place"] = cursor }, cancellationToken).ConfigureAwait(false);
        if (Text(said, "no") is not null) throw Gone(thing.Ref);
        return new(thing.Place, What(said), said.GetProperty("same").GetBoolean(), said.GetProperty("takes").GetBoolean(), said.GetProperty("placed").GetBoolean());
    }

    /// <summary>What has the keyboard, in whichever frame; null when nothing has.</summary>
    public async Task<Keyboard?> KeyboardAsync(CancellationToken cancellationToken)
    {
        for (var place = Whole; ;)
        {
            var said = await SayAsync(place, "keyboard", [], cancellationToken).ConfigureAwait(false);
            if (Text(said, "frame") is { } inner)
            {
                if (place.Depth >= PageTables.FrameDepth || await InnerAsync(place, inner, cancellationToken).ConfigureAwait(false) is not { } next) return null;
                place = next;
                continue;
            }
            return What(said) is { } what ? new(place, what, true, said.GetProperty("takes").GetBoolean()) : null;
        }
    }

    /// <summary>The address of the document in a frame, as the browser has it.</summary>
    public async Task<string?> AddressAsync(PagePlace place, CancellationToken cancellationToken) => Text(await SayAsync(place, "here", [], cancellationToken).ConfigureAwait(false), "at");

    /// <summary>Puts the cursor after what has the keyboard holds, or chooses all of it.</summary>
    public Task PlaceAsync(Keyboard keyboard, bool all, CancellationToken cancellationToken) => SayAsync(keyboard.Place, "focus", new() { ["all"] = all, ["place"] = true }, cancellationToken);

    /// <summary>Writes into a field that has the keyboard. What was chosen goes. Keys for anything else are stopped.</summary>
    /// <param name="text">Its line breaks are letters, and not the enter key, which sends in many places.</param>
    /// <returns>Where the keyboard went when the page gave it to something else before the end, and the field that had it last.</returns>
    public async Task<(PageThing? Strayed, string? Last)> WriteAsync(PagePlace place, string field, string text, CancellationToken cancellationToken, Action<string?>? checks = null)
    {
        text = text.ReplaceLineEndings("\n");
        var bidi = Protocol == BrowserProtocol.Bidi;
        // These are special keys on BiDi, and nobody's letters.
        if (text.Any(static c => c is >= '\uE000' and <= '\uE05D')) throw new BrowserException(Refusal.TextDropped, "The text has characters that stand for keys, which cannot be typed as letters.");
        if (bidi && text.Contains('\t')) throw new BrowserException(Refusal.TextDropped, "This browser takes a tab for the key that goes to the next field.") { Hint = "Use spaces." };
        Interrupted = false;
        _leaves = (Tab.Moves.Started, Tab.Moves.Documents);
        // From here on the keys go into this field of this document or nowhere.
        var opened = await SayAsync(place, "types", new() { ["on"] = field }, cancellationToken).ConfigureAwait(false);
        try
        {
            checks?.Invoke(Text(opened, "at"));
            if (text.Length == 0) await ChordAsync(place, KeyChord.Parse("backspace"), false, cancellationToken).ConfigureAwait(false);
            else if (bidi && text.Contains('\n'))
                foreach (var (line, i) in text.Split('\n').Select(static (l, i) => (l, i)))
                {
                    if (i > 0) await ChordAsync(place, KeyChord.Parse("shift+enter"), false, cancellationToken).ConfigureAwait(false);
                    if (line.Length > 0) await LettersAsync(line).ConfigureAwait(false);
                }
            else await LettersAsync(text).ConfigureAwait(false);
        }
        finally { _leaves = null; }

        if (Tab.Closed || Tab.Dialog.IsCompletedSuccessfully) return (null, null);
        try
        {
            var said = await SayAsync(place, "typed", [], cancellationToken).ConfigureAwait(false);
            return (What(said), Text(said, "last"));
        }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { return (null, null); }

        async Task LettersAsync(string letters)
        {
            var values = Input(place);
            var head = !bidi && letters.Length > ByKey ? letters.Length - (char.IsLowSurrogate(letters[^1]) ? 2 : 1) : 0;
            if (head > 0)
            {
                Sent = true;
                await SendAsync(Insert, StepTemplate.Fill(Insert.Params, new Dictionary<string, object?> { ["value"] = letters[..head] }), values, cancellationToken).ConfigureAwait(false);
            }
            values["text"] = letters[head..];
            await RunInputAsync(BrowserAction.Type, values, KeyModifiers.None, cancellationToken).ConfigureAwait(false);
        }
    }

    // Set while a field is written into: when its page goes, the rest must not go into the next one.
    private (int Started, int Documents)? _leaves;

    private static readonly SendStep Insert = new("Input.insertText", """{"text":"$value"}""", StepTarget.Tab);

    /// <summary>Presses keys together.</summary>
    public async Task ChordAsync(PagePlace place, KeyChord chord, bool mac, CancellationToken cancellationToken)
    {
        var (held, values) = (chord.On(mac), Input(place));
        var key = chord.Key;
        Key(values, key);
        // With ctrl or command a key writes nothing.
        if (key.Text is { } text && (held & (KeyModifiers.Ctrl | KeyModifiers.Meta)) == 0) values["text"] = text;
        // On a Mac Chrome does not edit by a shortcut alone.
        if (mac && Protocol == BrowserProtocol.Cdp && held.HasFlag(KeyModifiers.Meta) && BrowserKeys.MacCommand(string.Join('+', BrowserKeys.Modifiers.Where(m => m.Modifier != KeyModifiers.Meta && held.HasFlag(m.Modifier)).Select(static m => m.Name).Append(chord.Name.ToLowerInvariant()))) is { } command)
            values["commands"] = new[] { command };
        await RunInputAsync(BrowserAction.Keys, values, held, cancellationToken).ConfigureAwait(false);
    }

    private void Key(StepValues values, NativeKey key)
    {
        if (Protocol == BrowserProtocol.Bidi) { values["key"] = key.Bidi.ToString(); return; }
        (values["key"], values["code"], values["vk"]) = (key.Key, key.Code, key.VirtualKey);
    }

    /// <summary>Whether the browser runs on a Mac, where the main modifier is another one.</summary>
    public async Task<bool> OnMacAsync(CancellationToken cancellationToken) => conversation.Mac ??= (await SayAsync(Whole, "where", [], cancellationToken).ConfigureAwait(false)).TryGetProperty("mac", out var mac) && mac.GetBoolean();

    // ------------------------------------------------------------------ fields

    public async Task<JsonElement> FieldAsync(PageFind thing, string script, JsonObject with, CancellationToken cancellationToken)
    {
        with["on"] = thing.Ref;
        if (script is "set" or "choose") Sent = true;
        var said = await SayAsync(thing.Place, script, with, cancellationToken).ConfigureAwait(false);
        return Text(said, "no") is "gone" ? throw Gone(thing.Ref) : said;
    }

    /// <summary>What it is and holds, and whether that is this. Null when it is gone.</summary>
    public async Task<(PageThing What, bool? Same, int Length)?> HeldAsync(PageFind thing, string? wanted, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing.Place, "held", new() { ["on"] = thing.Ref, ["wanted"] = wanted }, cancellationToken).ConfigureAwait(false);
        return What(said) is { } what ? (what, said.TryGetProperty("same", out var same) ? same.GetBoolean() : null, said.GetProperty("length").GetInt32()) : null;
    }

    internal static new string? Text(JsonElement of, string name) => PageReader.Text(of, name);
    internal static IReadOnlyList<On>? ThingsOf(JsonElement of) => Things(of);
    internal static PageThing? ThingOf(JsonElement of) => What(of);

    // ------------------------------------------------------------------ the browser's own

    /// <summary>Opens an address. What the browser says against it is its own reason.</summary>
    public async Task NavigateAsync(string url, CancellationToken cancellationToken)
    {
        var values = new StepValues { ["url"] = url, ["frame"] = Tab.Id };
        Sent = true;
        try { await RunAsync(BrowserAction.Navigate, values, cancellationToken).ConfigureAwait(false); }
        catch (PageReplacedException) { return; }                 // it has gone there
        catch (BrowserException e) when (e.Refusal == Refusal.BrowserError) { throw Failed(url, e.Message); }
        if (Protocol == BrowserProtocol.Cdp && Text(values.Last, "errorText") is { Length: > 0 } why && !(values.Last.TryGetProperty("isDownload", out var load) && load.GetBoolean())) throw Failed(url, why);
    }

    internal static BrowserException Failed(string url, string why) => new(Refusal.NavigationFailed, $"{new Uri(url).GetLeftPart(UriPartial.Path)} did not open: {why}.")
    {
        Hint = why.Contains("NAME_NOT_RESOLVED", StringComparison.Ordinal) || why.Contains("dns", StringComparison.OrdinalIgnoreCase) ? "There is no such site, or this browser may not reach it."
            : why.Contains("PROXY", StringComparison.OrdinalIgnoreCase) || why.Contains("TUNNEL", StringComparison.Ordinal) || why.Contains("BLOCKED", StringComparison.Ordinal) || why.Contains("ACCESS_DENIED", StringComparison.Ordinal) ? "This browser may not reach that site. Trying again does not help." : null,
    };

    /// <summary>Goes back or forward, or loads anew.</summary>
    public async Task GoAsync(string where, CancellationToken cancellationToken)
    {
        var values = new StepValues { ["frame"] = Tab.Id, ["delta"] = where == "back" ? -1 : 1 };
        Sent = true;
        try { await RunAsync(where switch { "back" => BrowserAction.Back, "forward" => BrowserAction.Forward, _ => BrowserAction.Reload }, values, cancellationToken).ConfigureAwait(false); }
        catch (PageReplacedException) { }
        catch (BrowserException e) when (e.Refusal == Refusal.BrowserError && where != "reload" && e.Message.Contains("history", StringComparison.OrdinalIgnoreCase)) { throw NoEntry(where); }
    }

    private static BrowserException NoEntry(string where) => new(Refusal.NoHistoryEntry, $"There is no page to go {where} to.");

    public Task ResizeAsync(PageSize size, CancellationToken cancellationToken) => Protocol == BrowserProtocol.Bidi && size.Phone
        ? throw new BrowserException(Refusal.ActionUnsupported, "This browser cannot show a page as a phone does. It can be as narrow as one.")
        : RunAsync(BrowserAction.SetViewport, new() { ["frame"] = Tab.Id, ["width"] = size.Width, ["height"] = size.Height, ["scale"] = 1, ["mobile"] = size.Phone }, cancellationToken);

    /// <summary>Answers what the page asks. While it does nothing else is answered, so this does not go through the page.</summary>
    public async Task AnswerAsync(bool accept, string? text, CancellationToken cancellationToken)
    {
        if (Tab.Dialog is not { IsCompletedSuccessfully: true } asks) throw new BrowserException(Refusal.InvalidStep, $"The page in {Tab.Name} asks nothing.");
        // What stands there already is the answer when nobody writes another.
        if (accept && asks.Result.Type == "prompt") text ??= asks.Result.Default;
        var values = new StepValues { ["accept"] = accept, ["dialog_frame"] = asks.Result.Frame ?? Tab.Id };
        if (text is not null) values["text"] = text;
        var step = BrowserActions.For(BrowserAction.AnswerDialog).Routes[0].Steps(Protocol).OfType<SendStep>().Single();
        Sent = true;
        await Hub.Client.SendAsync(step.Method, StepTemplate.Fill(step.Params, values), Tab.Session, cancellationToken: cancellationToken).ConfigureAwait(false);
        Tab.Asks(null, asks.Result);
        if (Tab.Down is var (method, parameters) && !Tab.Dialog.IsCompletedSuccessfully)
        {
            // What was down when the dialog came stays down for the page until it hears otherwise.
            Tab.Down = null;
            try { await Hub.Client.SendAsync(method, parameters, Tab.Session, cancellationToken: cancellationToken).WaitAsync(LetGo, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or BrowserException { Refusal: not Refusal.BrowserLost }) { }
        }
    }

    public Task CloseAsync(CancellationToken cancellationToken) { Sent = true; return RunAsync(BrowserAction.CloseTab, new() { ["frame"] = Tab.Id }, cancellationToken); }

    /// <summary>Sends a command of the browser's own protocol to the tab.</summary>
    public async Task<JsonElement> RawAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        Sent = true;
        var asks = Tab.Dialog;
        var answer = Hub.Client.SendAsync(method, Encoding.UTF8.GetBytes(parameters.GetRawText()), Protocol == BrowserProtocol.Cdp ? Tab.Session : null, cancellationToken: cancellationToken);
        if (await Task.WhenAny(answer, asks).ConfigureAwait(false) == answer) return await answer.ConfigureAwait(false);
        _ = answer.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return default;
    }

    // ------------------------------------------------------------------ the vocabulary's steps

    public override bool Holds(StepCondition condition, StepValues values) => condition switch
    {
        StepCondition.KeyHasText => values.ContainsKey("text"),
        StepCondition.Carried => values.ContainsKey("carried"),
        StepCondition.NotCarried => !values.ContainsKey("carried"),
        StepCondition.CharacterHasKey => values.ContainsKey("key"),
        StepCondition.CharacterWithoutKey => !values.ContainsKey("key"),
        StepCondition.TargetIsField => values.ContainsKey("element"),
        StepCondition.ChooserNamedField => values.ContainsKey("node"),
        _ => base.Holds(condition, values),
    };

    public override IEnumerable<StepValues> Rounds(StepRepeat repeat, StepValues values) => repeat switch
    {
        StepRepeat.Clicks => Enumerable.Range(1, (int)values["count"]!).Select(static n => new StepValues { ["n"] = n }),
        StepRepeat.Characters => Letters((string)values["text"]!),
        StepRepeat.DragStarts => Starts(values),
        StepRepeat.DragMoves => Moves(values),
        _ => base.Rounds(repeat, values),
    };

    private IEnumerable<StepValues> Letters(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            var (letter, one) = (rune.ToString(), new StepValues());
            var key = letter.Length == 1 && letter is not ("\n" or "\t") ? BrowserKeys.Printing(letter[0]) : null;
            if (Protocol == BrowserProtocol.Bidi) one["key"] = letter;
            else if (key is var (native, shift))
            {
                Key(one, native);
                if (native.Text is { } writes) one["text"] = writes;
                if (shift) one["modifiers"] = (int)KeyModifiers.Shift;
            }
            else one["character"] = letter;
            yield return one;
        }
    }

    /// <summary>The page's own functions have run before: what they found is in the values.</summary>
    public override Task RunAsync(PageFunction function, StepValues values, CancellationToken cancellationToken) => Task.CompletedTask;

    public override async Task RunAsync(HarnessWork work, StepValues values, CancellationToken cancellationToken)
    {
        switch (work)
        {
            case HarnessWork.TopPoint or HarnessWork.TypeKeys or HarnessWork.Whole or HarnessWork.AllowedFile: break;       // they were copied from the agent's folders
            case HarnessWork.DragEnd: await DragEndAsync(values).ConfigureAwait(false); break;
            case HarnessWork.Chord:
                if (values.TryGetValue("held", out var held))
                    foreach (var (modifier, _, key) in BrowserKeys.Modifiers)
                        if (((KeyModifiers)held!).HasFlag(modifier)) await ModifierAsync(key, modifier, true, values, null, cancellationToken).ConfigureAwait(false);
                break;
            case HarnessWork.Release: await ReleaseAsync(values).ConfigureAwait(false); break;
            case HarnessWork.HistoryEntry:
                var (at, entries) = (values.Last.GetProperty("currentIndex").GetInt32() + (int)values["delta"]!, values.Last.GetProperty("entries"));
                if (at < 0 || at >= entries.GetArrayLength()) { Sent = false; throw NoEntry((int)values["delta"]! < 0 ? "back" : "forward"); }
                values["entry"] = entries[at].GetProperty("id").GetInt32();
                break;
            default: await base.RunAsync(work, values, cancellationToken).ConfigureAwait(false); break;
        }
    }

    private async Task ModifierAsync(NativeKey key, KeyModifiers modifier, bool down, StepValues values, TimeSpan? within, CancellationToken cancellationToken)
    {
        var pressed = values.TryGetValue("pressed", out var p) ? (KeyModifiers)p! : KeyModifiers.None;
        pressed = down ? pressed | modifier : pressed & ~modifier;
        values["pressed"] = pressed;
        Sent = true;
        var (method, parameters) = Protocol == BrowserProtocol.Cdp
            ? ("Input.dispatchKeyEvent", StepTemplate.Fill("""{"type":"$type","key":"$key","code":"$code","windowsVirtualKeyCode":"$vk","modifiers":"$modifiers"}""",
                new Dictionary<string, object?> { ["type"] = down ? "rawKeyDown" : "keyUp", ["key"] = key.Key, ["code"] = key.Code, ["vk"] = key.VirtualKey, ["modifiers"] = (int)pressed }))
            : ("input.performActions", StepTemplate.Fill("""{"context":"$frame","actions":[{"type":"key","id":"keyboard","actions":[{"type":"$type","value":"$value"}]}]}""",
                new Dictionary<string, object?> { ["frame"] = values["frame"], ["type"] = down ? "keyDown" : "keyUp", ["value"] = key.Bidi.ToString() }));
        await Hub.Client.SendAsync(method, parameters, Protocol == BrowserProtocol.Cdp ? Tab.Session : null, within, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lets go of what is still held, in the opposite order, also when something came between. Once, and not waited for long.</summary>
    private async Task ReleaseAsync(StepValues values)
    {
        if (!values.TryGetValue("pressed", out var held)) return;
        foreach (var (modifier, _, key) in BrowserKeys.Modifiers.Reverse())
            if (((KeyModifiers)held!).HasFlag(modifier))
                try { await ModifierAsync(key, modifier, false, values, LetGo, CancellationToken.None).ConfigureAwait(false); }
                catch (BrowserException) { /* the page or the frame went with what was pressed */ }
        values.Remove("pressed");
    }

    public override async Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken)
    {
        var input = step.Method.StartsWith("Input.", StringComparison.Ordinal) || step.Method.StartsWith("input.", StringComparison.Ordinal);
        if (!input) { await base.SendAsync(step, parameters, values, cancellationToken).ConfigureAwait(false); return; }
        if (step.Method == "input.releaseActions")
        {
            // In the tab and not in the frame, which may have gone with the press. That it fails is no failure of the press.
            try { await Hub.Client.SendAsync(step.Method, StepTemplate.Fill("""{"context":"$tab"}""", new Dictionary<string, object?> { ["tab"] = Tab.Id }), null, LetGo, cancellationToken).ConfigureAwait(false); }
            catch (BrowserException) { }
            return;
        }
        if (_leaves is var (started, documents) && (Tab.Moves.Started != started || Tab.Moves.Documents != documents)) throw new PageReplacedException();
        Sent = true;
        // What lets go of it, should something come between.
        if (step.Method == "Input.dispatchMouseEvent" && step.Params.Contains("mousePressed", StringComparison.Ordinal)) Tab.Down = (step.Method, Up(parameters, "mouseReleased"));
        else if (step.Method == "Input.dispatchKeyEvent" && step.Params.Contains("KeyDown", StringComparison.OrdinalIgnoreCase)) Tab.Down = (step.Method, Up(parameters, "keyUp"));
        await base.SendAsync(step, parameters, values, cancellationToken).ConfigureAwait(false);
        if (step.Params.Contains("mouseReleased", StringComparison.Ordinal) || step.Params.Contains("keyUp", StringComparison.Ordinal)) Tab.Down = null;

        static byte[] Up(ReadOnlyMemory<byte> down, string type)
        {
            var o = (JsonObject)JsonNode.Parse(down.Span)!;
            o["type"] = type;
            o.Remove("text");
            return Encoding.UTF8.GetBytes(o.ToJsonString());
        }
    }
}
