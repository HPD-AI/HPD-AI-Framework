using System.Runtime.CompilerServices;
using System.Text;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What an agent was last shown of a tab.</summary>
internal sealed class PageMemory
{
    /// <param name="Shown">Which of its lines the agent has seen: it knows of the others only that there are more.</param>
    /// <param name="Answer">The answer that showed it whole; what came after that only says what is different.</param>
    internal sealed record Kept(string Document, string Url, IReadOnlyList<PageLine> Lines, bool[] Shown, string? Answer);

    internal SemaphoreSlim Using { get; } = new(1, 1);

    internal Kept? Page { get; set; }

    /// <summary>A dialog that holds the page, which is kept meanwhile: when the dialog is closed, what is different is what the agent wants to know.</summary>
    internal Kept? Dialog { get; set; }
}

/// <summary>The menus, footers and side bars that a conversation was shown of each site.</summary>
internal sealed class SiteFrames
{
    private static readonly ConditionalWeakTable<BrowserConversation, SiteFrames> All = [];

    /// <summary>Beyond this many the first are forgotten, and shown again.</summary>
    private const int Most = 200;

    private readonly OrderedDictionary<(string Site, string Words), string?> _shown = [];

    public static SiteFrames Of(BrowserConversation conversation) => All.GetOrCreateValue(conversation);

    public static string Site(string url) => Uri.TryCreate(url, UriKind.Absolute, out var at) ? at.Host is { Length: > 0 } host ? host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host : at.Scheme : "";

    /// <summary>Whether the site has shown these words in an answer that still stands.</summary>
    public bool Knows(string site, string words, Func<string, bool> stands)
    {
        lock (_shown) return _shown.TryGetValue((site, words), out var answer) && answer is not null && stands(answer);
    }

    public void Showed(string site, string words, string? answer)
    {
        lock (_shown)
        {
            _shown.Remove((site, words));
            _shown.Add((site, words), answer);
            if (_shown.Count > Most) _shown.RemoveAt(0);
        }
    }
}

/// <summary>Shows an agent a page: the first time the whole, after that what is different.</summary>
internal sealed class PageShower(PageReader reader, BrowserTab tab)
{
    /// <summary>Shows the page as it is now, and remembers what was shown.</summary>
    /// <param name="part">Only what is different in this part. What is different elsewhere stays news.</param>
    /// <param name="answer">What the caller calls the answer this goes into, e.g. the id of the tool call.</param>
    /// <param name="stands">Whether an earlier answer is still in the conversation, whole. When nobody can say, a site's menus are shown each time, and what was shown of the page is taken to stand.</param>
    /// <param name="keep">Whether it counts as shown from now on. Who only looks changes nothing, and is told the same again.</param>
    /// <param name="told">Things whose words the same answer has elsewhere: they are left out, and count as shown.</param>
    /// <returns>The page as it is, with what a caller makes notes of, and the text for the agent.</returns>
    public async Task<(PageView View, string Text)> ShowAsync(On? part = null, string? answer = null, Func<string, bool>? stands = null, bool keep = true, IReadOnlyCollection<string>? told = null, CancellationToken cancellationToken = default)
    {
        var memory = tab.Shown;
        await memory.Using.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var thing = part is null ? null : (await reader.WhichAsync(part, cancellationToken).ConfigureAwait(false)).Ref;
            var page = await reader.ReadWholeAsync(cancellationToken).ConfigureAwait(false);
            var text = PageTeller.Tell(keep ? memory : new() { Page = memory.Page, Dialog = memory.Dialog }, page, keep ? SiteFrames.Of(reader.Conversation) : null, thing, answer, stands, told);
            return (page.View(PageTables.MaxCharacters), text);
        }
        finally { memory.Using.Release(); }
    }
}

/// <summary>Finds the words for a page that was read, by what the agent has seen of it. It asks no browser.</summary>
internal static class PageTeller
{
    /// <summary>At most this much of what is different.</summary>
    public const int MaxChanges = 4000;

    /// <summary>A line of the changes is cut beyond this, and what it was is told up to <see cref="MaxWas"/>.</summary>
    private const int MaxLine = 400, MaxWas = 80;

    /// <summary>Of fewer lines than this the share that is different says nothing.</summary>
    private const int FewLines = 8;

    /// <summary>A menu that is shorter than this is not worth a line that stands for it.</summary>
    private const int WorthIt = 120;

    private static readonly string[] FrameRoles = ["banner", "navigation", "contentinfo", "complementary"];

    /// <param name="part">The ref of the part that is asked for; null for the page.</param>
    /// <exception cref="BrowserException">The part has no line.</exception>
    public static string Tell(PageMemory memory, PageReading page, SiteFrames? sites = null, string? part = null, string? answer = null, Func<string, bool>? stands = null, IReadOnlyCollection<string>? told = null)
    {
        if (told is { Count: > 0 } && Without(page.Lines, told) is { Length: > 0 } left && left.Length < page.Lines.Count)
        {
            // Both are compared without it. What is kept is the page with it, so that it is no news the next time.
            PageMemory.Kept? Less(PageMemory.Kept? kept) => kept is null ? null : Without(kept.Lines, told) is var some && some.Length < kept.Lines.Count ? kept with { Lines = [.. some.Select(i => kept.Lines[i])], Shown = [.. some.Select(i => kept.Shown[i])] } : kept;
            PageMemory less = new() { Page = Less(memory.Page), Dialog = Less(memory.Dialog) };
            var said = Tell(less, page with { Lines = [.. left.Select(i => page.Lines[i])] }, sites, part, answer, stands);
            PageMemory.Kept? All(PageMemory.Kept? kept)
            {
                if (kept is null || kept.Lines.Count != left.Length) return kept;
                var shown = Enumerable.Repeat(true, page.Lines.Count).ToArray();
                for (var k = 0; k < left.Length; k++) shown[left[k]] = kept.Shown[k];
                return kept with { Lines = page.Lines, Shown = shown };
            }
            if (page.Behind) memory.Dialog = All(less.Dialog);
            else (memory.Page, memory.Dialog) = (All(less.Page), less.Dialog);
            return said + "\nThe rows of this answer are left out here.";
        }

        bool Stands(PageMemory.Kept? kept) => kept is not null && (kept.Answer is null || stands?.Invoke(kept.Answer) != false);
        if (!Stands(memory.Page)) memory.Page = null;
        var held = page.Behind;
        var known = held ? memory.Dialog : memory.Page;
        if (held && (!Stands(known) || known!.Document != page.Document)) known = null;
        var closed = !held && memory.Dialog?.Document == page.Document && known is not null;
        var range = part is null ? new Range(0, page.Lines.Count) : PartOf(page.Lines, part);
        var now = Kept(page, new bool[page.Lines.Count], answer);

        string text;
        if (known is null || known.Document != page.Document && !SameAddress(known.Url, page.Url) || known.Lines.Count == 0)
        {
            text = Whole(page, range, null, now.Shown, sites, answer, stands);
            if (held) text = "A dialog is open, and only what is in it can be used:\n" + text;
        }
        else
        {
            var compared = new PageComparison(known.Lines, page.Lines);
            for (var i = 0; i < now.Shown.Length; i++) now.Shown[i] = compared.Before[i] is >= 0 and var was && known.Shown[was] && !compared.Differs(i);
            var again = known.Document != page.Document;
            var (from, count) = range.GetOffsetAndLength(page.Lines.Count);
            var fresh = Enumerable.Range(from, count).Count(i => compared.Before[i] < 0 || compared.Differs(i)) / (double)Math.Max(1, count);
            var old = OldRange(compared, range);
            var lost = Enumerable.Range(old.Start.Value, old.End.Value - old.Start.Value).Count(i => compared.After[i] < 0 || compared.Differs(compared.After[i])) / (double)Math.Max(1, old.End.Value - old.Start.Value);
            // A list that grew has more new lines than old ones, and is the same list: then only what came is shown.
            var other = count >= FewLines && (fresh > 0.8 || fresh > 0.5 && lost > 0.5);
            string? changes = null;
            if (!again && !other) changes = PageChanges.Text(compared, known.Shown, now.Shown, range, old, MaxChanges, MaxLine, MaxWas);
            if (changes is not null && changes.Length > 0 && part is null && page.Lines.Sum(static l => l.Size) + 80 < changes.Length) (changes, other) = (null, true);
            if (changes is null)
            {
                Array.Clear(now.Shown, from, count);
                var gone = compared.After.Count(static a => a < 0);
                text = Whole(page, range, fresh > 0.8 ? null : i => compared.Before[i] < 0 || compared.Differs(i), now.Shown, sites, answer, stands);
                text = (again, fresh) switch
                {
                    (true, 0) when gone == 0 => "The page was loaded anew and says the same. Refs from before are gone:\n",
                    (true, > 0.8) => "The page was loaded anew. Refs from before are gone:\n",
                    (true, _) => $"The page was loaded anew{New(fresh)}. {Gone(gone)}Refs from before are gone:\n",
                    (_, > 0.8) => $"Nearly all of {(part is null ? "the page" : "it")} is different:\n",
                    _ => $"Much of {(part is null ? "the page" : "it")} is different, so here is all of it{New(fresh)}. {Gone(gone)}\n".Replace(". \n", ":\n", StringComparison.Ordinal),
                } + text;
            }
            else
            {
                text = changes.Length == 0 ? $"Nothing {(part is null ? "on the page" : "in it")} is different." : changes;
                now = now with { Answer = known.Answer };
            }
            if (part is not null) now = Spliced(known, now, old, range, compared);
        }

        if (closed) text = "The dialog is closed.\n" + text;
        if (held) memory.Dialog = now;
        else (memory.Page, memory.Dialog) = (now, null);
        if (held && memory.Page is { } behind && behind.Document != page.Document) memory.Page = null;
        return $"keyboard: {page.Keyboard ?? "nothing has it"}\n{text}";

        static string New(double fresh) => fresh > 0 ? "; * is new" : "";
        static string Gone(int lines) => lines > 0 ? $"{lines} {(lines == 1 ? "line" : "lines")} went. " : "";
    }

    /// <summary>The places of the lines that are neither these things nor in them.</summary>
    private static int[] Without(IReadOnlyList<PageLine> lines, IReadOnlyCollection<string> things)
    {
        List<int> rest = [];
        for (var i = 0; i < lines.Count; i++)
            if (lines[i].Refs is [var first, ..] && things.Contains(first)) i = End(lines, i) - 1;
            else rest.Add(i);
        return [.. rest];
    }

    private static PageMemory.Kept Kept(PageReading page, bool[] shown, string? answer) => new(page.Document, page.Url, page.Lines, shown, answer);

    /// <summary>What is after the # is a place in the page.</summary>
    private static bool SameAddress(string a, string b) => a.Split('#')[0] == b.Split('#')[0];

    // ------------------------------------------------------------------ all of it

    private static string Whole(PageReading page, Range range, Func<int, bool>? isNew, bool[] shown, SiteFrames? sites, string? answer, Func<string, bool>? stands)
    {
        var (from, count) = range.GetOffsetAndLength(page.Lines.Count);
        var (site, lines, places) = (SiteFrames.Site(page.Url), new List<PageLine>(), new List<int>());
        for (var i = from; i < from + count; i++)
        {
            var line = page.Lines[i];
            // Not in a frame: that is another site's.
            if (sites is not null && stands is not null && line is { Area: true, Frames: 0 } && IsFrame(line) && End(page.Lines, i) is var end && end > i + 1 && WordsOf(page.Lines, i, end) is { Length: > WorthIt } words && sites.Knows(site, words, stands))
            {
                lines.Add(line with { Text = $"{line.Text}, the same as before ({(Used(page.Lines, i, end) is > 0 and var used ? $"{used} to click or fill in" : $"{end - i - 1} lines")}) [on {line.Refs[0]}]" });
                places.Add(i);
                Array.Fill(shown, true, i, end - i);
                i = end - 1;
                continue;
            }
            lines.Add(line);
            places.Add(i);
        }

        var keep = PageCut.Keep(lines, PageTables.MaxCharacters);
        foreach (var k in keep) shown[places[k]] = true;
        if (sites is not null && answer is not null)
            for (var i = from; i < from + count; i++)
                if (page.Lines[i] is { Area: true, Frames: 0 } line && IsFrame(line) && End(page.Lines, i) is var end && shown.AsSpan(i, end - i).IndexOf(false) < 0 && WordsOf(page.Lines, i, end) is var words
                    && !(stands is not null && sites.Knows(site, words, stands))) sites.Showed(site, words, answer);
        return lines.Count == 0 ? "There is nothing to read on it." : string.Join('\n', PageCut.Lines(lines, keep, isNew is null ? null : k => isNew(places[k]) ? "* " : ""));
    }

    private static int Used(IReadOnlyList<PageLine> lines, int from, int end) => Enumerable.Range(from, end - from).Sum(i => lines[i].Controls);

    private static bool IsFrame(PageLine line) => FrameRoles.Contains(line.Role);

    private static string WordsOf(IReadOnlyList<PageLine> lines, int from, int end) => string.Join('\n', Enumerable.Range(from, end - from).Select(i => $"{lines[i].Depth - lines[from].Depth} {lines[i].Key}"));

    // ------------------------------------------------------------------ a part of it

    /// <summary>The line after the last that is in this one, or under it.</summary>
    private static int End(IReadOnlyList<PageLine> lines, int at)
    {
        var (line, end) = (lines[at], at + 1);
        while (end < lines.Count && (lines[end].Depth > line.Depth || line.Heading > 0 && lines[end].Depth == line.Depth && !(lines[end].Heading > 0 && lines[end].Heading <= line.Heading))) end++;
        return end;
    }

    private static Range PartOf(IReadOnlyList<PageLine> lines, string part)
    {
        var at = -1;
        for (var i = 0; i < lines.Count && (at < 0 || lines[at].Refs[0] != part); i++)
            if (lines[i].Refs.Contains(part) && (at < 0 || lines[i].Refs[0] == part)) at = i;
        if (at < 0) throw new BrowserException(Refusal.NotFound, $"{part} has no line of its own on the page.") { Hint = "Ask for the heading or area it is in, or without changes." };
        return new(at, lines[at].Refs[0] == part ? End(lines, at) : at + 1);
    }

    /// <summary>Where a part was: from its first line that was there to the last, and what went from between them or from under its first.</summary>
    private static Range OldRange(PageComparison compared, Range part)
    {
        if (part.Start.Value == 0 && part.End.Value == compared.Now.Count) return new(0, compared.Was.Count);
        if (compared.Before[part.Start.Value] is >= 0 and var first) return new(first, Math.Max(first + 1, part.End.Value - part.Start.Value == 1 ? first + 1 : End(compared.Was, first)));
        var all = Enumerable.Range(part.Start.Value, part.End.Value - part.Start.Value).Select(i => compared.Before[i]).Where(static b => b >= 0).ToList();
        if (all.Count > 0) return new(all.Min(), all.Max() + 1);
        for (var i = part.Start.Value - 1; i >= 0; i--) if (compared.Before[i] is >= 0 and var beside) return new(beside + 1, beside + 1);
        return new(0, 0);
    }

    /// <summary>The page as it was known, with only this part as it is now: what is different elsewhere the agent has not been told.</summary>
    private static PageMemory.Kept Spliced(PageMemory.Kept known, PageMemory.Kept now, Range old, Range part, PageComparison compared)
    {
        // Another document has nothing of what was known.
        if (known.Document != now.Document) return now;
        var (from, count) = part.GetOffsetAndLength(now.Lines.Count);
        return known with
        {
            Lines = [.. known.Lines.Take(old.Start.Value), .. now.Lines.Skip(from).Take(count), .. known.Lines.Skip(old.End.Value)],
            Shown = [.. known.Shown.AsSpan(..old.Start.Value), .. now.Shown.AsSpan(from, count), .. known.Shown.AsSpan(old.End.Value..)],
        };
    }
}

/// <summary>What is different, in lines that can be read without the page beside them.</summary>
internal static class PageChanges
{
    /// <summary>So many lines are told one by one that went or were moved; of more, the first ones and how many.</summary>
    private const int Few = 3;

    /// <param name="Group">The line it is told to be under, or -1.</param>
    /// <param name="Rank">0 is told before anything else.</param>
    private sealed record Change(double At, int Group, int Indent, char Mark, string Text, int Rank, PageLine? Line)
    {
        public int Now { get; init; } = -1;
        public string Written => $"{new string(' ', 2 * Indent)}{Mark} {Text.Replace("\n", "\n" + new string(' ', 2 * Indent + 4), StringComparison.Ordinal)}";
    }

    /// <param name="knew">Which lines the agent had seen; what it never saw did not go for it.</param>
    /// <param name="sees">Is given which it sees now.</param>
    /// <returns>Empty when nothing is different.</returns>
    public static string Text(PageComparison compared, bool[] knew, bool[] sees, Range part, Range old, int max, int maxLine, int maxWas)
    {
        var (now, was) = (compared.Now, compared.Was);
        var (from, count) = part.GetOffsetAndLength(now.Count);
        var told = new bool[now.Count];           // has a line of its own in what is told
        List<Change> all = [];
        var (often, alike) = (Often(now), Often(was));

        var indents = new int[now.Count];
        // ------------ what came, what says something else, and what came into sight and was never shown
        var open = new Stack<(int Depth, bool Told)>();
        for (var i = from; i < from + count; i++)
        {
            var line = now[i];
            while (open.TryPeek(out var top) && top.Depth >= line.Depth) open.Pop();
            var (before, differs) = (compared.Before[i], compared.Differs(i));
            indents[i] = open.Count(static o => o.Told);
            // Something that was there already, and lies over the page now.
            if (before < 0 && line.Front && i + 1 < now.Count && compared.Before[i + 1] >= 0)
            {
                all.Add(new(i, -1, 0, '~', $"in front of the page now: {Short(now[i + 1].Said)}", 0, line) { Now = i });
                continue;
            }
            told[i] = before < 0 || differs || !knew[before] && line.Sight;
            if (told[i])
            {
                var text = differs ? Different(was[before], line, maxLine, maxWas) + (alike.Contains(was[before].Key) ? Beside(i) : "") : Cropped(line.Said, maxLine, line);
                var urgent = line.Role is "alert" or "status" or "dialog" or "alertdialog" || line.Key.Contains("(refused: ", StringComparison.Ordinal) || line.Key.Contains("invalid", StringComparison.Ordinal);
                all.Add(new(i, Group(i), indents[i], differs ? '~' : '+', text, line.Sight ? urgent || differs ? 0 : before < 0 ? 1 : 3 : line.Heading > 0 || differs ? 4 : 5, line) { Now = i });
            }
            open.Push((line.Depth, told[i]));
        }

        foreach (var moved in compared.Moved.Where(i => i >= from && i < from + count && !told[i] && knew[compared.Before[i]]).GroupBy(Group))
        {
            var some = moved.Order().ToList();
            if (some.Count <= Few)
                all.AddRange(some.Select(i => new Change(i, moved.Key, 0, '~', $"moved{(i > 0 ? $", now after {Short(now[i - 1].Said)}" : " to the top")}: {Cropped(now[i].Said, maxLine, now[i])}", now[i].Sight ? 1 : 5, now[i]) { Now = i }));
            else
            {
                // Who sorts a list wants to know what is first in it now.
                var first = Enumerable.Range(from, count).Where(i => Group(i) == moved.Key && now[i].Depth == now[some[0]].Depth && now[i].Role == now[some[0]].Role).Take(Few).ToList();
                all.Add(new(some[0], moved.Key, 0, '~', $"{some.Count} lines stand in another order, now first: {string.Join(" / ", first.Select(i => Short(now[i].Said)))} {PageGap.From(now[first[0]])}", 0, now[some[0]]));
            }
        }

        // ------------ what went
        List<(int Line, int In)> went = [];
        for (var j = old.Start.Value; j < old.End.Value; j++)
        {
            if (compared.After[j] >= 0 || !knew[j]) continue;
            var end = j + 1;
            while (end < old.End.Value && compared.After[end] < 0 && (was[end].Depth > was[j].Depth || Within(compared.WasUnder, end, j))) end++;
            if (was[j].Front && end == j + 1 && end < was.Count && compared.After[end] is >= 0 and var back) all.Add(new(back, -1, 0, '~', $"no longer in front of the page: {Short(now[back].Said)}", 1, now[back]));
            else went.Add((j, end - j - 1));
            j = end - 1;
        }
        foreach (var group in went.GroupBy(w => OldGroup(w.Line)))
        {
            var (some, lines) = (group.ToList(), group.Sum(static w => w.In + 1));
            // Many that went stand together, and not among those that came.
            var at = some.Count > Few + 2 ? Place(some[0].Line) : (double?)null;
            foreach (var (j, held) in some.Count <= Few + 2 ? some : some.Take(Few))
                all.Add(new(at ?? Place(j), group.Key, Indent(j), '-', Cropped(was[j].Said, maxLine / 2, null) + (held > 0 ? $" and {(held == 1 ? "" : $"the {held} lines ")}{(was[j].Heading > 0 ? "under" : "in")} it: {Short(was[j + 1].Said)}" : ""), was[j].Sight ? 2 : 4, null));
            if (some.Count > Few + 2) all.Add(new(at!.Value, group.Key, Indent(some[0].Line), '-', $"{lines - some.Take(Few).Sum(static w => w.In + 1)} more lines", 2, null));
        }

        var renamed = Renamed(compared, knew, part);
        if (all.Count == 0) return renamed;

        // ------------ as much of it as there is room for
        for (var room = max - renamed.Length; ; room -= Math.Max(50, room / 10))
        {
            HashSet<Change> keep = [];
            var left = room;
            foreach (var rank in all.GroupBy(static c => c.Rank).OrderBy(static g => g.Key))
                foreach (var change in PageCut.FromBothEnds([.. rank.OrderBy(static c => c.At)]))
                    if (left >= change.Written.Length + 3 && keep.Add(change)) left -= change.Written.Length + 3;
            var text = Written(compared, all, keep);
            if (text.Length + renamed.Length + 1 > max && room > 100) continue;
            foreach (var change in keep) if (change.Now >= 0) sees[change.Now] = true;
            return renamed.Length > 0 ? $"{text}\n{renamed}" : text;
        }

        // One of six that were all called "Add": what is in it or before it says which.
        string Beside(int i)
        {
            if (i + 1 < now.Count && now[i + 1].Depth > now[i].Depth) return told[i] ? $" (with: {Short(now[i + 1].Said)})" : "";
            for (var k = i - 1; k >= 0 && k > i - 8 && !now[k].Owner; k--)
                if (!often.Contains(now[k].Key) && now[k].Key.Count(char.IsLetter) > 3) return $" (after: {Short(now[k].Said)})";
            return "";
        }

        // Under what is told itself no line says so again.
        int Group(int i)
        {
            var at = compared.Under[i];
            while (at >= from && told[at]) at = compared.Under[at];
            return at;
        }

        int OldGroup(int j)
        {
            for (var at = compared.WasUnder[j]; at >= 0; at = compared.WasUnder[at])
                if (compared.After[at] is >= 0 and var still) return still >= from && told[still] ? Group(still) : still;
            return -1;
        }

        // As deep as what stood before it, when that is there.
        int Indent(int j)
        {
            for (var k = j - 1; k >= old.Start.Value; k--)
                if (compared.After[k] is >= 0 and var still)
                    return still < from || was[k].Depth > was[j].Depth ? 0 : indents[still] + (told[still] && was[k].Depth < was[j].Depth && !was[k].Owner ? 1 : 0);
            return 0;
        }

        double Place(int j)
        {
            for (var at = j; at >= 0; at--) if (compared.After[at] is >= 0 and var still) return still + 0.5;
            return -0.5;
        }
    }

    /// <summary>What more than one line says.</summary>
    private static HashSet<string> Often(IReadOnlyList<PageLine> lines)
    {
        HashSet<string> once = new(StringComparer.Ordinal), often = new(StringComparer.Ordinal);
        foreach (var line in lines) if (!once.Add(line.Key)) often.Add(line.Key);
        return often;
    }

    private static string Written(PageComparison compared, List<Change> all, HashSet<Change> keep)
    {
        var text = new StringBuilder();
        var first = true;
        // What is under nothing comes first, as nothing says where it is.
        foreach (var group in all.GroupBy(static c => c.Group).OrderBy(static g => g.Key >= 0).ThenBy(static g => g.Min(static c => c.At)))
        {
            var margin = group.Key >= 0 ? "  " : "";
            if (group.Key >= 0)
            {
                var owner = compared.Now[group.Key];
                text.Append(first ? "" : "\n").Append(owner.Refs.Count == 0 ? owner.Text.TrimEnd(':') : $"{(owner.Heading > 0 ? "under" : "in")} {Short(Title(owner), 120)}").Append(':');
                first = false;
            }
            PageGap? gap = null;
            var gone = 0;
            void Close()
            {
                if (gap is not null) Line($"  {gap.Said}");
                if (gone > 0) Line($"- {gone} more that went");
                (gap, gone) = (null, 0);
            }
            void Line(string line) { text.Append(first ? "" : "\n").Append(margin).Append(line.Replace("\n", "\n" + margin, StringComparison.Ordinal)); first = false; }
            foreach (var change in group.OrderBy(static c => c.At))
            {
                if (keep.Contains(change)) { Close(); Line(change.Written); }
                else if (change.Line is null) gone++;
                else { if (gap is not null && !gap.Takes(change.Line)) Close(); (gap ??= new(change.Line)).Add(change.Line); }
            }
            Close();
        }
        return text.ToString();
    }

    private static bool Within(int[] owners, int line, int owner)
    {
        while (line > owner) line = owners[line];
        return line == owner;
    }

    /// <summary>A heading without its level.</summary>
    private static string Title(PageLine line) => line.Heading > 0 && line.Text.LastIndexOf(" = \"", StringComparison.Ordinal) is > 0 and var at ? line.Text[..at] : line.Text;

    private static string Short(string text, int most = 60)
    {
        var one = text.ReplaceLineEndings(" ");
        return one.Length <= most ? one : one[..most].TrimEnd() + "…";
    }

    /// <summary>The beginning and the end of a long line, and how it is seen whole.</summary>
    private static string Cropped(string text, int most, PageLine? line) =>
        text.Length <= most ? text : $"{text[..(most * 3 / 4)].TrimEnd()} … {text[^(most / 4)..].TrimStart()}{(line is null ? "" : " " + PageGap.From(line))}";

    /// <summary>What a line says now, and what it said in place of that when it is short.</summary>
    private static string Different(PageLine was, PageLine now, int most, int mostWas)
    {
        var (old, fresh) = (was.Key.Split(' '), now.Key.Split(' '));
        int start = 0, end = 0;
        while (start < Math.Min(old.Length, fresh.Length) && old[start] == fresh[start]) start++;
        while (end < Math.Min(old.Length, fresh.Length) - start && old[^(end + 1)] == fresh[^(end + 1)]) end++;
        // Of a name, a value or the states all is said, and not the half with one of its quotes.
        while (start > 0 && Open(fresh, start)) start--;
        while (end > 0 && Open(old[..^end], old.Length - end) | Open(fresh[..^end], fresh.Length - end)) end--;
        var (before, after) = (string.Join(' ', old[start..^end]), string.Join(' ', fresh[start..^end]));
        if (!before.Contains('(', StringComparison.Ordinal)) before = before.TrimEnd(')');
        before = before.Replace(" ]", "]", StringComparison.Ordinal);
        if (before.StartsWith("= ", StringComparison.Ordinal)) before = before == "= \"\"" ? "empty" : before[2..];
        var said = before.Length > mostWas ? "" : before.Length > 0 ? after.Length > 0 ? $" (was: {before})" : $" (no longer: {before})" : after.Length is > 0 and <= 40 && now.Key.Length > after.Length + 20 ? $" (new: {after})" : "";
        if (now.Text.Length <= most) return now.Said + said;
        // Of a long line, what is different with some words around it.
        var at = after.Length > 0 ? now.Text.IndexOf(after, StringComparison.Ordinal) : -1;
        if (at < 0) return Cropped(now.Text, most, now) + said;
        var (left, right) = (Math.Max(0, at - 60), Math.Min(now.Text.Length, at + after.Length + 60));
        return $"{(left > 0 ? $"{now.Text[..Math.Min(left, 40)].TrimEnd()} … " : "")}{Cropped(now.Text[left..right].Trim(), most, null)}{(right < now.Text.Length ? " …" : "")} {PageGap.From(now)}{said}";

        static bool Open(string[] words, int count)
        {
            var (quotes, brackets) = (0, 0);
            foreach (var c in words.Take(count).SelectMany(static w => w)) { if (c == '"') quotes++; else if (c == '[') brackets++; else if (c == ']') brackets--; }
            return quotes % 2 == 1 || brackets > 0;
        }
    }

    /// <summary>A page often puts a new element where one was that says the same. Nobody sees it, and the ref that the agent has is gone.</summary>
    private static string Renamed(PageComparison compared, bool[] knew, Range part)
    {
        List<(int Was, int Now, int Count)> runs = [];
        var (from, count) = part.GetOffsetAndLength(compared.Now.Count);
        var still = compared.Now.SelectMany(static l => l.Refs).ToHashSet(StringComparer.Ordinal);
        for (var i = from; i < from + count; i++)
        {
            if (compared.Before[i] is not (>= 0 and var was) || compared.Differs(i) || !knew[was] || compared.Was[was].Refs.Count != compared.Now[i].Refs.Count) continue;
            foreach (var (a, b) in compared.Was[was].Refs.Zip(compared.Now[i].Refs))
            {
                if (a == b || still.Contains(a)) continue;
                var (x, y) = (int.Parse(a.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture), int.Parse(b.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture));
                if (runs.Count > 0 && runs[^1] is var last && last.Was + last.Count == x && last.Now + last.Count == y) runs[^1] = last with { Count = last.Count + 1 };
                else runs.Add((x, y, 1));
            }
        }
        if (runs.Count == 0) return "";
        static string Refs(int first, int count) => count == 1 ? $"b{first}" : $"b{first} to b{first + count - 1}";
        var more = runs.Skip(12).Sum(static r => r.Count);
        return $"Other refs for the same: {string.Join(", ", runs.Take(12).Select(static r => $"{Refs(r.Was, r.Count)} {(r.Count == 1 ? "is" : "are")} now {Refs(r.Now, r.Count)}"))}{(more > 0 ? $", and {more} more [tree shows them]" : "")}";
    }
}
