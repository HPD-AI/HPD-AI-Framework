using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>A page as an agent is shown it.</summary>
/// <param name="Status">What the server answered with, or 0 when there was no server. A page can look empty and be a refusal.</param>
/// <param name="Lines">Roles, names, states and refs; text with links in it is one line. What was left out is counted where it was.</param>
/// <param name="Cut">It was too long to be shown whole.</param>
/// <param name="Characters">How long it is when nothing is left out.</param>
/// <param name="Behind">A dialog of the page is open, and only that is shown.</param>
/// <param name="Drawn">How much of what is in sight is a drawing that has no text, in percent.</param>
internal sealed record PageView(string Url, string Title, int Status, bool Loading, IReadOnlyList<string> Lines, bool Cut, int Characters, bool Behind, int Drawn,
    double Screen, double Screens)
{
    /// <summary>The line to go on from, when it was asked for from a line on and is longer.</summary>
    public int? Next { get; init; }

    /// <summary>How many lines it has when nothing is left out.</summary>
    public int Total { get; init; }

    /// <summary>What could not be read, and why.</summary>
    public IReadOnlyList<string> Unread { get; init; } = [];

    public string Text => string.Join('\n', Lines);
}

/// <summary>Where a script runs: a document of a tab.</summary>
/// <param name="Session">CDP: where the commands of the frame around it go. A frame without a process of its own is reached there too.</param>
/// <param name="Sight">Whether the frame is in sight. What is in one that is not is not either.</param>
/// <param name="Within">The ref of the frame's element in the page around it.</param>
/// <param name="Order">Its place in the page, and that of the frames around it.</param>
internal sealed record PagePlace(string Frame, string? Session = null, bool Sight = true, int Depth = 0, string? Within = null, IReadOnlyList<int>? Order = null)
{
    /// <summary>The document around the frame; null for the tab's own.</summary>
    public PagePlace? Parent { get; init; }
}

/// <summary>Rows, and what the page says of more of them.</summary>
/// <param name="Total">How many the page claims to have.</param>
/// <param name="More">What brings more: <c>scroll</c>, or <c>next</c> with the ref of it. Null is not known, and not that there are none.</param>
/// <param name="Missing">Columns that were asked for and are not there.</param>
internal sealed record PageRows(Rows Rows, int? Total, string? More, string? Next, IReadOnlyList<string> Missing)
{
    /// <summary>The ref of the list, and where it is.</summary>
    public required string List { get; init; }
    public required PagePlace Place { get; init; }

    /// <summary>The ref of what would bring more and is switched off: the page says that this is the end.</summary>
    public string? Off { get; init; }

    /// <summary>What the list is made of and where it stands, in the page's own words, to find it again in another document. Only when it was asked for.</summary>
    public string? Like { get; init; }

    /// <summary>How far below the top of the list each row begins, in pixels. Only for who follows it.</summary>
    public IReadOnlyList<int> Places { get; init; } = [];
}

/// <summary>Something that was found on a page.</summary>
/// <param name="Near">Words that it shares a place with and that tell it from others like it.</param>
internal sealed record PageFind(string Ref, string? Role, string? Name, string? Text, string? Near, string? Under, double Screen, string? Address, bool Exact, PagePlace Place, IReadOnlyList<int> Order)
{
    public On On => new() { Ref = Ref, Role = Role, Name = Name };

    /// <summary>For when it is one of several: what is around it says which. It can be given back as it is.</summary>
    public On OneOfSeveral => On with { In = Near is null ? null : new() { Text = Near } };
}

/// <summary>Reads what a tab shows, its frames in the places where they are, with the scripts of this folder.</summary>
internal partial class PageReader(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
{
    private static readonly string Install = Scripts();

    // The scripts stay in their world for as long as the document lives, so they are sent once for each.
    private const string Call = "a => { const h = globalThis.hpd; if (!h) return null; const [name, x] = JSON.parse(a), r = h[name](x); return r?.then ? r.then(v => JSON.stringify(v)) : JSON.stringify(r); }";
    private const string Frame = "a => globalThis.hpd.byRef(JSON.parse(a))";

    /// <summary>A page that is replaced while it is read is read again: no two halves of two pages.</summary>
    private const int Tries = 3;

    /// <summary>How many things it is told that it could have been.</summary>
    private const int Candidates = 5;

    private static string Scripts()
    {
        static string Script(string name)
        {
            using var resource = typeof(PageReader).Assembly.GetManifestResourceStream($"HPD.Agent.ToolHarness.Browser.{name}.js")!;
            return string.Join('\n', new StreamReader(resource, Encoding.UTF8).ReadToEnd().Split('\n').SkipWhile(static l => l.StartsWith("//", StringComparison.Ordinal))).TrimEnd();
        }

        return $"a => {{ if (!globalThis.hpd) {{ const h = ({Script("page")})({PageTables.Json}), k = h.kit; globalThis.hpd = Object.assign(h, ({Script("find")})(k), ({Script("act")})(k), ({Script("move")})(k), ({Script("picture")})(k), ({Parts})(k, ({Script("rows")})(k), ({Script("article")})(k), ({Script("collect")})(k))); }} return ({Call})(a); }}";
    }

    /// <summary>What a part of a page is asked for, each with where the page is.</summary>
    private const string Parts =
        """
        (k, rows, article, list) => ({
          reach: list.reach,
          rewind: list.rewind,
          table({ from, on, columns, start, limit, links, follow, like }) {
            k.begin(from); const old = k.byRef(on), e = old || like && list.again(like.place), got = e && rows(e, { columns: columns ?? undefined, from: start, limit, links, follow, made: old ? undefined : like?.made });
            const same = got && follow ? JSON.stringify({ place: list.place(k.byRef(got.list)), made: got.made }) : undefined; if (got) delete got.made;
            return { ...k.about(), frames: [], rows: got ?? null, gone: !e, like: same, next: k.next() };
          },
          article({ from, on, start }) {
            k.begin(from); const e = on ? k.byRef(on) : null;
            if (on && !e) return { ...k.about(), frames: [], gone: true, next: k.next() };
            const said = article(e, { from: start });
            // A page that is hardly more than a frame: a mail, a manual.
            const frames = on || said.total > 500 ? [] : [...document.querySelectorAll('iframe, frame')].filter(f => !k.hidden(f)).map(f => ({ ref: k.refOf(f), sight: true }));
            return { ...k.about(), frames, text: said.text, total: said.total, more: said.next, next: k.next() };
          },
        })
        """;

    protected PagePlace Whole => new(Tab.Id);

    internal BrowserConversation Conversation => conversation;

    /// <summary>Where the tab was when it was last read.</summary>
    public PageState? State { get; private set; }

    /// <summary>The browser shows a page of its own, as this one did not open: why, as far as it says.</summary>
    public string? NotOpened { get; private set; }

    /// <summary>Asks the page only where it is.</summary>
    public Task WhereAsync(CancellationToken cancellationToken = default) => AskAsync(Whole, "where", [], cancellationToken);

    // ------------------------------------------------------------------ the page as lines

    /// <summary>What is in sight in full, and the rest as far as there is room.</summary>
    /// <param name="max">How many characters it may have.</param>
    public async Task<PageView> ReadAsync(int max = PageTables.MaxCharacters, CancellationToken cancellationToken = default) => (await ReadWholeAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).View(max);

    /// <summary>All of the page, for who compares it with what it was.</summary>
    /// <param name="told">Things whose lines are marked, as the same answer has their words elsewhere.</param>
    public Task<PageReading> ReadWholeAsync(IReadOnlyCollection<string>? told = null, CancellationToken cancellationToken = default) => ReadWholeAsync(Whole, told, cancellationToken);

    private async Task<PageReading> ReadWholeAsync(PagePlace place, IReadOnlyCollection<string>? told, CancellationToken cancellationToken)
    {
        for (var i = 1; ; i++)
            try { return await ReadWholeOnceAsync(place, told, cancellationToken).ConfigureAwait(false); }
            catch (PageReplacedException) when (i < Tries) { }
    }

    private async Task<PageReading> ReadWholeOnceAsync(PagePlace place, IReadOnlyCollection<string>? told, CancellationToken cancellationToken)
    {
        var (page, values) = await AskAsync(place, "snapshot", told is { Count: > 0 } ? new() { ["told"] = new JsonArray([.. told.Select(static t => (JsonNode)t)]) } : [], cancellationToken).ConfigureAwait(false);
        var facts = page.TryGetProperty("facts", out var said) ? said : default;
        var lines = page.GetProperty("text").EnumerateArray().Select((text, i) =>
        {
            if (facts.ValueKind != JsonValueKind.Array) return PageLine.Of(text.GetString()!) with { At = i, Within = place.Within, Frames = place.Depth };
            int Fact(int which) => facts[i][which].GetInt32();
            return PageLine.Of(text.GetString()!, Fact(0)) with { At = i, Within = place.Within, Frames = place.Depth, Sight = Fact(1) == 1, Controls = Fact(2), Heading = Fact(3), Area = Fact(4) == 1, Owner = Fact(3) > 0 || Fact(4) > 0, Told = Fact(6) == 1, Far = Fact(5) };
        }).ToList();
        var keyboard = page.TryGetProperty("keyboard", out var has) ? has : default;
        var (where, held, unread) = (keyboard.ValueKind == JsonValueKind.Object ? Text(keyboard, "ref") : null, keyboard.ValueKind == JsonValueKind.Object ? Text(keyboard, "text") : null, new List<string>());
        // From the last one up, so that the places of the others stay right.
        foreach (var inner in Frames(place, page).Reverse())
        {
            var outer = lines[inner.Line];
            PageLine Ours(string text) => new(text, text, outer.Depth + 1) { At = 0, Within = inner.Place.Within, Frames = place.Depth + 1, Sight = outer.Sight, Far = outer.Far };
            if (place.Depth >= PageTables.FrameDepth) lines.Insert(inner.Line + 1, Ours("(frames in frames go on here)"));
            else
                try
                {
                    var view = await ReadWholeAsync(await EnterAsync(inner.Place, values, cancellationToken).ConfigureAwait(false), told, cancellationToken).ConfigureAwait(false);
                    lines.InsertRange(inner.Line + 1, view.Lines.Select(l => l with { Depth = l.Depth + outer.Depth + 1, Far = outer.Far }));
                    unread.AddRange(view.Unread);
                    if (where == inner.Place.Within) held = view.Keyboard ?? held;
                }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { lines.Insert(inner.Line + 1, Ours($"(could not be read: {e.Message})")); unread.Add($"{inner.Place.Within}: {e.Message}"); }
        }

        int Number(string name) => page.GetProperty(name).GetInt32();
        double height = Math.Max(1, Number("height"));
        return new(Text(page, "document") ?? "", Text(page, "url")!, Text(page, "title")!, Number("status"), Text(page, "state") == "loading", lines, held, page.TryGetProperty("behind", out _),
            page.TryGetProperty("drawn", out var drawn) ? drawn.GetInt32() : 0, Math.Round(Number("y") / height + 1, 1), Math.Round(Number("pageHeight") / height, 1), Number("lines"), unread);
    }

    /// <summary>The page or a part of it, in sight or not, from a line on.</summary>
    public async Task<PageView> TreeAsync(On? on, int start = 0, int? depth = null, bool interactive = false, int max = PageTables.MaxCharacters, CancellationToken cancellationToken = default)
    {
        JsonObject Asked(bool first) => new() { ["start"] = first ? start : 0, ["depth"] = depth, ["interactive"] = interactive };
        if (on is null) return await LinesAsync(Whole, max, "tree", p => Asked(p.Depth == 0), cancellationToken).ConfigureAwait(false);
        var thing = await WhichAsync(on, cancellationToken).ConfigureAwait(false);
        // Of a frame, what is in it is meant.
        if (await FrameOfAsync(thing, cancellationToken).ConfigureAwait(false) is { } inner)
            return await LinesAsync(inner, max, "tree", p => Asked(p.Depth == inner.Depth), cancellationToken).ConfigureAwait(false);
        return await LinesAsync(thing.Place, max, "tree", p =>
        {
            var asked = Asked(p.Depth == thing.Place.Depth);
            if (p.Depth == thing.Place.Depth) asked["on"] = thing.Ref;
            return asked;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PageView> LinesAsync(PagePlace place, int max, string script, Func<PagePlace, JsonObject> with, CancellationToken cancellationToken)
    {
        for (var i = 1; ; i++)
            try { return await LinesOnceAsync(place, max, script, with, cancellationToken).ConfigureAwait(false); }
            catch (PageReplacedException) when (i < Tries) { }
    }

    private async Task<PageView> LinesOnceAsync(PagePlace place, int max, string script, Func<PagePlace, JsonObject> with, CancellationToken cancellationToken)
    {
        var asked = with(place);
        asked["max"] = max;
        asked["within"] = place.Within;
        var (page, values) = await AskAsync(place, script, asked, cancellationToken).ConfigureAwait(false);
        if (Text(page, "error") is { } error)
            throw error == "hidden" ? new BrowserException(Refusal.ElementHidden, "It is in the page and not shown, so there is nothing to see of it.") : Gone((string?)asked["on"]);

        var lines = page.GetProperty("text").EnumerateArray().Select(static l => l.GetString()!).ToList();
        var left = max - lines.Sum(static l => l.Length + 1);
        List<string> unread = [];
        // From the last one up, so that the places of the others stay right.
        foreach (var inner in Frames(place, page).Reverse())
        {
            var said = (string?)null;
            var indent = new string(' ', lines[inner.Line].Length - lines[inner.Line].TrimStart().Length + 2);
            if (place.Depth >= PageTables.FrameDepth) said = "(frames in frames go on here)";
            else if (left < 200) said = $"(not shown: the page is long enough without it) [on {inner.Place.Within}]";
            else
                try
                {
                    var view = await LinesAsync(await EnterAsync(inner.Place, values, cancellationToken).ConfigureAwait(false), Math.Max(200, left / 2), script, with, cancellationToken).ConfigureAwait(false);
                    lines.InsertRange(inner.Line + 1, view.Lines.Select(l => indent + l));
                    if (view.Next is { } rest) lines.Insert(inner.Line + 1 + view.Lines.Count, $"{indent}… {view.Total - rest} more lines [on {inner.Place.Within} from {rest}]");
                    left -= view.Lines.Sum(l => l.Length + indent.Length + 1);
                    unread.AddRange(view.Unread);
                }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { said = $"(could not be read: {e.Message})"; unread.Add($"{inner.Place.Within}: {e.Message}"); }
            if (said is not null) lines.Insert(inner.Line + 1, indent + said);
        }

        int Number(string name) => page.GetProperty(name).GetInt32();
        bool Is(string name) => page.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        double height = Math.Max(1, Number("height"));
        return new(Text(page, "url")!, Text(page, "title")!, Number("status"), Text(page, "state") == "loading", lines, Is("cut"),
            Number("characters"), Is("behind"), page.TryGetProperty("drawn", out var drawn) ? drawn.GetInt32() : 0, Math.Round(Number("y") / height + 1, 1), Math.Round(Number("pageHeight") / height, 1))
        { Next = page.TryGetProperty("more", out var more) ? more.GetInt32() : null, Total = Number("lines"), Unread = unread };
    }

    // ------------------------------------------------------------------ things

    /// <summary>The one thing that is meant.</summary>
    /// <exception cref="BrowserException">There is none, or there are several, which it names.</exception>
    /// <param name="use">What for: press, write or tick. Of several with one name, those that can be used so are meant.</param>
    public async Task<PageFind> WhichAsync(On on, CancellationToken cancellationToken = default, string? use = null)
    {
        List<On> near = [];
        var asked = JsonSerializer.SerializeToNode(on, BrowserJson.Default.On)!;
        List<PageFind> found = [];
        var total = 0;
        if (on.Ref is { } name)
        {
            // A number is of one document, and it is known of which. So a ref of another tab is not looked for here.
            if (conversation.PlaceOf(name) is not { } place || place.Tab != Tab.Id) throw conversation.PlaceOf(name) is { } other && conversation.NameOf(other.Tab) is { } there
                ? new BrowserException(Refusal.StaleElement, $"{name} is in tab {there}.") { Hint = $"Add \"tab\": \"{there}\"." } : Gone(name);
            var (page, _) = await AskAsync(place.Place, "which", new() { ["on"] = asked, ["limit"] = Candidates, ["use"] = use }, cancellationToken).ConfigureAwait(false);
            if (page.TryGetProperty("gone", out var gone) && gone.GetBoolean()) throw Gone(name);
            if (page.TryGetProperty("now", out var now))
                throw new BrowserException(Refusal.StaleElement, $"{name} does not fit the words that came with it.") { Hint = "What it is now is in things. To take it as it is, give only the ref.", Things = [Found(now, place.Place).On] };
            (found, total) = Founds(page, place.Place);
        }
        else
            await WalkAsync(async (place, page) =>
            {
                var (some, all) = Founds(page, place);
                found.AddRange(some);
                total += all;
                if (page.TryGetProperty("near", out var close)) near.AddRange(close.EnumerateArray().Select(f => Found(f, place).OneOfSeveral));
                await Task.CompletedTask.ConfigureAwait(false);
            }, "which", _ => new() { ["on"] = asked.DeepClone(), ["limit"] = on.Nth is { } n ? n + 1 : Candidates, ["use"] = use }, null, cancellationToken).ConfigureAwait(false);

        // One frame has the whole name and another only a part of it.
        if (found.Any(static f => f.Exact) && found.RemoveAll(static f => !f.Exact) is > 0 and var partly) total -= partly;
        found.Sort(static (a, b) => Compare(a.Order, b.Order));
        if (on.Nth is { } nth)
            return nth < found.Count ? found[nth] : throw new BrowserException(Refusal.NotFound, found.Count == 0 ? Missing(on) : $"There are only {total} that fit, and nth counts from 0.");
        return total switch
        {
            0 => throw new BrowserException(Refusal.NotFound, Missing(on)) { Hint = on.In is not null ? "It may have none, or stand further away from that: look without in." : near.Count > 0 ? "What comes near is in things." : "Look for it with fewer words, or see what is there.", Things = near.Count > 0 ? [.. near.Take(Candidates)] : null },
            1 => found[0],
            _ => throw new BrowserException(Refusal.AmbiguousTarget, $"{total} things fit{(total > Candidates ? $", of which the first {Candidates} are named" : "")}.")
            { Hint = "Give the ref of one, more words, or nth.", Things = [.. found.Take(Candidates).Select(static f => f.OneOfSeveral)] },
        };
    }

    /// <summary>Everything that fits, and how many that is.</summary>
    public async Task<(IReadOnlyList<PageFind> Found, int Total, IReadOnlyList<string> Unread)> FindAsync(On? on, string? pattern, int limit, bool links, CancellationToken cancellationToken = default)
    {
        List<PageFind> found = [];
        List<string> unread = [];
        var total = 0;
        // Not in the page: there a pattern can take forever, and here it cannot.
        var regex = pattern is null ? null : new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.Multiline);
        JsonObject Asked() => new() { ["on"] = on is null ? null : JsonSerializer.SerializeToNode(on, BrowserJson.Default.On), ["limit"] = on?.Nth is { } n ? n + 1 : limit, ["links"] = links };
        await WalkAsync(async (place, page) =>
        {
            if (regex is not null)
            {
                var ranges = new JsonArray();
                foreach (var match in regex.EnumerateMatches(Text(page, "text")))
                {
                    if (match.Length > 0) ranges.Add((JsonNode)new JsonArray(match.Index, match.Index + match.Length));
                    if (ranges.Count == 2000) break;
                }
                if (ranges.Count == 0) return;
                var asked = Asked();
                asked["ranges"] = ranges;
                page = (await AskAsync(place, "find", asked, cancellationToken).ConfigureAwait(false)).Page;
                if (Text(page, "error") is not null) throw new PageReplacedException();
            }
            var (some, all) = Founds(page, place);
            found.AddRange(some);
            total += all;
        }, "find", _ => regex is null ? Asked() : new() { ["text"] = true }, unread, cancellationToken).ConfigureAwait(false);

        // What has all of the name first, and then in the order of the page.
        IEnumerable<PageFind> ordered = found.OrderBy(static f => !f.Exact).ThenBy(static f => f.Order, Comparer<IReadOnlyList<int>>.Create(Compare));
        if (on?.Nth is { } nth) return ([.. ordered.Skip(nth).Take(1)], total, unread);
        return ([.. ordered.Take(limit)], total, unread);
    }

    /// <summary>A page or a part of it as a text to read, without what is not text.</summary>
    /// <returns>The text, how long it is in all, and where to go on.</returns>
    public async Task<(string Text, int Total, int? Next)> TextAsync(On? on, int start, CancellationToken cancellationToken = default)
    {
        for (var i = 1; ; i++)
            try
            {
                var thing = on is null ? null : await WhichAsync(on, cancellationToken).ConfigureAwait(false);
                var place = thing is null ? Whole : await FrameOfAsync(thing, cancellationToken).ConfigureAwait(false);
                return await ReadTextAsync(place ?? thing!.Place, place is null ? thing!.Ref : null).ConfigureAwait(false);
            }
            catch (PageReplacedException) when (i < Tries) { }

        async Task<(string Text, int Total, int? Next)> ReadTextAsync(PagePlace place, string? part)
        {
            var (page, values) = await AskAsync(place, "article", new() { ["on"] = part, ["start"] = start }, cancellationToken).ConfigureAwait(false);
            if (page.TryGetProperty("gone", out _)) throw Gone(part);
            var best = (Text: Text(page, "text")!, Total: page.GetProperty("total").GetInt32(), Next: page.TryGetProperty("more", out var more) ? more.GetInt32() : (int?)null);
            if (place.Depth >= PageTables.FrameDepth) return best;
            foreach (var frame in Frames(place, page))
                try
                {
                    var inner = await ReadTextAsync(await EnterAsync(frame.Place, values, cancellationToken).ConfigureAwait(false), null).ConfigureAwait(false);
                    if (inner.Total > best.Total) best = inner;
                }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { /* what can be read counts */ }
            return best;
        }
    }

    /// <summary>The rows that are there of what a thing is one of.</summary>
    public async Task<PageRows> RowsAsync(On on, IReadOnlyList<string>? columns, int start, int limit, bool links, CancellationToken cancellationToken = default)
    {
        for (var i = 1; ; i++)
            try
            {
                var thing = await WhichAsync(on, cancellationToken).ConfigureAwait(false);
                return await RowsAsync(thing.Place, thing.Ref, columns, start, limit, links, null, cancellationToken).ConfigureAwait(false);
            }
            catch (PageReplacedException) when (i < Tries) { }
    }

    /// <summary>The rows of a list that is followed while its page changes.</summary>
    /// <param name="like">What an earlier reading said of it, by which it is found when its ref is gone; empty for the first.</param>
    public async Task<PageRows> FollowAsync(PagePlace place, string list, string like, CancellationToken cancellationToken)
    {
        for (var i = 1; ; i++)
            // All of a row tells it from another, its address too.
            try { return await RowsAsync(place, list, null, 0, int.MaxValue, true, like, cancellationToken).ConfigureAwait(false); }
            catch (PageReplacedException) when (i < Tries) { }
    }

    private async Task<PageRows> RowsAsync(PagePlace place, string of, IReadOnlyList<string>? columns, int start, int limit, bool links, string? like, CancellationToken cancellationToken)
    {
        var (page, _) = await AskAsync(place, "table", new()
        {
            ["on"] = of, ["start"] = start, ["limit"] = limit, ["links"] = links, ["columns"] = columns is null ? null : new JsonArray([.. columns.Select(static c => (JsonNode)c)]),
            ["follow"] = like is not null, ["like"] = string.IsNullOrEmpty(like) ? null : JsonNode.Parse(like),
        }, cancellationToken).ConfigureAwait(false);
        if (page.GetProperty("gone").GetBoolean()) throw Gone(of);
        var rows = page.GetProperty("rows");
        if (rows.ValueKind != JsonValueKind.Object) throw new BrowserException(Refusal.NotFound, $"{of} is no table or list, and nothing like it is beside it.") { Hint = "Point at the table, the list or one item in it. For its words, use text or tree." };
        static IReadOnlyList<string> Words(JsonElement of) => [.. of.EnumerateArray().Select(static w => w.GetString() ?? "")];
        return new(
            new(rows.TryGetProperty("columns", out var heads) ? Words(heads) : null,
                [.. rows.GetProperty("rows").EnumerateArray().Select(static r => new Row(new() { Ref = Text(r, "ref") }, Words(r.GetProperty("cells")), Text(r, "address")))], rows.GetProperty("found").GetInt32()),
            rows.TryGetProperty("total", out var total) ? total.GetInt32() : null, Text(rows, "more"), Text(rows, "next"), rows.TryGetProperty("missing", out var missing) ? Words(missing) : [])
        { List = Text(rows, "list")!, Place = place, Off = Text(rows, "off"), Like = Text(page, "like"),
            Places = like is null ? [] : [.. rows.GetProperty("rows").EnumerateArray().Select(static r => r.GetProperty("at").GetInt32())] };
    }

    [GeneratedRegex(@"\bb\d+\b")] private static partial Regex Ref();

    /// <summary>Tells the pages which of their things the agent has now been told of, and so what each was when it was. Words of a page that look like a ref do no harm.</summary>
    public async Task ToldAsync(string answer, CancellationToken cancellationToken)
    {
        var refs = Ref().Matches(answer).Select(static m => m.Value).Distinct().Select(r => (Ref: r, Place: conversation.PlaceOf(r))).Where(r => r.Place?.Tab == Tab.Id);
        foreach (var some in refs.GroupBy(static r => r.Place!.Place.Frame))
            try { await AskAsync(some.First().Place!.Place, "told", new() { ["refs"] = new JsonArray([.. some.Select(static r => (JsonNode)r.Ref)]) }, cancellationToken).ConfigureAwait(false); }
            catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { /* its page is gone, and its refs with it */ }
    }

    /// <summary>Runs a script in the page and in every frame of it.</summary>
    /// <param name="unread">Where to say what could not be read; null when it is no matter.</param>
    private async Task WalkAsync(Func<PagePlace, JsonElement, Task> each, string script, Func<PagePlace, JsonObject> with, List<string>? unread, CancellationToken cancellationToken)
    {
        await VisitAsync(Whole).ConfigureAwait(false);

        async Task VisitAsync(PagePlace place)
        {
            for (var i = 1; ; i++)
                try
                {
                    var (page, values) = await AskAsync(place, script, with(place), cancellationToken).ConfigureAwait(false);
                    var inner = place.Depth < PageTables.FrameDepth ? Frames(place, page).ToList() : [];
                    await each(place, page).ConfigureAwait(false);
                    foreach (var frame in inner)
                        try { await VisitAsync(await EnterAsync(frame.Place, values, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false); }
                        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { unread?.Add($"{frame.Place.Within}: {e.Message}"); }
                    return;
                }
                catch (PageReplacedException) when (i < Tries) { }
        }
    }

    private static (List<PageFind> Found, int Total) Founds(JsonElement page, PagePlace place) =>
        ([.. page.GetProperty("found").EnumerateArray().Select(f => Found(f, place))], page.GetProperty("total").GetInt32());

    private static PageFind Found(JsonElement f, PagePlace place) => new(Text(f, "ref")!, Text(f, "role"), Text(f, "name"), Text(f, "text"), Text(f, "near"), Text(f, "under"),
        f.TryGetProperty("screen", out var screen) ? screen.GetDouble() : 1, Text(f, "address"), f.TryGetProperty("exact", out var exact) && exact.GetBoolean(), place, [.. place.Order ?? [], f.GetProperty("at").GetInt32()]);

    protected static BrowserException Gone(string? name) => new(Refusal.StaleElement, $"{name} is not on the page any more.") { Hint = "Refs are of one page. Look at the page, or name it by its words." };

    private static string Missing(On on)
    {
        string Words(On o) => string.Join(' ', new[] { o.State, o.Role ?? "thing", o.Name is null ? null : $"'{o.Name}'", o.Text is null ? null : $"with the words '{o.Text}'" }.Where(static w => w is not null));
        return $"The page shows no {Words(on)}{(on.In is null ? "" : $" in what holds {(on.In.Ref ?? $"a {Words(on.In)}")}")}.";
    }

    private static int Compare(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        return a.Count.CompareTo(b.Count);
    }

    // ------------------------------------------------------------------ frames and calls

    protected sealed class PageReplacedException() : BrowserException(Refusal.StaleElement, "The page was replaced while it was read.");

    private static IEnumerable<(PagePlace Place, int Line)> Frames(PagePlace place, JsonElement page) =>
        page.GetProperty("frames").EnumerateArray().Select(f => (new PagePlace("", place.Session, place.Sight && f.GetProperty("sight").GetBoolean(), place.Depth + 1, f.GetProperty("ref").GetString(),
            [.. place.Order ?? [], f.TryGetProperty("at", out var at) ? at.GetInt32() : 0]) { Parent = place }, f.TryGetProperty("line", out var line) ? line.GetInt32() : 0));

    private async Task<PagePlace> EnterAsync(PagePlace frame, StepValues values, CancellationToken cancellationToken) =>
        frame with { Frame = await FrameAsync(frame.Within!, values, cancellationToken).ConfigureAwait(false) };

    /// <summary>The document in a thing that is a frame; null when it is none.</summary>
    public async Task<PagePlace?> FrameOfAsync(PageFind thing, CancellationToken cancellationToken)
    {
        var (page, values) = await AskAsync(thing.Place, "frameOf", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false);
        return Frames(thing.Place, page).FirstOrDefault().Place is { } frame ? await EnterAsync(frame, values, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <summary>The document in the frame that has this ref; null when there is none.</summary>
    protected async Task<PagePlace?> InnerAsync(PagePlace around, string frame, CancellationToken cancellationToken)
    {
        var (page, values) = await AskAsync(around, "frameOf", new() { ["on"] = frame }, cancellationToken).ConfigureAwait(false);
        return Frames(around, page).FirstOrDefault().Place is { } inner ? await EnterAsync(inner, values, cancellationToken).ConfigureAwait(false) : null;
    }

    protected static string? Text(JsonElement of, string name) => of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>What a script of ours says of a document.</summary>
    protected async Task<(JsonElement Page, StepValues Values)> AskAsync(PagePlace place, string script, JsonObject with, CancellationToken cancellationToken)
    {
        if (Tab.Dialog is { IsCompletedSuccessfully: true } open) throw open.Result.Refused(Tab.Name);
        var (session, values) = (place.Session, new StepValues { ["frame"] = place.Frame });
        if (Protocol == BrowserProtocol.Cdp)
        {
            session = Tab.Frames.FirstOrDefault(f => f.Value == place.Frame).Key ?? session;
            if (session is not null) values["session"] = session;
        }
        // Two readings at once would number two things alike.
        await conversation.Numbering.WaitAsync(cancellationToken).ConfigureAwait(false);
        var from = conversation.NextRef;
        try
        {
            with["from"] = from;
            with["unseen"] = !place.Sight;
            var asked = new JsonArray(script, with).ToJsonString();
            var answer = await CallAsync(SessionWork.CallPage, Call, asked, values, cancellationToken).ConfigureAwait(false);
            if (answer.ValueKind != JsonValueKind.String) answer = await CallAsync(SessionWork.CallPage, Install, asked, values, cancellationToken).ConfigureAwait(false);
            using var parsed = JsonDocument.Parse(answer.GetString()!);
            var page = parsed.RootElement.Clone();
            if (place.Depth == 0 && page.TryGetProperty("pageHeight", out var high))
            {
                double height = Math.Max(1, page.GetProperty("height").GetInt32());
                var address = Text(page, "url")!;
                // The browser's own page for what did not open.
                NotOpened = address.StartsWith("chrome-error:", StringComparison.Ordinal) ? "" : address.StartsWith("about:", StringComparison.Ordinal) && address.Contains("error?e=", StringComparison.Ordinal) ? Uri.UnescapeDataString(address.Split("e=", 2) is [_, var why] ? why.Split('&')[0] : "") : null;
                if (NotOpened is not null) address = "";
                Tab.Address = address;
                Tab.Seen = State = new(Tab.Name, address.StartsWith("data:", StringComparison.Ordinal) && address.Length > 60 ? address[..60] + "…" : address, Text(page, "title")!,
                    Math.Round(page.GetProperty("y").GetInt32() / height + 1, 1), Math.Round(high.GetInt32() / height, 1)) { Browser = conversation.BrowserName };
            }
            conversation.Numbered(from, page.GetProperty("next").GetInt32(), new(Tab.Id, place with { Session = session }));
            return (page, values);
        }
        // It may run, or have run, and have given out numbers that nobody heard of. When the browser says no, it has not.
        catch (Exception e) when (e is OperationCanceledException or BrowserException { Refusal: Refusal.DeliveryUncertain or Refusal.ScriptFailed or Refusal.DialogOpen }) { conversation.NextRef = from + 10_000; throw; }
        finally { conversation.Numbering.Release(); }
    }

    /// <summary>The frame that an element with this ref holds.</summary>
    private async Task<string> FrameAsync(string element, StepValues values, CancellationToken cancellationToken)
    {
        var answer = Protocol == BrowserProtocol.Cdp ? Frame : $"a => ({Frame})(a).contentWindow";
        await CallAsync(SessionWork.FrameOf, answer, $"\"{element}\"", values, cancellationToken).ConfigureAwait(false);
        var found = Protocol == BrowserProtocol.Cdp
            ? values.Last.GetProperty("node").TryGetProperty("frameId", out var id) ? id.GetString() : null
            : values.Last.GetProperty("result").TryGetProperty("value", out var window) && window.TryGetProperty("context", out var context) ? context.GetString() : null;
        return found ?? throw new BrowserException(Refusal.StaleElement, "the frame is not there any more");
    }

    private async Task<JsonElement> CallAsync(SessionWork work, string function, string argument, StepValues values, CancellationToken cancellationToken)
    {
        values["function"] = function;
        values["arguments"] = Arguments(argument);
        await RunAsync(work, values, cancellationToken).ConfigureAwait(false);
        return values.Last.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value) ? value : default;
    }

    private JsonElement Arguments(string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            if (Protocol == BrowserProtocol.Bidi) writer.WriteString("type"u8, "string"u8);
            writer.WriteString("value"u8, text);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }
        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return JsonElement.ParseValue(ref reader);
    }

    public override bool Holds(StepCondition condition, StepValues values) => condition == StepCondition.WorldMissing || base.Holds(condition, values);

    public override async Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken)
    {
        var replaced = hub.Replaced((string)values["frame"]!);
        var asks = Tab.Dialog;
        var answer = base.SendAsync(step, parameters, values, cancellationToken);
        // An answer that was on its way still counts.
        if (await Task.WhenAny(answer, replaced, asks).ConfigureAwait(false) != answer && await Task.WhenAny(answer, Task.Delay(200, cancellationToken)).ConfigureAwait(false) != answer)
        {
            _ = answer.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw asks.IsCompletedSuccessfully ? asks.Result.Refused(Tab.Name) : new PageReplacedException();
        }

        try { await answer.ConfigureAwait(false); }
        catch (BrowserException) when (replaced.IsCompleted && hub.Client.End is null) { throw new PageReplacedException(); }
        // A browser gives the same world again for the same name and document, so asking each time costs little and is never stale.
        if (step.Method == "Page.createIsolatedWorld") values["world"] = values.Last.GetProperty("executionContextId").GetInt32();
        if (values.Last.TryGetProperty("exceptionDetails", out var thrown))
            throw new BrowserException(Refusal.ScriptFailed, "Our script failed in the page: " + (thrown.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() : thrown.GetProperty("text").GetString()));
        if (step.Method == "Runtime.callFunctionOn" && values.Last.GetProperty("result").TryGetProperty("objectId", out var made)) values["object"] = made.GetString();
    }
}
