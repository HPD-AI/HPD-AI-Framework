using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Why collecting ended.</summary>
internal static class Ends
{
    public const string NothingMore = "nothing_more", Limit = "limit", Time = "time", Refused = "refused";
}

/// <summary>The rows that were collected of a list, in the order in which they were found. They are kept with the tab, so that the next call can go on with them.</summary>
internal sealed class Collection
{
    private sealed class Kept(IReadOnlyList<string> cells, string? address)
    {
        public string? Ref;
        public IReadOnlyList<string> Cells = cells;
        public string? Address = address;
    }

    private readonly List<Kept> _rows = [];
    private readonly Dictionary<string, List<int>> _places = new(StringComparer.Ordinal);       // of rows that say the same
    private IReadOnlyList<(string Ref, string Key, int Row, int At)> _last = [];                       // what is there now

    public int Count => _rows.Count;
    public IReadOnlyList<string>? Columns { get; private set; }

    /// <summary>How many the page said there are, when it last said so.</summary>
    public int? Total { get; private set; }

    /// <summary>What the step named, and the list with the refs it has had: each of them means this collection.</summary>
    public required On Asked { get; init; }
    public HashSet<string> Refs { get; } = new(StringComparer.Ordinal);
    public On On { get; private set; } = new();

    /// <summary>The list as it was last read.</summary>
    public PageRows Read { get; private set; } = null!;

    /// <summary>What brings the next ones, as the step named it and as it was found.</summary>
    public On? More { get; set; }
    public PageFind? Thing { get; set; }

    /// <summary>Which of several with its name it is.</summary>
    public int? Nth { get; set; }

    public string? Ended { get; set; }

    /// <summary>Which document the tab was left at, and its address.</summary>
    public int Document { get; set; }
    public string? Address { get; set; }

    /// <summary>Whether the last reading had a row in it that the one before had too.</summary>
    public bool Joins(PageRows read)
    {
        var rows = read.Rows.All;
        if (_last.Count == 0 || rows.Count == 0 || rows.Select(Key).Intersect(_last.Select(static l => l.Key)).Any()) return true;
        var before = _last.ToDictionary(static l => l.Ref, StringComparer.Ordinal);
        return Enumerable.Range(0, rows.Count).Any(i => before.TryGetValue(rows[i].On!.Ref!, out var was) && Stands(was, rows[i], read.Places[i]));
    }

    /// <summary>"2 minutes ago" became "3 minutes ago": the element stands where it stood, and says nearly the same.</summary>
    private bool Stands((string Ref, string Key, int Row, int At) was, Row now, int at) => Math.Abs(was.At - at) <= 2 && Same(_rows[was.Row], now);

    private static string Key(Row row) => $"{string.Join('\u001f', row.Cells)}\u001e{row.Address}";

    /// <summary>
    /// Keeps what is new. One that comes twice is dropped when all of it is the same; two that look the same on one page are two.
    /// </summary>
    /// <param name="adds">What is done to the list adds to it. Otherwise a row that changed is another one: most pages put the next ones into the same places.</param>
    /// <returns>How many were new.</returns>
    public int Add(PageRows read, bool adds, On? on = null)
    {
        // "2 minutes ago" became "3 minutes ago": the element stands where it stood, and is the row that was there. In one that is used again for another row either it has moved, or what it said stands elsewhere now.
        var still = (adds || read.Rows.All.Count > _last.Count && _last.All(l => read.Rows.All.Any(r => r.On!.Ref == l.Ref))) && !Moved(read.Rows.All);
        (Read, Columns, Total) = (read, read.Rows.Columns ?? Columns, read.Total ?? Total);
        On = (on ?? On) with { Ref = read.List };
        Refs.Add(read.List);

        var (rows, before) = (read.Rows.All, _last.ToDictionary(static l => l.Ref, StringComparer.Ordinal));
        var (now, seen, added) = (new List<(string, string, int, int)>(rows.Count), new Dictionary<string, int>(StringComparer.Ordinal), 0);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var (name, key) = (row.On!.Ref!, Key(row));
            var nth = seen[key] = seen.GetValueOrDefault(key) + 1;
            var same = _places.TryGetValue(key, out var places) ? places : _places[key] = [];
            int place;
            if (nth <= same.Count) place = same[nth - 1];
            else if (still && before.TryGetValue(name, out var was) && was.Key != key && Stands(was, row, read.Places[i]))
            {
                place = was.Row;
                if (_places.TryGetValue(was.Key, out var old)) old.Remove(place);
                same.Add(place);
                (_rows[place].Cells, _rows[place].Address) = (row.Cells, row.Address);
            }
            else
            {
                place = _rows.Count;
                same.Add(place);
                _rows.Add(new(row.Cells, row.Address));
                added++;
            }
            _rows[place].Ref = name;
            now.Add((name, key, place, read.Places[i]));
        }
        // A page can use an element again for another row, and then its ref is no longer that of the first.
        foreach (var l in _last) _rows[l.Row].Ref = null;
        foreach (var (name, _, place, _) in now) _rows[place].Ref = name;
        _last = now;
        return added;
    }

    /// <summary>Whether something that a row said is now said by another element, and no longer by its own.</summary>
    private bool Moved(IReadOnlyList<Row> rows)
    {
        var now = rows.Select(static r => (r.On!.Ref!, Key(r))).ToHashSet();
        var said = now.Select(static n => n.Item2).ToHashSet(StringComparer.Ordinal);
        return _last.Any(l => said.Contains(l.Key) && !now.Contains((l.Ref, l.Key)));
    }

    private static bool Same(Kept was, Row now)
    {
        if (was.Address != now.Address) return false;
        static HashSet<string> Words(IReadOnlyList<string> cells) => [.. cells.SelectMany(static c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
        var (a, b) = (Words(was.Cells), Words(now.Cells));
        return a.Intersect(b).Count() * 2 > Math.Max(a.Count, b.Count);
    }

    /// <summary>Its page is gone, and with it the refs.</summary>
    public void Left() { foreach (var l in _last) _rows[l.Row].Ref = null; _last = []; }

    public IReadOnlyList<Row> From(int from, int to, bool links) => [.. _rows.Skip(from).Take(to - from).Select(r => new Row(r.Ref is null ? null : new() { Ref = r.Ref }, r.Cells, links ? r.Address : null))];
}

/// <summary>
/// Gets the rows of a list that has to be scrolled or paged through, for <c>collect</c>. What it has is given whatever goes wrong; it throws only when it has nothing.
/// </summary>
/// <param name="press">Presses with all the checks of a click. Whether it has to be what the agent was shown.</param>
/// <param name="alert">Answers an alert and tells it. Whether there was one.</param>
internal sealed class Collector(BrowserConversation conversation, PageActor actor, List<Note> notes, ActOptions options, Func<PageFind, bool, Task<StepAnswer>> press, Func<Task<bool>> alert)
{
    /// <summary>So many characters are shown, and programs get all.</summary>
    public const int MostShown = 8000;

    /// <summary>How long the end is waited at for more.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <summary>On the way rows are not waited for long: there is more to scroll. What a button brings comes in pieces at times, and what is about to come back is looked for a little.</summary>
    private static readonly TimeSpan OnTheWay = TimeSpan.FromMilliseconds(400), InPieces = TimeSpan.FromMilliseconds(1500), Back = TimeSpan.FromMilliseconds(500);

    /// <summary>A turn of the wheel can take this long on a machine with much to do. Once it did, the next one waits for it.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromMilliseconds(1500);

    private const int Look = 80;

    /// <summary>A page or a person ended it, and what there is counts.</summary>
    private sealed class Enough(string ended, BrowserError error) : Exception
    {
        public string Ended => ended;
        public BrowserError Error => error;
    }

    private readonly long _began = System.Environment.TickCount64;
    private BrowserTab Tab => actor.Tab;
    private Collection _all = null!;
    private int _target;
    private BrowserError? _missing;             // why the list could not be read last

    private TimeSpan Taken => TimeSpan.FromMilliseconds(System.Environment.TickCount64 - _began) - (actor.Hold?.Waited ?? TimeSpan.Zero);

    public async Task<StepAnswer> RunAsync(CollectStep step, CancellationToken cancellationToken)
    {
        var from = step.From ?? 0;
        _target = from + step.Limit;
        if (step.From is null) await BeginAsync(step, cancellationToken).ConfigureAwait(false);
        else await GoOnAsync(step, from, cancellationToken).ConfigureAwait(false);

        // What is kept and was not shown comes first, and when that fills the answer, the page is left alone.
        var kept = step.From is not null && (_all.Ended == Ends.NothingMore || _all.Count >= _target || Fitting(_all.From(from, _all.Count, step.Links)) < _all.Count - from);
        BrowserError? error = null;
        if (!kept)
        {
            try { _all.Ended = _all.More is null ? await ScrollAsync(cancellationToken).ConfigureAwait(false) : await PageAsync(cancellationToken).ConfigureAwait(false); }
            catch (Enough e) { (_all.Ended, error) = (e.Ended, e.Error); }
            catch (BrowserException e) { (_all.Ended, error) = (Ends.Refused, e.Error); }
            if (Tab.Closed) error ??= new(Refusal.TabNotYours.Token(), "The tab was closed.");
        }

        return await AnswerAsync(step, from, kept, error, cancellationToken).ConfigureAwait(false);
    }

    private async Task BeginAsync(CollectStep step, CancellationToken cancellationToken)
    {
        Tab.Collected = null;
        PageFind on;
        PageRows read;
        try
        {
            on = await actor.ResolveAsync(step.On, null, cancellationToken).ConfigureAwait(false);
            read = await actor.FollowAsync(on.Place, on.Ref, "", cancellationToken).ConfigureAwait(false);
        }
        catch (BrowserException e) when (e.Refusal is Refusal.AmbiguousTarget)
        {
            // Any item means its list. They come in the order of the page, so when the first and the last are in the same one, all are.
            var (found, total, _) = await actor.FindAsync(step.On, null, 2000, false, cancellationToken).ConfigureAwait(false);
            if (found.Count < 2 || found.Count < total || found[0].Place != found[^1].Place) throw;
            on = found[0];
            read = await actor.FollowAsync(on.Place, on.Ref, "", cancellationToken).ConfigureAwait(false);
            if ((await actor.FollowAsync(on.Place, found[^1].Ref, "", cancellationToken).ConfigureAwait(false)).List != read.List) throw;
        }
        _all = new() { Asked = step.On, More = step.More };
        _all.Add(read, false, (await KnownAsync(on with { Ref = read.List }, cancellationToken).ConfigureAwait(false))?.On ?? new() { Ref = read.List });
        _all.Document = Tab.Moves.Documents;
        Tab.Collected = _all;
    }

    private async Task GoOnAsync(CollectStep step, int from, CancellationToken cancellationToken)
    {
        if (Tab.Collected is not { } all) throw new BrowserException(Refusal.StaleElement, $"Nothing of a list is kept in {Tab.Name}.") { Hint = "Collect it without from." };
        await actor.WhereAsync(cancellationToken).ConfigureAwait(false);
        if (Tab.Moves.Documents != all.Document || Tab.Seen?.Address != all.Address)
        {
            Tab.Collected = null;
            throw new BrowserException(Refusal.StaleElement, $"{Tab.Name} has gone elsewhere since the list was collected.") { Hint = "Go back to the list and collect it without from." };
        }
        if (step.On != all.Asked && !(step.On.Ref is { } name && all.Refs.Contains(name)))
        {
            // It may be named by another thing in it.
            var on = await actor.WhichAsync(step.On, cancellationToken).ConfigureAwait(false);
            if ((await actor.FollowAsync(on.Place, on.Ref, "", cancellationToken).ConfigureAwait(false)).List is var list && !all.Refs.Contains(list))
                throw new BrowserException(Refusal.InvalidStep, $"from is of another list than {on.Ref} is in.") { Hint = $"Give \"on\": {{\"ref\": \"{all.On.Ref}\"}}, or leave out from." };
        }
        if (from > all.Count) throw new BrowserException(Refusal.InvalidStep, $"There are {all.Count} rows so far, and from counts from 0.") { Hint = "Give back the next of the last answer." };
        _all = all;
        if (step.More is not null && step.More != all.More) (all.More, all.Thing, all.Nth) = (step.More, null, null);
    }

    // ------------------------------------------------------------------ while it goes on

    /// <summary>Whether there is a reason to stop before anything else is done. A dialog, a person, the time and a tab that went are told as what ended it.</summary>
    private async Task<bool> LastsAsync(CancellationToken cancellationToken)
    {
        // An alert has one answer. A page can show one after the other.
        for (var i = 0; i < 10 && Tab.Dialog.IsCompletedSuccessfully; i++)
            if (!await alert().ConfigureAwait(false)) throw Tab.Dialog.Result.Refused(Tab.Name);
        await Tab.UseAsync(cancellationToken).ConfigureAwait(false);
        var asked = false;
        if (actor.Hold is { } hold)
        {
            asked = hold.Undecided;
            await hold.SettledAsync(cancellationToken).ConfigureAwait(false);
            // What the person said is told by who asked them.
            if (hold.Asked.Any(static a => a.End is not (SendingEnd.Sent or SendingEnd.Open))) throw new BrowserException(Refusal.PolicyDenied, "What the page wanted to send was not sent.");
        }
        if (options.PersonWaits()) throw new Enough(Ends.Refused, new(Refusal.UserMessage.Token(), "A person has written something. Read it before you go on."));
        if (Taken > options.Collects) throw new Enough(Ends.Time, new(Refusal.WaitTimeout.Token(), $"After {options.Collects.TotalSeconds:0} seconds it was not at the end.", "Go on with next as from."));
        return asked;
    }

    /// <summary>Whether all that was asked for is there, or all that the page says there is; null when neither.</summary>
    private string? Done => _all.Total is { } total && _all.Count >= total && _all.Count <= _target ? Ends.NothingMore : _all.Count >= _target ? Ends.Limit : null;

    /// <summary>Reads the list as it is now. Null when it is not there, as while another page is on its way.</summary>
    private async Task<PageRows?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var read = await actor.FollowAsync(_all.Read.Place, _all.Read.List, _all.Read.Like!, cancellationToken).ConfigureAwait(false);
            _missing = null;
            return read;
        }
        catch (BrowserException e) when (e.Refusal is Refusal.StaleElement or Refusal.NotFound && !Tab.Closed) { _missing = e.Error; return null; }
        // Who waits for rows answers it, and looks again.
        catch (BrowserException e) when (Alerted(e)) { return null; }
    }

    private bool Alerted(BrowserException e) => e.Refusal is Refusal.DialogOpen && Tab.Dialog is { IsCompletedSuccessfully: true, Result.Type: "alert" };

    private int Keep(PageRows read)
    {
        if (Tab.Moves.Documents != _all.Document) { _all.Left(); _all.Document = Tab.Moves.Documents; }
        return _all.Add(read, _all.More is null);
    }

    // ------------------------------------------------------------------ scrolling

    private async Task<string> ScrollAsync(CancellationToken cancellationToken)
    {
        if (_all.Read.Next is { } next) notes.Add(new(NoteKinds.Warning, $"{next} seems to bring more rows. Scrolling does not press it: give it as more."));
        // dry: the last turn of the wheel brought nothing. share: how much of what is seen it goes on by, once it went past rows that were never drawn. 0 is as far as is right.
        for (var (dry, share, loose) = (false, 0.0, false); ;)
        {
            await LastsAsync(cancellationToken).ConfigureAwait(false);
            if (Done is { } done) return done;
            try
            {
                var at = await WhereAsync(cancellationToken).ConfigureAwait(false);
                // The last row that is there comes to the top, so that the next ones are drawn under it and none is passed by.
                // When the end is in sight and nothing comes, the page's own end is what it may be waiting for.
                var down = share > 0 ? at.High * share : dry && at.Passed ? at.Rest + at.High : at.Above && !dry ? at.Row : at.Row > at.High / 5 ? at.Row - 1 : at.High * 0.8;
                var last = down >= at.Rest;
                var sent = Tab.Traffic.Sequence;
                // A tab that the page opened stands in front of it.
                if (at.Behind) await actor.ShowTabAsync(cancellationToken).ConfigureAwait(false);
                await actor.WheelAsync(at.Place, at.X, at.Y, down, cancellationToken).ConfigureAwait(false);
                var came = await NewAsync(last ? Patience : share > 0 ? Late : OnTheWay, sent, last ? at : null, true, !loose, cancellationToken).ConfigureAwait(false);
                if (came is null)
                {
                    // None of the rows from before is there, so there may be some between. It goes back to where it was, and on in smaller steps.
                    share = share == 0 ? 0.5 : share / 2;
                    if (!await BackAsync(at.Top, cancellationToken).ConfigureAwait(false) || share < 0.1)
                    {
                        loose = true;
                        notes.Add(new(NoteKinds.Warning, "The list jumps when it is scrolled, so some rows between these may be missing."));
                    }
                    continue;
                }
                if (came == 0 && _missing is not null) throw new BrowserException(Refusal.NotFound, "The page does not show the list any more.") { Hint = "Look at what it shows now." };
                if (came == 0 && last) return Ends.NothingMore;
                dry = came == 0;
            }
            // An alert can come while the wheel turns. It is answered above, and then this goes on where it was.
            catch (BrowserException e) when (Alerted(e)) { }
        }
    }

    /// <summary>Goes back to where the rows were that are known, and waits until they are there. A turn of the wheel that comes late can move it once more.</summary>
    private async Task<bool> BackAsync(double top, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 4; i++)
        {
            await actor.RewindAsync(_all.Read.Place, _all.Read.List, Edges(_all.Read), top, cancellationToken).ConfigureAwait(false);
            for (var (until, since) = (System.Environment.TickCount64 + 2 * (long)Late.TotalMilliseconds, 0L); System.Environment.TickCount64 < until; await Task.Delay(Look, cancellationToken).ConfigureAwait(false))
            {
                await LastsAsync(cancellationToken).ConfigureAwait(false);
                if (await ReadAsync(cancellationToken).ConfigureAwait(false) is not { Rows.All.Count: > 0 } read) continue;
                if (!_all.Joins(read))
                {
                    // It was there, and something moved it on.
                    if (since != 0) break;
                    continue;
                }
                if (since == 0) since = System.Environment.TickCount64;
                if (System.Environment.TickCount64 - since < Late.TotalMilliseconds / 2) continue;
                Keep(read);
                return true;
            }
        }
        return false;
    }

    private async Task<PageReach> WhereAsync(CancellationToken cancellationToken)
    {
        for (var i = 1; ; i++)
            try { return await actor.ReachAsync(_all.Read.Place, _all.Read.List, Edges(_all.Read), cancellationToken).ConfigureAwait(false); }
            // The page has drawn it anew since it was read.
            catch (BrowserException e) when (i < 3 && e.Refusal is Refusal.StaleElement) { if (await ReadAsync(cancellationToken).ConfigureAwait(false) is { } read) Keep(read); else throw; }
    }

    private static IEnumerable<string> Edges(PageRows read) => read.Rows.All.Take(1).Concat(read.Rows.All.TakeLast(5)).Select(static r => r.On!.Ref!).Distinct();

    /// <summary>Waits for rows that were not there before. How many came; null when there are some and none that joins them to what was there.</summary>
    /// <param name="sent">What the page asks its server for after this may still bring some.</param>
    /// <param name="end">When it is at the end: there the wheel is turned again, as some pages look only when it moves.</param>
    private async Task<int?> NewAsync(TimeSpan patience, long sent, PageReach? end, bool wheel, bool join, CancellationToken cancellationToken)
    {
        var (began, turns, document) = (System.Environment.TickCount64, 0, _all.Document);
        for (; ; await Task.Delay(Look, cancellationToken).ConfigureAwait(false))
        {
            // The person's time is not the page's.
            if (await LastsAsync(cancellationToken).ConfigureAwait(false)) began = System.Environment.TickCount64;
            var read = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (read is not null)
            {
                if (wheel && join && !_all.Joins(read)) return null;
                // Between two drawings it can be empty. What was there last stays what the next ones have to join.
                if (wheel && read.Rows.All.Count == 0 && System.Environment.TickCount64 - began <= patience.TotalMilliseconds) continue;
                if (Keep(read) is > 0 and var came) return wheel ? came : came + await RestAsync(sent, cancellationToken).ConfigureAwait(false);
                if (Done == Ends.NothingMore) return 0;
            }
            var (waited, open) = (TimeSpan.FromMilliseconds(System.Environment.TickCount64 - began), Tab.Traffic.OpenSince(sent) > 0);
            // Another page that has come, all of it, and shows what was there before.
            if (Tab.Moves.Documents != document && Tab.Moves.Loaded && read is { Rows.All.Count: > 0 } && !open && waited > Back) return 0;
            if (waited > patience && (!open || waited > (end is null && wheel ? InPieces : BrowserTiming.Load))) return 0;
            if (end is not null && waited.TotalMilliseconds > 900 * (turns + 1) && turns < 2)
            {
                turns++;
                // Not further down in a box that is at its end: that would turn the page around it.
                if (end.Top + end.Rest > 0) await actor.WheelAsync(end.Place, end.X, end.Y, -40, cancellationToken).ConfigureAwait(false);
                await actor.WheelAsync(end.Place, end.X, end.Y, 40, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>What a press brought can come in pieces. Returns when a reading has nothing new, with how many came.</summary>
    private async Task<int> RestAsync(long sent, CancellationToken cancellationToken)
    {
        var (came, began) = (0, System.Environment.TickCount64);
        for (var quiet = false; System.Environment.TickCount64 - began < InPieces.TotalMilliseconds;)
        {
            await Task.Delay(Look, cancellationToken).ConfigureAwait(false);
            await LastsAsync(cancellationToken).ConfigureAwait(false);
            var some = await ReadAsync(cancellationToken).ConfigureAwait(false) is { } read ? Keep(read) : 0;
            came += some;
            if (some == 0 && (quiet || Tab.Traffic.OpenSince(sent) == 0)) return came;
            quiet = some == 0;
        }
        return came;
    }

    // ------------------------------------------------------------------ paging

    private async Task<string> PageAsync(CancellationToken cancellationToken)
    {
        for (; ; )
        {
            await LastsAsync(cancellationToken).ConfigureAwait(false);
            if (Done is { } done && done != Ends.Limit) return done;
            var (thing, strict) = (_all.Thing, false);
            if (thing is null)
            {
                thing = _all.Thing = await FirstAsync(cancellationToken).ConfigureAwait(false);
                strict = _all.More!.Ref is not null;
                if (_all.Read.Off == thing.Ref || await OffAsync(thing, cancellationToken).ConfigureAwait(false)) thing = null;
            }
            else thing = await NextAsync(thing, cancellationToken).ConfigureAwait(false);

            // Many are gone or switched off while the page is busy with the press before.
            for (var until = System.Environment.TickCount64 + Back.TotalMilliseconds; thing is null && System.Environment.TickCount64 < until;)
            {
                await Task.Delay(Look, cancellationToken).ConfigureAwait(false);
                await LastsAsync(cancellationToken).ConfigureAwait(false);
                if (await ReadAsync(cancellationToken).ConfigureAwait(false) is { } read) Keep(read);
                thing = await NextAsync(_all.Thing!, cancellationToken).ConfigureAwait(false);
            }
            if (_all.Count > _target) return Ends.Limit;
            if (thing is null) return Ends.NothingMore;
            if (_all.Count == _target) return Ends.Limit;
            _all.Thing = thing;

            var (sent, tab) = (Tab.Traffic.Sequence, Tab);
            StepAnswer pressed;
            try { pressed = await press(thing, strict).ConfigureAwait(false); }
            catch (BrowserException e) when (e.Refusal is Refusal.ElementDisabled) { return Ends.NothingMore; }
            var opened = conversation.Current != tab && !tab.Closed ? conversation.Current : null;
            if (opened is not null) conversation.Current = tab;
            var came = await NewAsync(Patience, sent, null, false, false, cancellationToken).ConfigureAwait(false);
            if (opened is not null)
            {
                // An advert that came with the press is no reason to leave the list. Without new rows here they may be there.
                if (came == 0) { conversation.Current = opened; throw new BrowserException(Refusal.NoChange, $"{Said(thing)} opened {opened.Name} and brought no rows here.") { Hint = $"If the list goes on there, collect it in {opened.Name}." }; }
                var at = notes.FindLastIndex(static n => n.Kind == NoteKinds.TabOpened);
                if (at >= 0) notes[at] = notes[at] with { Text = $"The page opened {opened.Name} beside it." };
            }
            if (came > 0) continue;
            if (_missing is not null) throw actor.NotOpened is not null ? new BrowserException(Refusal.NavigationFailed, "The next page did not open.")
                : new BrowserException(Refusal.NotFound, $"After {Said(thing)} was pressed the page shows no list like the one before.") { Hint = "Look at what it shows now: it may say that there are no more." };
            if (Done == Ends.NothingMore) return Ends.NothingMore;
            notes.Add(new(NoteKinds.Warning, $"{Said(thing)} {(pressed.Effect == Effects.SuspectedNoop ? "did nothing when it was pressed" : "brought no rows that were not there before")}, so this was taken for the end."));
            return Ends.NothingMore;
        }
    }

    private static string Said(PageFind thing) => $"{thing.Role ?? "the thing"}{(thing.Name is { } name ? $" \"{name}\"" : "")} ({thing.Ref})";

    /// <summary>What the step means by more.</summary>
    private async Task<PageFind> FirstAsync(CancellationToken cancellationToken)
    {
        var more = _all.More!;
        PageFind thing;
        try { thing = await actor.ResolveAsync(more, "press", cancellationToken).ConfigureAwait(false); }
        // One above the list and one under it: the one that the list itself counts as its own.
        catch (BrowserException e) when (e.Refusal is Refusal.AmbiguousTarget && _all.Read.Next is { } own && e.Things?.Any(t => t.Ref == own) == true) { thing = await actor.WhichAsync(new() { Ref = own }, cancellationToken).ConfigureAwait(false); }
        // By its ref alone it came without its name, and on another page the name is all there is.
        thing = await KnownAsync(thing, cancellationToken).ConfigureAwait(false) ?? thing;
        if (thing.Name is { } name)
        {
            var (found, _, _) = await actor.FindAsync(new() { Role = thing.Role, Name = name }, null, 20, false, cancellationToken).ConfigureAwait(false);
            _all.Nth = found.Select(static (f, i) => (f, i)).FirstOrDefault(f => f.f.Ref == thing.Ref) is { f: not null } at ? at.i : null;
        }
        return thing;
    }

    /// <summary>What brings more, as it is on the page now: the same thing, or what has its role and name. Null when it is gone or switched off.</summary>
    private async Task<PageFind?> NextAsync(PageFind was, CancellationToken cancellationToken)
    {
        // "2" brought this page, and is not what brings the next.
        var number = was.Name is { Length: > 0 } name && Bare(name).Length == 0;
        PageFind? thing = null;
        if (!number && Tab.Moves.Documents == _all.Document && await KnownAsync(was, cancellationToken).ConfigureAwait(false) is { } same && Like(same, was)) thing = same;
        if (thing is null && _all.Read.Next is { } own && await KnownAsync(was with { Ref = own, Place = _all.Read.Place }, cancellationToken).ConfigureAwait(false) is { } next && Like(next, was)) thing = next;
        if (thing is null && !number && (_all.More!.Ref is null || was.Name is { Length: > 0 }))
        {
            var on = _all.More!.Ref is null ? _all.More : new On { Role = was.Role, Name = was.Name };
            try { thing = await actor.WhichAsync(on, cancellationToken, "press").ConfigureAwait(false); }
            catch (BrowserException e) when (e.Refusal is Refusal.StaleElement or Refusal.NotFound) { }
            catch (BrowserException e) when (e.Refusal is Refusal.AmbiguousTarget && _all.Nth is not null) { thing = await actor.WhichAsync(on with { Nth = _all.Nth }, cancellationToken).ConfigureAwait(false); }
        }
        return thing is null || thing.Ref == _all.Read.Off || await OffAsync(thing, cancellationToken).ConfigureAwait(false) ? null : thing;
    }

    /// <summary>It with its role and name as they are now; null when it is not there.</summary>
    private async Task<PageFind?> KnownAsync(PageFind thing, CancellationToken cancellationToken)
    {
        try { return (await actor.HeldAsync(thing, null, cancellationToken).ConfigureAwait(false))?.What is { } now ? thing with { Role = now.Role, Name = now.Name } : null; }
        catch (BrowserException e) when (e.Refusal is Refusal.StaleElement or Refusal.NotFound) { return null; }
    }

    /// <summary>The same words but for their numbers: "Show more (40)" is "Show more (20)" after a press.</summary>
    private static bool Like(PageFind a, PageFind b) => a.Role == b.Role && Bare(a.Name ?? "") == Bare(b.Name ?? "");
    private static string Bare(string name) => string.Concat(name.Where(static c => !char.IsDigit(c) && !char.IsWhiteSpace(c) && c is not ('.' or ',')));

    private async Task<bool> OffAsync(PageFind thing, CancellationToken cancellationToken)
    {
        try { return (await actor.HeldAsync(thing, null, cancellationToken).ConfigureAwait(false))?.What.Is("disabled") != false; }
        catch (BrowserException e) when (e.Refusal is Refusal.StaleElement) { return true; }
    }

    // ------------------------------------------------------------------ the answer

    private async Task<StepAnswer> AnswerAsync(CollectStep step, int from, bool kept, BrowserError? error, CancellationToken cancellationToken)
    {
        if (Tab.Closed || Tab.Moves.Documents != _all.Document) _all.Left();
        if (Tab.Closed) Tab.Collected = null;
        else if (!kept)
        {
            // Where it was left: what is kept is given only as long as the tab is there.
            if (error is null || !Tab.Dialog.IsCompletedSuccessfully && error.Code != Refusal.DeliveryUncertain.Token())
                try { await actor.WhereAsync(cancellationToken).ConfigureAwait(false); }
                catch (BrowserException) { /* it is where it was last */ }
            (_all.Document, _all.Address) = (Tab.Moves.Documents, Tab.Seen?.Address);
        }

        var to = Math.Min(_all.Count, Math.Max(_target, from));
        var all = _all.From(from, to, step.Links);
        var shown = all.Take(Fitting(all)).ToList();
        if (shown.Count == 1 && Size(shown[0]) > MostShown)
        {
            // One row that is longer than an answer: the beginning of each of its cells.
            var each = MostShown / shown[0].Cells.Count;
            shown[0] = shown[0] with { Cells = [.. shown[0].Cells.Select(c => c.Length > each ? c[..each] + "…" : c)] };
            notes.Add(new(NoteKinds.Warning, $"Row {from} is longer than can be shown, and is cut."));
        }

        // What is only handed out of what was kept has not failed again.
        var end = from + shown.Count;
        var over = _all.Ended == Ends.NothingMore && end >= _all.Count;
        var ended = _all.Ended == Ends.NothingMore && to == _all.Count ? Ends.NothingMore : kept ? Ends.Limit : _all.Ended;
        return new()
        {
            On = _all.On,
            Effect = error is null ? Effects.Confirmed : Effects.Partial,
            Got = JsonSerializer.SerializeToElement(new Rows(_all.Columns, shown, to, ended), BrowserJson.Default.Rows),
            Collected = new(_all.Columns, all, to, ended),
            Told = shown,
            Total = _all.Total >= to ? _all.Total : null,
            Next = over || Tab.Closed ? null : end,
            Error = error,
        };
    }

    /// <summary>About as long as it is in the answer.</summary>
    private static int Size(Row row) => 24 + row.Cells.Sum(static c => c.Length + 3) + (row.Address is { } address ? address.Length + 13 : 0);

    /// <summary>How many of these there is room for, and one in any case.</summary>
    private static int Fitting(IReadOnlyList<Row> rows)
    {
        var (n, size) = (0, 0);
        foreach (var row in rows)
        {
            size += Size(row);
            if (size > MostShown && n > 0) break;
            n++;
        }
        return n;
    }
}
