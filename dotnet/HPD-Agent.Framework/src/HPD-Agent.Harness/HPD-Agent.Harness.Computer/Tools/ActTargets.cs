using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>A query with its role and state parsed; <see cref="WindowRef"/> null means the batch's current window.</summary>
internal sealed record ParsedQuery(Role? Role, State? State, string? Name, string? Text, int? Nth, string? WindowRef)
{
    public string Describe() => string.Join(", ", new[]
    {
        Role is { } r ? "role " + RoleInfo.Token(r) : null,
        Name is { } n ? $"name \"{n}\"" : null,
        Text is { } t ? $"text \"{t}\"" : null,
        State is { } s ? "state " + StateInfo.Token(s) : null,
        Nth is { } i ? $"nth {i}" : null,
    }.Where(x => x is not null));
}

/// <summary>What one search found: the element when exactly one matched (or the nth), else the candidates.</summary>
internal sealed record QueryMatch(ObservedNode? Node, IReadOnlyList<ObservedNode> Candidates, bool Complete, string? IncompleteReason)
{
    public bool Ambiguous => Node is null && Candidates.Count > 1;
}

/// <summary>
/// Live query targets (Act.Proposal.md section 4): searched when the step runs, an exact name beating a substring, a wait
/// for the element to appear, several matches refused unless <c>nth</c> picks one.
/// </summary>
internal static class ActTargets
{
    public const int SearchLimit = 100, CandidatesShown = 5;

    public static ComputerError? Parse(ActQuery? query, RefTable refs, out ParsedQuery parsed)
    {
        parsed = null!;
        if (query is null) return new("invalid_argument", "find needs a query.");
        Role? role = null;
        if (query.Role is { Length: > 0 } roleToken)
        {
            if (!RoleInfo.TryParse(roleToken, out var r)) return new("invalid_argument", $"'{roleToken}' is not a role.", "Use a role the tree shows, e.g. button, textbox, checkbox, link, menuitem.");
            role = r;
        }
        State? state = null;
        if (query.State is { Length: > 0 } stateToken)
        {
            if (!StateInfo.TryParse(stateToken, out var s)) return new("invalid_argument", $"'{stateToken}' is not a state.", "Use a state the tree shows, e.g. focused, checked, selected, expanded, disabled.");
            state = s;
        }
        var name = query.Name is { Length: > 0 } n ? n : null;
        var text = query.Text is { Length: > 0 } t ? t : null;
        if (role is null && state is null && name is null && text is null)
            return new("invalid_argument", "A query needs at least one of role, name, text or state.");
        if (query.Nth is < 0) return new("invalid_argument", "nth is 0-based and cannot be negative.");
        if (query.Window is { } w && !refs.TryWindow(w, out _)) return new("unknown_ref", $"'{w}' is not a window ref of this session.", "Use a window ref from Observe windows, e.g. \"w1\".");
        parsed = new ParsedQuery(role, state, name, text, query.Nth, query.Window);
        return null;
    }

    /// <summary>One search of the window, ranked and narrowed: exact names only when there are any, then <c>nth</c>.</summary>
    public static async Task<QueryMatch> SearchAsync(IAccessibilityBackend a11y, WindowId window, ParsedQuery query, Deadline deadline, CancellationToken ct)
    {
        var search = new ElementSearch(
            Roles: query.Role is { } r ? new HashSet<Role> { r } : null,
            Name: query.Name,
            States: query.State is { } s ? new HashSet<State> { s } : null,
            Limit: SearchLimit,
            Properties: new HashSet<Property> { Property.Value });
        var found = await a11y.FindAsync(window, search, deadline, ct).ConfigureAwait(false);
        IReadOnlyList<ObservedNode> matches = found.Matches;
        if (query.Text is { } text)
            matches = matches.Where(n => Contains(n.Name, text) || Contains(Value(n), text) || Contains(n.Description, text)).ToList();
        if (query.Name is { } name && matches.Any(n => IsExact(n, name)))
        {
            matches = matches.Where(n => IsExact(n, name)).ToList();
            // A control and its tooltip or caption say the same: the control is meant, unless a role or a place in the list was given.
            if (query is { Role: null, Nth: null } && matches.Where(n => !ProjectionRules.SearchYields.Contains(n.Role.Role)).Take(2).ToList() is [var control]) matches = [control];
        }
        ObservedNode? node = query.Nth is { } nth
            ? nth < matches.Count ? matches[nth] : null
            : matches.Count == 1 ? matches[0] : null;
        return new QueryMatch(node, matches, found.Complete, found.IncompleteReason);
    }

    /// <summary>
    /// Searches until one element matches or <paramref name="appear"/> runs out: a batch often targets what its own
    /// previous step is opening. Ambiguity ends the wait at once: waiting does not make several matches one.
    /// </summary>
    public static async Task<QueryMatch> ResolveAsync(IAccessibilityBackend a11y, WindowId window, ParsedQuery query, TimeSpan appear, ChangeFeed? feed, Deadline deadline, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + (appear < deadline.Remaining ? appear : deadline.Remaining);
        while (true)
        {
            var match = await SearchAsync(a11y, window, query, deadline, ct).ConfigureAwait(false);
            if (match.Node is not null || match.Ambiguous || DateTimeOffset.UtcNow >= until) return match;
            await Pause(feed, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The error for a query that did not single out an element, with the candidates as refs so the next call can name one.</summary>
    public static ComputerError Failure(QueryMatch match, ParsedQuery query, RefTable refs, TimeSpan waited)
    {
        if (match.Ambiguous)
        {
            var shown = match.Candidates.Take(CandidatesShown).Select(n => $"{refs.Element(n.Identity)} {RoleInfo.Token(n.Role.Role)} \"{ElementSearchRunner.Label(n) ?? (n.Name.IsUnknown ? "?" : "")}\"");
            return new("ambiguous_target", $"{match.Candidates.Count} elements match ({query.Describe()}): {string.Join("; ", shown)}.",
                "Name one by its ref, or add nth (0-based) to the query.");
        }
        return new("stale_element", $"Nothing matches ({query.Describe()}) after {waited.TotalSeconds:0.#} s.",
            match.Complete ? "Observe the window to see what it shows now." : $"The search was cut short ({match.IncompleteReason}); narrow the query or observe the window.");
    }

    internal static Task Pause(ChangeFeed? feed, CancellationToken ct) =>
        feed is not null ? feed.NextAsync(TimeSpan.FromMilliseconds(ActRules.WaitPollMs), ct) : Task.Delay(ActRules.WaitPollMs, ct);

    internal static string? Value(ObservedNode n) => n.Properties.TryGetValue(Property.Value, out var v) && v.IsKnown ? v.Value : null;

    internal static bool IsExact(ObservedNode n, string name) =>
        n.Name.IsKnown && string.Equals(n.Name.Value?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(Evidence<string> e, string needle) => e.IsKnown && Contains(e.Value, needle);

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
