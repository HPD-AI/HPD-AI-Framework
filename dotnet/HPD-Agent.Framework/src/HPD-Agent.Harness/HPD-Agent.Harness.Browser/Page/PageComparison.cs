namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>Which line of a page is which line of what it was before. It knows nothing of who was shown what.</summary>
internal sealed class PageComparison
{
    /// <summary>More lines than this one after the other are not held against each other for what is alike: that takes their product.</summary>
    private const int Alike = 200;

    /// <summary>So many elements that say something else are buttons that changed. More are a list that puts other rows in the same places.</summary>
    private const int Reused = 3;

    public IReadOnlyList<PageLine> Was { get; }
    public IReadOnlyList<PageLine> Now { get; }

    /// <summary>For each line its earlier one, or -1, and the other way round.</summary>
    public int[] Before { get; }
    public int[] After { get; }

    /// <summary>The line each is under or in, or -1.</summary>
    public int[] WasUnder { get; }
    public int[] Under { get; }

    /// <summary>The fewest lines that stand in another order than before.</summary>
    public HashSet<int> Moved { get; } = [];

    /// <summary>It was there, and says something else.</summary>
    public bool Differs(int now) => Before[now] is >= 0 and var was && Was[was].Key != Now[now].Key;

    public int Came => Before.Count(static b => b < 0);
    public int Went => After.Count(static a => a < 0);

    public PageComparison(IReadOnlyList<PageLine> was, IReadOnlyList<PageLine> now)
    {
        (Was, Now) = (was, now);
        (Before, After) = (Empty(now.Count), Empty(was.Count));
        (WasUnder, Under) = (Owners(was), Owners(now));
        var places = new Dictionary<(int, string), int>();
        var (from, to) = (Places(was, WasUnder, places), Places(now, Under, places));

        // The same element that says the same; then a few that say something else.
        var elements = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < was.Count; i++) if (was[i].Refs.Count > 0) elements.TryAdd(was[i].Refs[0], i);
        List<(int Was, int Now)> others = [];
        for (var i = 0; i < now.Count; i++)
            if (now[i].Refs.Count > 0 && elements.TryGetValue(now[i].Refs[0], out var old) && After[old] < 0)
                if (was[old].Key == now[i].Key) Match(old, i);
                else if (was[old].Role == now[i].Role) others.Add((old, i));
        if (others.Count <= Reused) MatchOthers();

        // What is there once under the same heading, and from there on what stands beside it. So of six that are called "Add" the right one is new.
        foreach (var (old, i) in Once()) Match(old, i);
        Spread();
        InOrder(static (line, place) => (place, line.Key));
        MatchAlike();
        MatchOthers();
        InOrder(static (line, _) => (0, line.Key));
        FindMoved();

        void MatchOthers()
        {
            foreach (var (old, i) in others) if (After[old] < 0 && Before[i] < 0) Match(old, i);
        }

        IEnumerable<(int, int)> Once()
        {
            Dictionary<(int, string), (int Was, int Now, int Count)> seen = [];
            for (var i = 0; i < was.Count; i++) if (After[i] < 0) seen[(from[i], was[i].Key)] = seen.TryGetValue((from[i], was[i].Key), out var s) ? s with { Count = 9 } : (i, -1, 0);
            for (var i = 0; i < now.Count; i++) if (Before[i] < 0 && seen.TryGetValue((to[i], now[i].Key), out var s)) seen[(to[i], now[i].Key)] = s with { Now = i, Count = s.Count + 1 };
            return seen.Values.Where(static s => s.Count == 1).Select(static s => (s.Was, s.Now));
        }

        void Spread()
        {
            for (var i = 0; i + 1 < now.Count; i++) Beside(i, 1);
            for (var i = now.Count - 1; i > 0; i--) Beside(i, -1);
        }

        void Beside(int i, int step)
        {
            if (Before[i] is >= 0 and var old && Before[i + step] < 0 && old + step >= 0 && old + step < was.Count && After[old + step] < 0 && was[old + step].Key == now[i + step].Key) Match(old + step, i + step);
        }

        void InOrder(Func<PageLine, int, (int, string)> by)
        {
            Dictionary<(int, string), Queue<int>> left = [];
            for (var i = 0; i < was.Count; i++)
                if (After[i] < 0)
                    if (left.TryGetValue(by(was[i], from[i]), out var some)) some.Enqueue(i);
                    else left[by(was[i], from[i])] = new([i]);
            if (left.Count == 0) return;
            for (var i = 0; i < now.Count; i++)
                if (Before[i] < 0 && left.TryGetValue(by(now[i], to[i]), out var some) && some.TryDequeue(out var old)) Match(old, i);
        }

        // Between two lines that stayed: what is much like what went is that, and says something else now.
        void MatchAlike()
        {
            for (int i = 0, end; i < now.Count; i = end + 1)
            {
                for (end = i; end < now.Count && Before[end] < 0; ) end++;
                if (end == i) continue;
                var old = i == 0 ? 0 : Before[i - 1] + 1;
                var last = old;
                while (last < was.Count && After[last] < 0) last++;
                if (last - old is 0 or > Alike || end - i > Alike) continue;
                if (last - old == 1 && end - i == 1 && was[old].Role == now[i].Role && Math.Max(was[old].Key.Length, now[i].Key.Length) <= 60) { Match(old, i); continue; }
                for (var k = i; k < end && old < last; k++)
                {
                    var best = Enumerable.Range(old, last - old).MaxBy(o => Likeness(was[o], now[k]));
                    if (Likeness(was[best], now[k]) < 0.5) continue;
                    Match(best, k);
                    old = best + 1;
                }
            }
        }

        void FindMoved()
        {
            // The most lines that are in the order they were in; the others were moved. Words are moved sooner than a thing: an error that goes to the next field.
            // best[k]: the end of the heaviest run among some of the lines up to the k-th of before, as a tree of sums keeps them.
            var (best, previous, weight, last) = (new int[was.Count + 1], new int[now.Count], new int[now.Count], -1);
            Array.Fill(best, -1);
            for (var i = 0; i < now.Count; i++)
            {
                // What came in front of the page, or is there no more, is told first wherever it is.
                if (Before[i] < 0 || InFront(now, Under, i) != InFront(was, WasUnder, Before[i])) continue;
                Moved.Add(i);
                previous[i] = -1;
                for (var k = Before[i]; k > 0; k -= k & -k) if (best[k] >= 0 && (previous[i] < 0 || weight[best[k]] > weight[previous[i]])) previous[i] = best[k];
                weight[i] = (now[i].Refs.Count > 0 ? 3 : 2) + (previous[i] >= 0 ? weight[previous[i]] : 0);
                for (var k = Before[i] + 1; k <= was.Count; k += k & -k) if (best[k] < 0 || weight[i] > weight[best[k]]) best[k] = i;
                if (last < 0 || weight[i] > weight[last]) last = i;
            }
            for (; last >= 0; last = previous[last]) Moved.Remove(last);
        }
    }

    private static bool InFront(IReadOnlyList<PageLine> lines, int[] owners, int line)
    {
        for (var at = owners[line]; at >= 0; at = owners[at]) if (lines[at].Front) return true;
        return false;
    }

    private void Match(int was, int now) => (After[was], Before[now]) = (now, was);

    private static int[] Empty(int count) { var all = new int[count]; Array.Fill(all, -1); return all; }

    /// <summary>The heading or area each line is under or in. A heading holds what comes after it, up to the next of its level or the end of what it is in itself.</summary>
    internal static int[] Owners(IReadOnlyList<PageLine> lines)
    {
        var (owners, open) = (new int[lines.Count], new Stack<int>());
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            while (open.TryPeek(out var top) && (lines[top].Depth > line.Depth || lines[top].Depth == line.Depth && (lines[top].Heading == 0 || line.Heading > 0 && lines[top].Heading >= line.Heading))) open.Pop();
            owners[i] = open.TryPeek(out var owner) ? owner : -1;
            if (line.Owner) open.Push(i);
        }
        return owners;
    }

    /// <summary>A number for the words of all that a line is under, the same for the same.</summary>
    private static int[] Places(IReadOnlyList<PageLine> lines, int[] owners, Dictionary<(int, string), int> known)
    {
        var (places, own) = (new int[lines.Count], new int[lines.Count]);
        for (var i = 0; i < lines.Count; i++)
        {
            places[i] = owners[i] < 0 ? 0 : own[owners[i]];
            if (!lines[i].Owner) continue;
            if (!known.TryGetValue((places[i], lines[i].Key), out var number)) known[(places[i], lines[i].Key)] = number = known.Count + 1;
            own[i] = number;
        }
        return places;
    }

    /// <summary>How much of their words two lines share, from 0 to 1. Two things of another kind share nothing.</summary>
    private static double Likeness(PageLine a, PageLine b)
    {
        if (a.Role != b.Role) return 0;
        var (one, two) = (a.Key.Split(' '), b.Key.Split(' '));
        if (Math.Max(one.Length, two.Length) > 200)
        {
            // Of long ones only what is the same from the beginning and from the end: one word of a text that changed.
            var (start, end, most) = (0, 0, Math.Min(one.Length, two.Length));
            while (start < most && one[start] == two[start]) start++;
            while (end < most - start && one[^(end + 1)] == two[^(end + 1)]) end++;
            return 2.0 * (start + end) / (one.Length + two.Length);
        }
        // What stands between the cells of a row is in every row.
        var (left, right) = (one.Where(Says).ToList(), two.Where(Says).ToList());
        var all = left.Count + right.Count;
        return all == 0 ? 0 : 2.0 * right.Count(left.Remove) / all;

        static bool Says(string word) => word != "row:" && word.Any(char.IsLetterOrDigit);
    }
}
