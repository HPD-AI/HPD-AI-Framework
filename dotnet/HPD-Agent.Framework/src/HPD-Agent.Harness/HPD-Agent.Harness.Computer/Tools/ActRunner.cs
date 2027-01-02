using System.Diagnostics;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What one Act call runs against: the session's backends, refs and state, and the host's settings.</summary>
/// <param name="Capture">The desktop's capture backend: its ledger validates pointer steps' capture ids before any input.</param>
/// <param name="UserWaiting">Whether the user sent the running turn a message the model has not read; null when nothing can tell.</param>
/// <param name="Documents">The files the desktop's apps save; null when the helper cannot look for them, and a save is then unproven.</param>
internal sealed record ActHost(IAccessibilityBackend A11y, IInputBackend? Input, IWindowSystem? Windows, ObserveState Observed, ActState State, ActSettings Settings, ICaptureBackend? Capture = null, IDocumentFiles? Documents = null,
    Func<bool>? UserWaiting = null);

/// <param name="Allowed">The input effects steps may have (clipboard effects stay off until permissions exist).</param>
/// <param name="Apps">The names of the apps the agent may open.</param>
/// <param name="Start">Starts one of them; null when nothing can.</param>
internal sealed record ActSettings(
    Effect Allowed,
    IReadOnlyList<string> Apps,
    Func<string, CancellationToken, ValueTask<IProcessInvocationHandle>>? Start,
    ObserveOptions Observe)
{
    /// <summary>The spec's default policy (headed): a sandbox desktop is the agent's own.</summary>
    public static readonly Effect DefaultAllowed = InputRouteCatalog.Allowed(InputRouteCatalog.DefaultPolicy);

    public TimeSpan AppearWait { get; init; } = TimeSpan.FromMilliseconds(ActRules.QueryAppearWaitMs);
    public TimeSpan BatchLimit { get; init; } = TimeSpan.FromMilliseconds(ActRules.MaxBatchMs);

    /// <summary>Steps one batch may have.</summary>
    public int MaxSteps { get; init; } = ActRules.MaxSteps;

    /// <summary>Answers show the desktop by themselves; null when the model has tools to look with.</summary>
    public ViewSettings? View { get; init; }
}

/// <param name="Pictures">Whether a view may bring a picture: the model takes images.</param>
/// <param name="Offered">What the model has beside Act: an answer gives no advice to call what it has not.</param>
internal sealed record ViewSettings(bool Pictures, OfferedTools Offered);

/// <summary>
/// The Act batch runner (Act.Proposal.md sections 3 to 6): validates the whole batch before anything is sent, takes the
/// session's input lock, runs the steps in order with a current window that follows them, guards each step (the target
/// found again by identity, keys only where focus is shown to be), stops by the generated stop rule, and returns one
/// result shape. A call delivered twice returns its stored result. Backends do one call each; the batch is composed here.
/// </summary>
internal static class ActRunner
{
    public static async Task<ActResult> RunAsync(ActHost host, ActRequest request, string? replayKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(request);
        var steps = request.Steps ?? [];
        if (Validate(host, request, out var planned) is { } invalid)
            return await RefusedAsync(host, NotRun(steps.Count, invalid.Error, invalid.Index), ct).ConfigureAwait(false);

        var deadline = Deadline.After(host.Settings.BatchLimit);
        if (!await host.State.Input.WaitAsync(deadline.Remaining, ct).ConfigureAwait(false))
            return NotRun(steps.Count, new(RefusalInfo.Token(RefusalCode.InputBusy), "Another Act call held the desktop's input for the whole time limit.", "Try again once it has finished."), null);
        try
        {
            if (replayKey is not null)
            {
                switch (host.State.Replay.Find(replayKey, out var stored))
                {
                    case ReplayLookup.Stored: return stored! with { Replayed = true };
                    case ReplayLookup.Evicted:
                        return await RefusedAsync(host, NotRun(steps.Count, new(RefusalInfo.Token(ActRules.ReplayAfterEviction),
                            "This call ran before and its result is no longer kept; its input may have run.", "Observe before acting again."), null) with { InputEmitted = false }, ct).ConfigureAwait(false);
                }
                host.State.Replay.Begin(replayKey);
            }
            var result = await NothingOpenAsync(host, await new Batch(host, request, planned, deadline).RunAsync(ct).ConfigureAwait(false), null, ct).ConfigureAwait(false);
            if (replayKey is not null) host.State.Replay.Keep(replayKey, result);
            return result;
        }
        finally
        {
            host.State.Input.Release();
        }
    }

    /// <summary>A batch that did not run, with what the desktop looks like where the answer shows it: its advice to look is of no use then.</summary>
    private static async Task<ActResult> RefusedAsync(ActHost host, ActResult result, CancellationToken ct)
    {
        if (host.Settings.View is null) return await NothingOpenAsync(host, result, null, ct).ConfigureAwait(false);
        var deadline = Deadline.After(host.Settings.Observe.Timeout);
        var windows = await host.A11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
        var window = host.Observed.WorkedIn is { } worked && host.Observed.Refs.TryWindow(worked, out var id) && windows.Windows.Any(w => w.Id == id) ? id
            : (windows.Windows.FirstOrDefault(w => w.Focused.IsTrue()) ?? windows.Windows.FirstOrDefault())?.Id;
        var (text, _) = await AutomaticView.ComposeAsync(host.A11y, host.Observed, new ViewAfter(window, []), windows, Unpictured(host), deadline, ct).ConfigureAwait(false);
        return WithoutAbsent(await NothingOpenAsync(host, result, windows, ct).ConfigureAwait(false), host.Settings.View.Offered) with { View = text };
    }

    /// <summary>
    /// The result with its refusals saying that no window is open, where that is so: asking for a window or a ref there is none
    /// of sends a model guessing (physical-vocabulary.yaml <c>act.nothing_open</c>).
    /// </summary>
    private static async Task<ActResult> NothingOpenAsync(ActHost host, ActResult result, WindowInventory? windows, CancellationToken ct)
    {
        static bool Instead(ComputerError? e) => e is not null && ActRules.NothingOpenInstead.Contains(e.Code);
        static bool Besides(ComputerError? e) => e is not null && ActRules.NothingOpenBesides.Contains(e.Code);
        if (result.Ok || !result.Steps.Select(s => s.Error).Append(result.Error).Any(e => Instead(e) || Besides(e))) return result;
        windows ??= await host.A11y.ListWindowsAsync(Deadline.After(host.Settings.Observe.Timeout), ct).ConfigureAwait(false);
        if (windows is not { Complete: true, Windows.Count: 0 }) return result;
        const string None = "No window is open on this desktop";
        var apps = host.Settings.Apps;
        var open = apps.Count == 0 ? "The host declared no apps to open." : $"Apps that can be opened: {string.Join(", ", apps)}.";
        ComputerError? Say(ComputerError? e) => Instead(e) ? e! with { Message = $"{None}: there is nothing to act on.", Hint = open }
            : Besides(e) ? e! with { Message = $"{e.Message} {None}." } : e;
        return result with { Error = Say(result.Error), Steps = [.. result.Steps.Select(s => s with { Error = Say(s.Error) })] };
    }

    /// <summary>For a read that no picture comes with: where they do come, a place would be taken for one on them.</summary>
    private static ObserveOptions Unpictured(ActHost host) =>
        host.Settings.View is { Pictures: true } ? host.Settings.Observe with { Picture = Task.FromResult<CapturedImage?>(null) } : host.Settings.Observe;

    /// <summary>The result without advice to call the tools that this model does not have.</summary>
    private static ActResult WithoutAbsent(ActResult r, OfferedTools offered) => r with
    {
        Error = r.Error is { } e ? AutomaticView.WithoutAbsent(e, offered) : null,
        Next = offered.Observe ? r.Next : null,
        Steps = [.. r.Steps.Select(s => s with { Warning = AutomaticView.WithoutAbsent(s.Warning, offered), Error = s.Error is { } failed ? AutomaticView.WithoutAbsent(failed, offered) : null })],
    };

    // ------------------------------------------------------------------ validation

    /// <summary>A step after validation: its kind and what was parsed from it.</summary>
    internal sealed record Planned(ActStep Step, string Kind, ParsedQuery? Query, KeyChordInput? Chord = null, TypingMode Mode = TypingMode.Insert, AccessibleAction? Action = null, WindowSubject? Subject = null, InputRequest? Pointer = null);

    private sealed record Invalid(int? Index, ComputerError Error);

    /// <summary>Everything that can be checked before input: shapes, keys, blocked shortcuts, the text budget, refs, captures, apps.</summary>
    private static Invalid? Validate(ActHost host, ActRequest request, out List<Planned> planned)
    {
        planned = [];
        var refs = host.Observed.Refs;
        var steps = request.Steps ?? [];
        var most = host.Settings.MaxSteps;
        if (steps.Count < 1 || steps.Count > most)
            return new(null, new("invalid_argument", $"One call takes {(most == 1 ? "1 step" : $"1 to {most} steps")} ({steps.Count} given); nothing was sent.", steps.Count > most ? "Send the first of them, then the rest in calls of their own." : null));
        if (request.Window is { } w && !refs.TryWindow(w, out _))
            return new(null, new("unknown_ref", $"'{w}' is not a window ref of this session.", "Use a window ref from Observe windows, e.g. \"w1\"."));
        var text = 0;
        var os = Os(host.A11y.Platform);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step is null) return new(i, new("invalid_argument", $"Step {i} is empty."));
            // Pressing a key is the keys step, whichever way it was written.
            if (step is ActPress { Keys: { } pressed } press) step = new ActKeys { Keys = pressed, Target = press.Target, Find = press.Find, Cell = press.Cell, Window = press.Window };
            var kind = KindOf(step);
            if (Check(host, step, kind, os, ref text, out var p) is { } error)
                return new(i, error with { Message = $"Step {i} ({kind}): {error.Message}" });
            planned.Add(p!);
        }
        if (text > ActRules.MaxTextChars)
            return new(null, new("invalid_argument", $"The batch types {text} characters; at most {ActRules.MaxTextChars}.", "Split the text over several calls."));
        return null;
    }

    private static ComputerError? Check(ActHost host, ActStep step, string kind, string os, ref int text, out Planned? planned)
    {
        planned = null;
        var refs = host.Observed.Refs;
        ParsedQuery? query = null;
        if (step is ActElementStep element)
        {
            var optional = step is ActType or ActKeys or ActMenu or ActClick or ActScrollAt or ActDrag or ActHover;
            if (new object?[] { element.Target, element.Find, element.Cell }.Count(x => x is not null) > 1) return new("invalid_argument", "Give one of target, find and cell.");
            if (!element.IsAimed() && !optional) return new("invalid_argument", "This step needs a target (an element ref), find (a query) or cell (a table's cell).");
            foreach (var cell in new[] { element.Cell, (element as ActSelectRange)?.To?.Cell, (element as ActDrag)?.To?.Cell })
                if (cell is not null && !CellNames.TryParsePlace(cell.At, out _, out _)) return new("invalid_argument", ComputerObserver.NoPlace(cell.At));
            foreach (var r in new[] { element.Target ?? element.Cell?.Table, (element as ActSelectRange)?.To?.Target, (element as ActDrag)?.To?.Target ?? (element as ActDrag)?.To?.Cell?.Table })
            {
                if (r is null) continue;
                var found = refs.LookUp(r, out _);
                if (found == RefLookup.Unknown) return new("unknown_ref", $"'{r}' is not an element ref of this session.", "Use a ref from Observe tree or find, e.g. \"e12\".");
                if (found == RefLookup.Expired) return new("stale_element", RefTable.ExpiredMessage(r), "Observe again for a current ref.");
            }
            if (element is ActFreeStep { Window: { } own })
            {
                if (!refs.TryWindow(own, out var named)) return new("unknown_ref", $"'{own}' is not a window ref of this session.", "Use a window ref from Observe windows, e.g. \"w1\".");
                if ((element.Target ?? element.Cell?.Table) is { } aimed && refs.TryElement(aimed, out var there) && there.Window != named)
                    return new("invalid_argument", $"{aimed} is in {refs.Window(there.Window)}, not in {own}.", "Leave window out: a ref knows its window.");
                if (element.Find is { Window: { } searched } && searched != own) return new("invalid_argument", $"window is {own} and find.window is {searched}: give one.");
            }
            if (element.Find is { } f && ActTargets.Parse(f, refs, out query) is { } bad) return bad;
        }
        if (step is ActWindowStep { Window: { } wr } && !refs.TryWindow(wr, out _))
            return new("unknown_ref", $"'{wr}' is not a window ref of this session.", "Use a window ref from Observe windows, e.g. \"w1\".");

        switch (step)
        {
            case ActSelect { Option: { } named } when string.IsNullOrWhiteSpace(named):
                return new("invalid_argument", "option is the option's name; leave it out to select the target itself.");
            case ActSetValue { Value: null }:
                return new("invalid_argument", "setValue needs a value.");
            case ActScroll s:
                if (s.Direction is not ("up" or "down" or "left" or "right")) return new("invalid_argument", $"'{s.Direction}' is not a direction: up, down, left or right.");
                if (s.Amount is < 1 or > 20) return new("invalid_argument", "amount is 1 to 20 pages.");
                break;
            case ActType t:
            {
                if (string.IsNullOrEmpty(t.Text)) return new("invalid_argument", "type needs text.");
                text += TextUnits.CodePoints(t.Text);
                var mode = TypingMode.Insert;
                if (t.Mode is { } m)
                {
                    if (m == "insert") mode = TypingMode.Insert;
                    else if (m == "replace") mode = TypingMode.Replace;
                    else return new("invalid_argument", $"'{m}' is not a mode: insert or replace.");
                }
                planned = new(step, kind, query, Mode: mode);
                return null;
            }
            case ActSelectText { Text: not { Length: > 0 } }:
                return new("invalid_argument", "selectText needs text.");
            case ActSelectRange { To: null or { Target: null, Cell: null } or { Target: not null, Cell: not null } }:
                return new("invalid_argument", "selectRange needs to with the last element: a target or a cell.");
            case ActSelectRange { To.Cell: { } last, Cell: var first } when first is null || first.Table != last.Table:
                return new("invalid_argument", "to.cell ends a range that starts at a cell of the same table.");
            case ActSelectRange { To.Cell: null, Cell: not null }:
                return new("invalid_argument", "A range that starts at a cell ends at a cell: give to.cell.");
            case ActSelectRange { To.Cell: { } last, Cell: { } first } when Math.Abs(last.Place.Row - first.Place.Row) > ActRules.MaxRangeCells || Math.Abs(last.Place.Column - first.Place.Column) > ActRules.MaxRangeCells:
                return new("invalid_argument", $"A range spans at most {ActRules.MaxRangeCells} rows or columns here.", "For whole columns or the whole sheet use the app's own shortcut or name box.");
            case ActSetCaret { Offset: < 0 }:
                return new("invalid_argument", "offset cannot be negative.");
            case ActKeys k:
            {
                if (ParseChord(k.Keys, os, out var chord) is { } error) return error;
                if (InputPlanner.IsBlocked(os, chord!))
                    return new(RefusalInfo.Token(RefusalCode.BlockedCombo), $"'{k.Keys}' is a blocked shortcut on this OS.", "It can end the session or leave the desktop; there is no override yet.");
                planned = new(step, kind, query, Chord: chord);
                return null;
            }
            case ActMenu menu:
                if (menu.Path is not { Count: >= 1 and <= 8 } || menu.Path.Any(string.IsNullOrWhiteSpace)) return new("invalid_argument", "menu needs 1 to 8 labels.");
                break;
            case ActClick or ActScrollAt or ActDrag or ActHover:
            {
                InputRequest? pointer = null;
                var aimed = ((ActElementStep)step).IsAimed();
                if ((aimed ? CheckAimed(host, step) : PlanPointer(host, step, out pointer)) is { } bad) return bad;
                planned = new(step, kind, query, Pointer: pointer);
                return null;
            }
            case ActPlace place when place.Width <= 0 || place.Height <= 0:
                return new("invalid_argument", "place needs a positive width and height.");
            case ActOpen open:
                if (string.IsNullOrWhiteSpace(open.App)) return new("invalid_argument", "open needs an app name.");
                if (!host.Settings.Apps.Any(a => string.Equals(a, open.App.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return new(RefusalInfo.Token(RefusalCode.AppNotDeclared), $"'{open.App}' is not an app the host declared.",
                        host.Settings.Apps.Count == 0 ? "The host declared no apps to open." : "Declared apps: " + string.Join(", ", host.Settings.Apps) + ".");
                break;
            case ActSetClipboard { Text: null }:
                return new("invalid_argument", "setClipboard needs text.");
            case ActSetClipboard c:
                text += TextUnits.CodePoints(c.Text);
                break;
            case ActWait wait:
                if (WaitEngine.Validate(wait.Until, wait.TimeoutMs, refs) is { } waitError) return waitError;
                break;
        }
        planned = new(step, kind, query, Action: ActionOf(step), Subject: SubjectOf(step));
        return null;
    }

    /// <summary>
    /// A pointer step as input, checked before anything is sent: every point names a capture this session's ledger knows
    /// (capture_expired), a drag's points name one capture, and every point is inside its image (never clamped). The
    /// window under the points and whether it moved are checked again by the input backend just before sending.
    /// </summary>
    private static ComputerError? PlanPointer(ActHost host, ActStep step, out InputRequest? pointer)
    {
        pointer = null;
        if (host.Capture is null)
            return new(RefusalInfo.Token(RefusalCode.CaptureRequired), "A pointer step needs a point from a capture, and this desktop has no capture backend.",
                "Use an element step (press, select, scroll, ...) with a ref or a query instead.");
        IReadOnlyList<ActPoint?> given = step switch
        {
            ActClick c => [c.At],
            ActScrollAt s => [s.At],
            ActHover h => [h.At],
            ActDrag d => d.Path ?? [],
            _ => [],
        };
        var points = given.OfType<ActPoint>().ToList();
        if (points.Count == 0 || points.Count != given.Count) return new("invalid_argument", "This step needs an element (target, find or cell), or a point of a capture: at: {capture, x, y}.");
        if (step is ActDrag && points.Count < 2) return new("invalid_argument", "drag needs a path of at least 2 points.");
        var id = points[0].Capture;
        if (points.Any(p => p.Capture != id)) return new("invalid_argument", "All points of a step name one capture.", "Plan a drag on one capture.");
        if (!host.Capture.Ledger.TryGet(id, out var width, out var height, out _, out _))
            return new(RefusalInfo.Token(RefusalCode.CaptureExpired), $"capture {id} is unknown here (expired, or from an earlier computer helper).", "Capture again and plan the point on the new capture.");
        if (points.FirstOrDefault(p => p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height) is { } outside)
            return new("invalid_argument", $"The point {outside.X},{outside.Y} is outside the {width}x{height} image of {id}; points are never clamped.");
        return Input(step, [.. points.Select(p => new ScreenPoint(p.X, p.Y, id))], out pointer);
    }

    /// <summary>A pointer step at an element: its shape, checked before anything is sent; where the element is comes when the step runs.</summary>
    private static ComputerError? CheckAimed(ActHost host, ActStep step)
    {
        if (host.Capture is null)
            return new(RefusalInfo.Token(RefusalCode.CaptureUnavailable), "This desktop has no capture backend to place the pointer with.", "Use press, select, scroll or another step that needs no pointer.");
        if (step is ActClick { At: not null } or ActScrollAt { At: not null } or ActHover { At: not null } or ActDrag { Path: not null })
            return new("invalid_argument", "Give an element or a point of a capture, not both.");
        if (step is ActClick { Text: { } words } && string.IsNullOrWhiteSpace(words)) return new("invalid_argument", "text is the words to click; leave it out for the element's middle.");
        if (step is ActDrag drag && drag.To is not ({ Target: not null, Cell: null, Dx: 0, Dy: 0 } or { Target: null, Cell: not null, Dx: 0, Dy: 0 } or { Target: null, Cell: null } and not { Dx: 0, Dy: 0 }))
            return new("invalid_argument", "drag needs to with one of: a target, a cell, or a distance (dx, dy).");
        var anywhere = new ScreenPoint(0, 0, "");
        return Input(step, [anywhere, anywhere], out _);
    }

    /// <summary>A pointer step as input at these points of a capture.</summary>
    private static ComputerError? Input(ActStep step, IReadOnlyList<ScreenPoint> at, out InputRequest? pointer)
    {
        pointer = null;
        switch (step)
        {
            case ActClick c:
            {
                if (ParseButton(c.Button, out var button) is { } badButton) return badButton;
                if (c.Count is < 1 or > 3) return new("invalid_argument", "count is 1 to 3.");
                if (ParseModifiers(c.Modifiers, out var modifiers) is { } badModifiers) return badModifiers;
                pointer = new ClickInput(at[0], button, c.Count, modifiers);
                return null;
            }
            case ActScrollAt s:
            {
                if (Math.Abs(s.Dx) > PointerPlan.MaxNotches || Math.Abs(s.Dy) > PointerPlan.MaxNotches) return new("invalid_argument", $"dx and dy are at most {PointerPlan.MaxNotches} notches either way.");
                if (s.Dx == 0 && s.Dy == 0) return new("invalid_argument", "scrollAt needs dx or dy.");
                if (ParseModifiers(s.Modifiers, out var modifiers) is { } badModifiers) return badModifiers;
                pointer = new ScrollInput(at[0], s.Dx, s.Dy, modifiers);
                return null;
            }
            case ActDrag d:
            {
                if (ParseButton(d.Button, out var button) is { } badButton) return badButton;
                if (d.DurationMs is < 1 or > PointerPlan.MaxDragMs) return new("invalid_argument", $"durationMs is 1 to {PointerPlan.MaxDragMs}.");
                if (ParseModifiers(d.Modifiers, out var modifiers) is { } badModifiers) return badModifiers;
                pointer = new DragInput(at, button, d.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null, modifiers);
                return null;
            }
            default:
                pointer = new HoverInput(at[0]);
                return null;
        }
    }

    private static ComputerError? ParseButton(string? token, out PointerButton button)
    {
        button = PointerButton.Left;
        if (token is null) return null;
        if (Enum.TryParse(token, ignoreCase: true, out button) && !int.TryParse(token, out _)) return null;
        return new("invalid_argument", $"'{token}' is not a button: left, right, middle, back or forward.");
    }

    private static ComputerError? ParseModifiers(IReadOnlyList<string>? tokens, out IReadOnlyList<Modifier>? modifiers)
    {
        modifiers = null;
        if (tokens is not { Count: > 0 }) return null;
        var list = new List<Modifier>();
        foreach (var t in tokens)
        {
            if (KeyInfo.Parse(t, out _, out var m, out _) != KeyParseResult.Modifier)
                return new("invalid_argument", $"'{t}' is not a modifier: ctrl, shift, alt, meta or primary.");
            list.Add(m);
        }
        modifiers = list;
        return null;
    }

    /// <summary>A field typed into: its value just after, and whether the text is in an editor over it, not in the field yet.</summary>
    internal sealed record Typed(ElementIdentity Field, string Value, bool InEditor);

    private static ComputerError? ParseChord(string? keys, string os, out KeyChordInput? chord)
    {
        chord = null;
        if (string.IsNullOrWhiteSpace(keys)) return new("invalid_argument", "keys needs a chord, e.g. \"ctrl+s\".");
        var parts = keys.Split('+', StringSplitOptions.TrimEntries);
        // "ctrl++" names the plus key.
        if (keys.EndsWith("++", StringComparison.Ordinal)) parts = [.. parts.Where(p => p.Length > 0), "+"];
        var modifiers = new List<Modifier>();
        Key? key = null;
        foreach (var part in parts)
        {
            switch (KeyInfo.ParseOn(os, part, out var k, out var m, out var candidates))
            {
                case KeyParseResult.Modifier: modifiers.Add(m); break;
                case KeyParseResult.Key when key is null: key = k; break;
                case KeyParseResult.Key: return new("invalid_argument", $"'{keys}' names more than one key; one chord per step.", "Use one keys step per chord.");
                case KeyParseResult.Ambiguous:
                    return new(RefusalInfo.Token(RefusalCode.AmbiguousKey), $"'{part}' could mean {string.Join(" or ", candidates)}.", "Name the key exactly.");
                default:
                    return new(RefusalInfo.Token(RefusalCode.UnsupportedKey), $"'{part}' is not a key name.", "Keys are named like enter, tab, escape, a, f5, left, page_down; modifiers ctrl, shift, alt, meta, primary.");
            }
        }
        if (key is null) return new("invalid_argument", $"'{keys}' holds modifiers only; name a key.", "Keys are not held across steps.");
        chord = new KeyChordInput(modifiers, key.Value);
        return null;
    }

    // ------------------------------------------------------------------ the batch

    /// <summary>One step's outcome and what it touched.</summary>
    private sealed record StepRun(Outcome Outcome, ReadbackProof Proof = ReadbackProof.None, string? Target = null, WindowId? Window = null, string? Matched = null, string? Note = null, ComputerError? Error = null)
    {
        /// <summary>A typed field and its value after typing, whose committed is decided when focus leaves it.</summary>
        public Typed? Typed { get; init; }
    }

    private sealed class Batch(ActHost host, ActRequest request, List<Planned> planned, Deadline deadline)
    {
        /// <summary>
        /// After the last input, before reading what the batch did: how long the app has to start changing, how long it must
        /// then be quiet, and the most that is waited for an app that never is. Within one reaction apps report their changes at
        /// most about 55 ms apart, rarely 90: the reading begins after Quiet and counts when StillQuiet passes in silence too.
        /// LateChange counts from the last input, for one that nothing showed an effect of: menus with an animation come after
        /// up to 330 ms, and some apps bring their toolbars up to date on a timer of 300 ms.
        /// </summary>
        private static readonly TimeSpan FirstChange = TimeSpan.FromMilliseconds(150), Quiet = TimeSpan.FromMilliseconds(75), StillQuiet = TimeSpan.FromMilliseconds(25), SettleLimit = TimeSpan.FromMilliseconds(600), LateChange = TimeSpan.FromMilliseconds(350);

        private readonly RefTable _refs = host.Observed.Refs;
        private readonly HashSet<WindowId> _touched = [];
        /// <summary>Whether a step of this batch sent input.</summary>
        private bool _emitted;
        /// <summary>Windows where a step of this batch proved a change: captures of them taken before the batch are stale.</summary>
        private readonly HashSet<WindowId> _changed = [];
        private WindowId? _current;
        /// <summary>No step or request named the current window yet: it is the one last worked in.</summary>
        private bool _assumed;
        private ChangeFeed? _feed;
        /// <summary>Typed fields whose committed waits for focus to leave them, with their result's index.</summary>
        private readonly List<(int Index, Typed Field)> _pending = [];

        /// <summary>Texts whose formatting is compared at the end: the one with the keyboard, and those the steps aim at.</summary>
        private readonly List<(ElementIdentity Element, IReadOnlyList<TextPiece> Runs)> _formats = [];
        private const int MaxFormats = 4;

        private void Now(WindowId window) => (_current, _assumed) = (window, false);

        public async Task<ActResult> RunAsync(CancellationToken ct)
        {
            if (request.Window is { } start && _refs.TryWindow(start, out var startId)) _current = startId;
            else if (request.Window is null && host.Observed.WorkedIn is { } worked && _refs.TryWindow(worked, out var workedId)) (_current, _assumed) = (workedId, true);
            if (_current is { } c0) _touched.Add(c0);
            // Started before the first input, so a settle wait sees the changes that input causes.
            _feed = await host.Observed.Picture.FeedAsync(ct).ConfigureAwait(false);
            _heard = _feed?.Count ?? 0;
            // Nothing is sent yet, so the two reads do not wait for each other.
            var formats = request.Changes ? LookAtFormatsAsync(ct) : Task.CompletedTask;
            if (planned is [{ Step: ActClick { Target: { } first, Text: null or "" } }, ..] && _refs.TryElement(first, out var aim))
                _around = (aim.Window, host.A11y.ReadTreeAsync(aim.Window, new TreeQuery(), deadline, CancellationToken.None).AsTask());
            var before = await host.A11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
            await formats.ConfigureAwait(false);
            _looked = before;
            _before = before.Windows.Select(w => w.Id).ToHashSet();
            foreach (var w0 in before.Windows) _seen[w0.Id] = w0;
            if (host.Observed.Told.Open is null) host.Observed.Told.SeeAll(before);

            // Something to compare with in a window the model has only seen a picture of, or nothing.
            if (request.Changes && _current is { } unread && host.Observed.Told.Whole(_refs.Window(unread)) is null)
                await ComputerObserver.LookAsync(host.A11y, host.Observed, unread, host.Settings.Observe, deadline, ct).ConfigureAwait(false);

            var results = new List<ActStepResult>();
            int? stoppedAt = null;
            (int Index, DateTimeOffset SentAt)? last = null;
            var saved = false;
            for (var i = 0; i < planned.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = planned[i];
                StepRun run;
                _cell = null;
                if (p.Step is ActFreeStep { Window: { } own } && _refs.TryWindow(own, out var ownId)) Now(ownId);
                // The windows as they are before a step that saves: its mark for unsaved changes may have come with this batch.
                var saves = host.Documents is not null && Saves.IsSave(Os(host.A11y.Platform), p.Step, p.Chord, Label(p.Step));
                var answers = !saves && host.Documents is not null && host.State.SaveAsked is not null && Saves.IsAnswer(p.Step, p.Chord);
                var unsaved = saves || answers ? await host.A11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false) : null;
                var sentAt = DateTimeOffset.UtcNow;
                if (deadline.Expired)
                    run = new(Outcome.Refused(RefusalCode.WaitTimeout, p.Kind, $"The call's {ActRules.MaxBatchMs / 1000} s ran out before this step."));
                else
                    run = await GuardAsync(p, ct).ConfigureAwait(false) ?? await StepAsync(p, ct).ConfigureAwait(false);
                if (run.Window is { } w) { _touched.Add(w); }
                Worked(p.Step, run);
                var o = run.Outcome;
                if (run.Window is { } changed && o.Delivery != Delivery.NotDelivered && o.Effect == ActionEffect.Confirmed) _changed.Add(changed);
                (_focus, _around) = (null, null); // known for the first step only
                if (o.Delivery != Delivery.NotDelivered)
                {
                    _emitted = true;
                    _sent = DateTimeOffset.UtcNow;
                    host.State.LastInput = sentAt;
                    host.Observed.ActedAt = _sent;
                    // Keys and text stay where a click put the keyboard; anything else may move it.
                    if (p.Step is ActClick) host.State.Clicked = run.Window;
                    else if (p.Step is not (ActKeys or ActType) || run.Target is not null) host.State.Clicked = null;
                    last = (i, sentAt);
                    if (unsaved is not null && run.Window is { } document && o.Refusal is null && (saves || Asks(unsaved, document)))
                    {
                        run = await SavedAsync(run, unsaved, document, sentAt, p.Step is ActPress or ActClick or ActConfirm, ct).ConfigureAwait(false);
                        o = run.Outcome;
                        saved = o.Effect == ActionEffect.Confirmed;
                    }
                }
                var stops = ActRules.Stops(o.Delivery, o.Effect, run.Proof) || (o.Refusal is { } refusal && ActRules.Stops(refusal));
                results.Add(View(i, p.Kind, run, stops));
                if (run.Typed is { } typed) _pending.Add((results.Count - 1, typed));
                await ResolveCommitsAsync(results, ct).ConfigureAwait(false);
                if (stops) { stoppedAt = i; break; }
            }

            // The app is still at work when an input returns: its dialog comes or goes a moment later.
            _emitted |= _clickedField | _sentBefore;
            var reacted = _emitted && await SettleAsync(ct).ConfigureAwait(false);
            if (_current is { } ended && !_assumed) host.Observed.WorkedIn = _refs.Window(ended);
            ActWindows windows;
            WindowInventory after;
            IReadOnlyList<WindowChanges>? changes;
            IReadOnlyList<ElementView>? surfaces;
            IReadOnlyList<FormatChange>? formatting;
            bool moved;
            (Task<Evidence<ObservedNode>> On, long Heard)? keyboard = null;
            for (var again = false; ; again = true)
            {
                if (_pending.Count > 0) await ResolveCommitsAsync(results, ct).ConfigureAwait(false);
                var heard = _feed?.Count;
                var still = _emitted ? _feed?.NextAsync(StillQuiet, ct) : null;
                // Read while the windows are listed: in most calls no window opens or closes.
                var ahead = request.Changes ? ReadAhead(ct) : [];
                keyboard = request.Changes && heard is { } by ? (host.A11y.FocusedAsync(Deadline.After(TimeSpan.FromSeconds(1)), ct).AsTask(), by) : null;
                var runs = _emitted ? Task.WhenAll(_formats.Select(f => FormatAsync(f.Element, ct))) : null;
                after = await host.A11y.ListWindowsAsync(deadline.Expired ? Deadline.After(TimeSpan.FromSeconds(2)) : deadline, ct).ConfigureAwait(false);
                if (still is not null && !again)
                {
                    await still.ConfigureAwait(false);
                    if (reacted && _feed!.Count != heard && _feed.LastChange - _sent < SettleLimit) { await SettleAsync(ct).ConfigureAwait(false); continue; }
                }
                windows = Windows(before, after);
                // What answering a dialog did shows in its app's other windows (those the model has read), whichever has focus.
                if (windows.Closed.Count > 0)
                {
                    var open = after.Windows.Select(w => w.Id).ToHashSet();
                    var apps = before.Windows.Where(w => !open.Contains(w.Id)).Select(w => w.ProcessId).ToHashSet();
                    foreach (var w in after.Windows.Where(w => apps.Contains(w.ProcessId))) _touched.Add(w.Id);
                    _touched.IntersectWith(open);
                }
                (changes, surfaces, moved) = request.Changes ? await ChangesAsync(windows.Opened, ahead, ct).ConfigureAwait(false) : (null, null, false);
                formatting = runs is null ? null : Formatting(await runs.ConfigureAwait(false));
                var shown = changes is null || formatting is not null || windows.Opened.Count > 0 || windows.Closed.Count > 0
                    || changes.Any(c => c.Changes is { } d && d.Added.Count + d.Changed.Count + d.Removed.Count > 0);
                if (again || !_emitted || shown || heard is not { } count || !await ChangesLateAsync(count, reacted, ct).ConfigureAwait(false)) break;
            }
            if (!saved && last is { } step && windows.Closed.Count > 0) await AnsweredAsync(results, step.Index, step.SentAt, before, after, ct).ConfigureAwait(false);
            // The batch is done, so an app that does not answer this in time costs only the line.
            var on = keyboard is { } asked ? await asked.On.ConfigureAwait(false) : default(Evidence<ObservedNode>?);
            if (on is { IsKnown: false } || keyboard?.Heard != _feed?.Count) on = null; // it may have moved since
            var now = request.Changes ? await NowReader.ReadAsync(host.A11y, host.Observed, Deadline.After(TimeSpan.FromSeconds(1)), ct, on: on).ConfigureAwait(false) : null;
            var told = host.Observed.Told.Now;
            if (now is not null) host.Observed.Told.Now = now.ToString();
            // Nothing proves what the last input did: say at least whether anything happened after it. The keyboard's place and a
            // cursor in a text are not in the tree: that they are others than the model was told is something that happened too.
            if (request.Changes && last is { } final && results[final.Index] is { } unproven && unproven.Effect == ResultInfo.Token(ActionEffect.Unverifiable))
            {
                // Of a window whose app does not answer only the window itself is known to have the keyboard, which is no change.
                var hung = after.Windows.Any(w => w.Silent && w.Focused.IsTrue());
                // An item of a menu that closed again tells by itself that it was turned on or off.
                if (moved || (unproven.Target is { } itself && _turned.Contains(itself)) || formatting is not null || windows.Opened.Count > 0 || windows.Closed.Count > 0 || (now is not null && told is not null && now.ToString() != told && !hung))
                    results[final.Index] = unproven with { Effect = ResultInfo.Token(ActionEffect.ChangeSeen) };
                else if (planned[final.Index].Step is ActClick { Count: 1 } && now?.On is (var at, true) && at == unproven.Target)
                    results[final.Index] = unproven with { Warning = $"It has the keyboard, as it had before the click. {unproven.Warning}".Trim() };
                else if (changes is not null)
                    results[final.Index] = unproven with { Warning = $"Nothing that can be read changed after it. It may still have happened (some apps show it only after the next input), and sending it again could do it twice: see now, or read the element. {unproven.Warning}".Trim() };
            }
            var result = new ActResult
            {
                Ok = stoppedAt is null,
                Completed = stoppedAt ?? results.Count,
                Total = planned.Count,
                StoppedAt = stoppedAt,
                NotAttempted = planned.Count - results.Count,
                InputEmitted = _emitted,
                Steps = results,
                Windows = windows,
                Changes = changes,
                Surfaces = surfaces,
                Formatting = formatting,
                Now = now,
                Next = stoppedAt is null || results[^1].Error?.Code == RefusalInfo.Token(RefusalCode.UserMessage) ? null : Next(windows),
            };
            return host.Settings.View is { } view ? await ShowAsync(result, view, after, now, ct).ConfigureAwait(false) : result;
        }

        // ------------------------------------------------------------------ what the answer shows by itself

        /// <summary>Keys of the elements worked on, and the last cell.</summary>
        private readonly HashSet<string> _worked = new(StringComparer.Ordinal);
        private (string Table, TableCellAddress At)? _place;
        private readonly HashSet<ProjectionRules.PictureSign> _signs = [];
        /// <summary>Where on the screen the changes are that the answer tells.</summary>
        private readonly List<Rect> _told = [];
        /// <summary>The windows as the changes were read from them, and whether the answer has all of them.</summary>
        private readonly Dictionary<WindowId, (ObservedTree Tree, DateTimeOffset At, bool Whole)> _trees = [];

        private void Worked(ActStep step, StepRun run)
        {
            if (host.Settings.View is null) return;
            if (step is ActElementStep { Cell: { } cell }) _place = (cell.Table, cell.Place);
            foreach (var reference in new[] { run.Target, (step as ActElementStep)?.Cell?.Table, (step as ActDrag)?.To?.Target })
                if (_refs.TryElement(reference, out var id)) _worked.Add(id.Key);
            if (step is ActScroll or ActScrollAt) _signs.Add(ProjectionRules.PictureSign.Scroll);
            if (step is ActClick { At: not null } or ActDrag { Path: not null } or ActHover { At: not null }) _signs.Add(ProjectionRules.PictureSign.Point);
        }

        private async Task<ActResult> ShowAsync(ActResult result, ViewSettings view, WindowInventory after, NowView? now, CancellationToken ct)
        {
            var limit = Deadline.After(host.Settings.Observe.Timeout);
            var window = (after.Windows.FirstOrDefault(w => w.Focused.IsTrue()) ?? after.Windows.FirstOrDefault(w => w.Id == _current) ?? after.Windows.FirstOrDefault())?.Id;
            if (now is not null && _refs.TryElement(now.On.Ref, out var on)) _worked.Add(on.Key);
            // The picture of the window is taken each time: the next is compared with it.
            var shooting = view.Pictures && host.Capture is not null && window is { } w
                ? ComputerCapturer.RunAsync(host.A11y, host.Capture, host.Observed, new CaptureRequest { Window = _refs.Window(w), SettleMs = PictureSettleMs }, host.Settings.Observe.Timeout, ct, host.State.LastInput) : null;
            var ready = window is { } front && _trees.TryGetValue(front, out var read) ? read : default;
            var (text, tree) = await AutomaticView.ComposeAsync(host.A11y, host.Observed,
                new ViewAfter(window, _worked, _place, ready.Tree is null ? null : (ready.Tree, ready.At), ready.Whole), after, shooting is null ? host.Settings.Observe : host.Settings.Observe with { Picture = AutomaticView.ShotOf(shooting) }, limit, ct).ConfigureAwait(false);
            result = WithoutAbsent(result, view.Offered) with { View = text };
            if (window is { } shown) host.Observed.WorkedIn = _refs.Window(shown);
            if (shooting is null || await shooting.ConfigureAwait(false) is not { Ok: true, Shot: { } shot, Capture: { } capture } picture || !_emitted) return result;
            if (result.Windows is { Closed.Count: > 0 }) _signs.Add(ProjectionRules.PictureSign.WindowClosed);
            if (result.Windows is { Opened.Count: > 0 }) _signs.Add(ProjectionRules.PictureSign.WindowOpened);
            if (tree is not null && AutomaticView.Unread(tree)) _signs.Add(ProjectionRules.PictureSign.Unread);
            return AutomaticView.NeedsPicture(_signs, shot, tree, _told)
                ? result with { Picture = picture, Screenshot = $"{capture.Id} of {capture.Of.Window}, {capture.Width}x{capture.Height}" } : result;
        }

        /// <summary>The batch has settled already: this is for what is still being drawn.</summary>
        private const int PictureSettleMs = 200;

        /// <summary>The windows as last looked at, and how much had been heard of the desktop by then.</summary>
        private WindowInventory? _looked;
        private long _heard;
        /// <summary>What had the keyboard before the first step, and how much had been heard when that was asked.</summary>
        private (Evidence<ObservedNode> On, long Heard)? _focus;
        /// <summary>The window the first step clicks in, read while the rest is prepared.</summary>
        private (WindowId Window, Task<ObservedTree> Tree)? _around;
        /// <summary>When the last input had been sent.</summary>
        private DateTimeOffset _sent;
        /// <summary>The windows that were open when the batch began, and every window as last listed, closed ones too.</summary>
        private HashSet<WindowId> _before = [];
        private readonly Dictionary<WindowId, WindowInfo> _seen = [];
        /// <summary>The window that stopped the batch: opened, for the model, whenever that was.</summary>
        private WindowId? _unknown;
        /// <summary>The last capture made to place the pointer.</summary>
        private CapturedImage? _shot;

        /// <summary>
        /// Before a step (physical-vocabulary.yaml <c>act.guard</c>): why it is not sent, or null. The user's message comes
        /// first; then a window of the step's app that no result named yet, in front, that the step does not aim into.
        /// </summary>
        private async Task<StepRun?> GuardAsync(Planned p, CancellationToken ct)
        {
            if (host.UserWaiting?.Invoke() == true)
                return new(Outcome.Refused(RefusalCode.UserMessage, p.Kind, "The user sent a message while this ran; nothing of this step was sent. It comes with this result: read it before going on."));
            if (ActRules.PassesNewWindow(p.Kind) || AimedInto(p) is not { } aimed) return null;
            var looked = await LookedAsync(ct).ConfigureAwait(false);
            if (looked.Windows.All(w => w.Id != aimed))
            {
                if (NamesNoWindow(p) && Behind(aimed, looked) is { } behind) Now(behind);
                return null;
            }
            if (Unknown(aimed, looked) is not { } front || (SearchesAnywhere(p) && OpenedHere(front.Id))) return null;
            _unknown = front.Id;
            return new(Outcome.Refused(RefusalCode.WindowOpened, p.Kind,
                $"{_refs.Window(front.Id)} \"{(front.Title.IsKnown ? ComputerObserver.Clip(front.Title.Value ?? "") : "")}\" opened in front of {_refs.Window(aimed)}, which this step is for; nothing of it was sent. " +
                "Deal with that window first, or send the step again to go on without it."), Window: front.Id);
        }

        /// <summary>The windows as they are now, listed again only when something was heard since the last look.</summary>
        private async Task<WindowInventory> LookedAsync(CancellationToken ct)
        {
            // Counted before the look: what comes while it lasts is looked at before the next step.
            var heard = _feed?.Count;
            if (_looked is null || heard is null || heard != _heard)
            {
                _looked = await host.A11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
                foreach (var w in _looked.Windows) _seen[w.Id] = w;
            }
            _heard = heard ?? 0;
            return _looked;
        }

        /// <summary>A window in front that no result named yet, of the app of <paramref name="window"/>.</summary>
        private WindowInfo? Unknown(WindowId window, WindowInventory looked) =>
            looked.Windows.FirstOrDefault(w => w.Focused.IsTrue() && w.Id != window && !_refs.Knows(w.Id) && SameApp(w, window));

        private bool SameApp(WindowInfo w, WindowId window) => _seen.TryGetValue(window, out var own)
            && (w.ProcessId == own.ProcessId || (w.App.IsKnown && own.App.IsKnown && w.App.Value == own.App.Value));

        private bool OpenedHere(WindowId window) => _emitted && !_before.Contains(window);

        /// <summary>Where a batch goes on whose window closed (physical-vocabulary.yaml <c>act.closed_window</c>); null while the window is there.</summary>
        private WindowId? Behind(WindowId closed, WindowInventory looked) => looked.Complete && looked.Windows.All(w => w.Id != closed)
            ? looked.Windows.FirstOrDefault(w => w.Focused.IsTrue() && _refs.Knows(w.Id) && SameApp(w, closed))?.Id : null;

        /// <summary>Whether a step goes to the batch's current window, whichever that is. A window step is not one: what it closes is never another window.</summary>
        private static bool NamesNoWindow(Planned p) => p.Pointer is null && p.Step switch
        {
            ActFreeStep { Window: not null } or ActElementStep { Target: not null } or ActElementStep { Cell: not null } => false,
            ActElementStep => p.Query?.WindowRef is null,
            _ => false,
        };

        private static bool SearchesAnywhere(Planned p) => p.Query is not null && NamesNoWindow(p);

        /// <summary>The window a step is for, as far as its shape says; null when it names none.</summary>
        private WindowId? AimedInto(Planned p) => p.Step switch
        {
            ActElementStep { Target: { } target } => _refs.TryElement(target, out var element) ? element.Window : null,
            ActElementStep { Cell.Table: { } table } => _refs.TryElement(table, out var element) ? element.Window : null,
            ActElementStep when p.Query?.WindowRef is { } named => _refs.TryWindow(named, out var window) ? window : null,
            ActWindowStep { Window: { } named } => _refs.TryWindow(named, out var window) ? window : null,
            _ when p.Pointer is { } pointer => host.Capture!.Ledger.WindowOf(CaptureOf(pointer)) ?? _current,
            _ => _current,
        };

        private static string CaptureOf(InputRequest pointer) => pointer switch
        {
            ClickInput c => c.Point.CaptureId,
            ScrollInput s => s.Point.CaptureId,
            HoverInput h => h.Point.CaptureId,
            DragInput d => d.Path[0].CaptureId,
            _ => throw new InvalidOperationException(pointer.GetType().Name),
        };

        private async Task<StepRun> StepAsync(Planned p, CancellationToken ct)
        {
            var selected = host.State.Selected;
            if (p.Step is not ActWait) host.State.Selected = null;
            switch (p.Step)
            {
                case ActType t: return await TypeAsync(t, p, ct).ConfigureAwait(false);
                case ActKeys k: return await KeysAsync(k, p, selected, ct).ConfigureAwait(false);
                case ActClick or ActScrollAt or ActDrag or ActHover: return await (p.Pointer is null ? AimedPointerAsync((ActElementStep)p.Step, p, ct) : PointerAsync(p)).ConfigureAwait(false);
                case ActSelectText s:
                {
                    var (live, id, fail) = await TargetAsync(s, p, "selectText", ct).ConfigureAwait(false);
                    if (fail is not null) return fail;
                    var o = await TextOperations.SelectAsync(host.A11y, live!, s.Text, deadline, CancellationToken.None).ConfigureAwait(false);
                    if (o.Refusal == RefusalCode.ActionUnsupported) o = await TextByKeysAsync(live!, id!, s.Text, 0, o).ConfigureAwait(false);
                    return new(o, ReadbackProof.None, _refs.Element(id!), id!.Window);
                }
                case ActSelectRange s: return await RangeAsync(s, p, ct).ConfigureAwait(false);
                case ActSetCaret s:
                {
                    var (live, id, fail) = await TargetAsync(s, p, "setCaret", ct).ConfigureAwait(false);
                    if (fail is not null) return fail;
                    var o = await TextOperations.SetCaretAsync(host.A11y, live!, s.Offset, deadline, CancellationToken.None).ConfigureAwait(false);
                    if (o.Refusal == RefusalCode.ActionUnsupported) o = await TextByKeysAsync(live!, id!, null, s.Offset, o).ConfigureAwait(false);
                    return new(o, ReadbackProof.None, _refs.Element(id!), id!.Window);
                }
                case ActMenu menu: return await MenuAsync(menu, p, ct).ConfigureAwait(false);
                case ActElementStep e: return await SemanticAsync(e, p, ct).ConfigureAwait(false);
                case ActWindowStep w: return await WindowAsync(w, p).ConfigureAwait(false);
                case ActOpen open: return await OpenAsync(open).ConfigureAwait(false);
                case ActSetClipboard clip:
                {
                    var o = await ClipboardOperations.WriteAsync(System(), host.Windows, clip.Text, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                    return new(o, ReadbackProof.ValueEquals);
                }
                case ActWait wait: return await WaitAsync(wait, ct).ConfigureAwait(false);
                default:
                    return new(Outcome.Refused(RefusalCode.ActionUnsupported, p.Kind, $"{p.Kind} is not a step this harness runs."));
            }
        }

        /// <summary>Text the app did not let be selected, or a caret it did not let be put, reached with arrow keys; as refused when that is no way either.</summary>
        private async Task<Outcome> TextByKeysAsync(LiveElement live, ElementIdentity id, string? piece, int offset, Outcome refused)
        {
            if (host.Input is null || !(await host.A11y.TextAsync(live, TextOperation.ReadCaret, default, deadline, CancellationToken.None).ConfigureAwait(false)).IsKnown) return refused;
            var all = await TextOperations.ReadAllAsync(host.A11y, live, deadline, CancellationToken.None).ConfigureAwait(false);
            if (!all.IsKnown) return refused;
            var (start, length) = piece is null ? (offset, 0) : (TextUnits.CodePointIndex(all.Value!, all.Value!.IndexOf(piece, StringComparison.Ordinal)), TextUnits.CodePoints(piece));
            if (await FocusFirstAsync(live, id, refused.Route).ConfigureAwait(false) is { } unfocused) return unfocused.Outcome;
            return await new TextKeys(host.A11y, host.Input, live, all.Value!, host.Settings.Allowed, deadline).RunAsync(start, length).ConfigureAwait(false)
                ?? refused with { Hint = $"{refused.Hint} It is too far for arrow keys; click near it first.".Trim() };
        }

        /// <summary>An element's menu, opened as a person does where its app has no action for it (physical-vocabulary.yaml <c>act.show_menu_instead</c>).</summary>
        private async Task<Outcome> ShowMenuByHandAsync(LiveElement live, ElementIdentity id, Outcome refused, CancellationToken ct)
        {
            if (await Choices.NodeAsync(host.A11y, id, deadline, ct).ConfigureAwait(false) is not { } node || node.States.Present.Contains(State.Disabled)) return refused;
            var press = ActRules.ShowMenuPressRoles.Contains(node.Role.Role);
            if (press && await host.A11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Press), deadline, CancellationToken.None).ConfigureAwait(false) is { Refusal: not RefusalCode.ActionUnsupported } pressed) return pressed;
            if (host.Input is null || host.Capture is null) return refused;
            var (point, nowhere, _) = await PointAsync(live, null, Spot.Middle, ct).ConfigureAwait(false);
            return point is null ? nowhere! : await host.Input.SendAsync(new ClickInput(point, press ? PointerButton.Left : PointerButton.Right), id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Gives the item the last step selected the keyboard, for keys that name no element (physical-vocabulary.yaml
        /// <c>act.selected_item</c>). What the result says when that failed; null when the keys go where they are meant.
        /// </summary>
        private async Task<string?> ToSelectedAsync(ElementIdentity item, WindowId window, CancellationToken ct)
        {
            if (item.Window != window || await Choices.NodeAsync(host.A11y, item, deadline, ct).ConfigureAwait(false) is not { } node
                || !ActRules.FocusClickSelectedRoles.Contains(node.Role.Role) || !node.States.Present.Contains(State.Selected) || node.States.Present.Contains(State.Focused)) return null;
            var held = await host.A11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
            if (!held.IsKnown || held.Value!.Identity is not { IsWindowOnly: false } on || on.Window != window || on.Key == item.Key) return null;
            var nodes = (await host.A11y.ReadTreeAsync(window, new TreeQuery(), deadline, ct).ConfigureAwait(false)).Nodes;
            int Find(ElementIdentity id) => Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == id.Key, -1);
            bool Under(int i, int above) { for (int? p = i; p is { } k && k >= 0; p = nodes[k].Parent) if (k == above) return true; return false; }
            // What is not in the walk cannot be shown to be elsewhere; and of several selected items a click would leave one.
            if (Find(item) is not (>= 0 and var at) || Find(on) is not (>= 0 and var has) || Under(at, has) || Under(has, at)
                || nodes.Any(n => n.Parent == nodes[at].Parent && n.Index != at && n.States.Present.Contains(State.Selected))) return null;
            return await host.A11y.ResolveAsync(item, deadline, ct).ConfigureAwait(false) is { IsKnown: true } live && await FocusFirstAsync(live.Value!, item, "keys").ConfigureAwait(false) is null
                ? null : $"The keyboard is not in the selected {_refs.Element(item)}: the keys went to {_refs.Element(on)}.";
        }

        /// <summary>The label a step names its button or menu item by, or the one its ref was issued with.</summary>
        private string? Label(ActStep step) => step switch
        {
            ActElementStep { Find.Name: { } name } => name,
            ActElementStep { Target: { } target } when _refs.LookUp(target, out var id) == RefLookup.Found => id.Fields.GetValueOrDefault("name"),
            _ => null,
        };

        /// <summary>The window is one its app opened when a save was asked for.</summary>
        private bool Asks(WindowInventory windows, WindowId window) =>
            host.State.SaveAsked is { } asked && (asked.Within is { } within ? within == window : !asked.Before.Contains(window)) && windows.Windows.Any(w => w.Id == window && w.ProcessId == asked.ProcessId);

        private async Task<StepRun> SavedAsync(StepRun run, WindowInventory before, WindowId window, DateTimeOffset sentAt, bool press, CancellationToken ct)
        {
            var question = Asks(before, window) ? host.State.SaveAsked : null;
            var save = await Saves.AfterAsync(host.Documents!, host.A11y, before, window, sentAt, press, question, deadline, ct).ConfigureAwait(false);
            if (save.Asked == Saves.Asked.Nothing) host.State.SaveAsked = null;
            else if (question is null && before.Windows.FirstOrDefault(w => w.Id == window) is { } app)
                host.State.SaveAsked = new(app.ProcessId, before.Windows.Select(w => w.Id).ToHashSet(), save.Asked == Saves.Asked.InTheDocuments ? window : null);
            if (save.Confirmed is { } proof) return run with { Outcome = Proven(run.Outcome, proof) };
            return save.Note is null ? run : run with { Note = $"{save.Note} {run.Note}".Trim() };
        }

        private static Outcome Proven(Outcome o, EvidenceItem proof) =>
            o with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [.. o.Evidence, proof], Hint = null };

        /// <summary>A dialog closed in this batch: when that wrote the document its app now shows, the last step says so, whatever its label.</summary>
        private async Task AnsweredAsync(List<ActStepResult> results, int index, DateTimeOffset sentAt, WindowInventory before, WindowInventory after, CancellationToken ct)
        {
            if (host.Documents is null) return;
            var open = after.Windows.Select(w => w.Id).ToHashSet();
            var budget = deadline.Expired ? Deadline.After(TimeSpan.FromSeconds(1)) : deadline;
            foreach (var app in before.Windows.Where(w => !open.Contains(w.Id)).Select(w => w.ProcessId).Distinct().Where(p => after.Windows.Any(w => w.ProcessId == p)))
                if (await Saves.AnsweredAsync(host.Documents, before, after, app, sentAt, budget, ct).ConfigureAwait(false) is { } proof)
                {
                    results[index] = results[index] with { Evidence = [.. results[index].Evidence ?? [], new EvidenceView(proof.Kind, proof.Detail)] };
                    return;
                }
        }

        private async Task<StepRun> SemanticAsync(ActElementStep step, Planned p, CancellationToken ct)
        {
            var action = p.Action!.Value;
            var route = AccessibleActionInfo.Token(action);
            var (live, id, fail) = await TargetAsync(step, p, route, ct).ConfigureAwait(false);
            if (fail is not null) return fail;
            if (await EndOtherEditAsync(step, id!, route).ConfigureAwait(false) is { } editing) return editing;
            Outcome outcome;
            var described = step is ActSelect { Option: not null } or ActSetValue ? await Choices.NodeAsync(host.A11y, id!, deadline, ct).ConfigureAwait(false) : null;
            if (step is ActSelect { Option: { } option })
            {
                outcome = described is null ? Outcome.Refused(RefusalCode.StaleElement, route, "The element could not be read again; observe again.")
                    : ChoiceRules.OptionRoles.Contains(described.Role.Role) && described.Name.ValueOr("").Trim() == option.Trim()
                    ? await SelectItselfAsync(live!, id!, ct).ConfigureAwait(false) // the option itself was the target
                    : await Choices.SelectAsync(host.A11y, host.Input, live!, described, option, host.Settings.Allowed, deadline, ct).ConfigureAwait(false);
            }
            else if (step is ActSetValue { Value: var iso } && described?.Role.Role != Role.SpinButton && DateFields.Parse(iso) is { } when
                && await DateAsync(id!, iso, when, ct).ConfigureAwait(false) is { } dated)
                outcome = dated;
            else if (step is ActScroll scroll)
            {
                outcome = await ScrollAsync(live!, scroll).ConfigureAwait(false);
                if (outcome.Refusal == RefusalCode.ActionUnsupported) return await ScrollOtherwiseAsync(live!, id!, scroll, outcome, ct).ConfigureAwait(false);
            }
            else
            {
                var value = step is ActSetValue set ? set.Value : null;
                outcome = await host.A11y.PerformAsync(live!, new AccessibleActionRequest(action, value), deadline, CancellationToken.None).ConfigureAwait(false);
            }
            if (outcome.Refusal == RefusalCode.NeedsClick) outcome = await ClickInsteadAsync(live!, id!, action, outcome).ConfigureAwait(false);
            // A box that can not be turned over through accessibility and does not say whether it is on.
            if (outcome.Refusal == RefusalCode.ActionUnsupported && step is ActPress or ActToggle or ActCheck or ActUncheck
                && await Choices.NodeAsync(host.A11y, id!, deadline, ct).ConfigureAwait(false) is { Role.Role: Role.Checkbox } untold && untold.States.Unknown.Contains(State.Checked))
            {
                _signs.Add(ProjectionRules.PictureSign.Unsaid);
                return new(step is ActCheck or ActUncheck
                    ? outcome with { Hint = "The app does not say whether this box is on, so it can not be made on or off; nothing sent. Toggle it, and see in a picture what it became." }
                    : await ClickBoxAsync(id!, outcome).ConfigureAwait(false), ReadbackProof.None, _refs.Element(id!), id!.Window);
            }
            // The words of a row were named: what is ticked is the row's box.
            if (outcome.Refusal == RefusalCode.ActionUnsupported && step is ActToggle or ActCheck or ActUncheck && await RowBoxAsync(id!, ct).ConfigureAwait(false) is { } box)
            {
                ActElementStep on = step switch { ActToggle => new ActToggle { Target = box }, ActCheck => new ActCheck { Target = box }, _ => new ActUncheck { Target = box } };
                var run = await SemanticAsync(on, p with { Step = on, Query = null }, ct).ConfigureAwait(false);
                return run with { Note = $"Done on the box of this row. {run.Note}".Trim() };
            }
            // The element itself does not say it has the keyboard: it gave it to the field in it.
            if (step is ActFocus && outcome.Effect == ActionEffect.SuspectedNoop && await FieldInAsync(id!, wait: false).ConfigureAwait(false) is { } within)
                (outcome, id) = (outcome with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [new("state_readback", "the field in it has the keyboard")], Hint = null }, within);
            if (step is ActConfirm && outcome.Refusal == RefusalCode.ActionUnsupported)
            {
                if (await Choices.NodeAsync(host.A11y, id!, deadline, ct).ConfigureAwait(false) is { } confirmed && ActRules.ConfirmPressRoles.Contains(confirmed.Role.Role))
                {
                    var press = new ActPress { Target = _refs.Element(id!) };
                    return await SemanticAsync(press, p with { Step = press, Action = AccessibleAction.Press, Query = null }, ct).ConfigureAwait(false);
                }
                if (host.Input is { } keyboard)
                    return await FocusFirstAsync(live!, id!, route).ConfigureAwait(false)
                        ?? new(await keyboard.SendAsync(new KeyChordInput([], Key.Enter) { Field = id }, id!.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false),
                            ReadbackProof.None, _refs.Element(id!), id!.Window);
            }
            if (step is ActShowMenu && outcome.Refusal == RefusalCode.ActionUnsupported) outcome = await ShowMenuByHandAsync(live!, id!, outcome, ct).ConfigureAwait(false);
            // What the element has no accessibility action for, done as a person does it.
            if (outcome.Refusal == RefusalCode.ActionUnsupported && host.Input is { } input)
            {
                if (step is ActPress && host.Capture is not null)
                {
                    var (point, _, _) = await PointAsync(live!, null, Spot.Middle, ct).ConfigureAwait(false);
                    if (point is not null) outcome = await input.SendAsync(new ClickInput(point), id!.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                }
                else if (step is ActCancel)
                    outcome = await input.SendAsync(new KeyChordInput([], Key.Escape) { Field = id }, id!.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                else if (step is ActSelect { Option: null } && await Choices.NodeAsync(host.A11y, id!, deadline, ct).ConfigureAwait(false) is { Role.Role: Role.Radio })
                    outcome = await host.A11y.PerformAsync(live!, new AccessibleActionRequest(AccessibleAction.Check), deadline, CancellationToken.None).ConfigureAwait(false);
            }
            if (step is ActSelect { Option: null } && outcome.Refusal == RefusalCode.ActionUnsupported)
                outcome = await SelectWithKeysAsync(id!, outcome, ct).ConfigureAwait(false);
            if (step is ActSetValue wanted && described is not null && outcome.Route != DateFields.Route)
                outcome = await SetOtherwiseAsync(live!, described, wanted.Value, outcome, ct).ConfigureAwait(false);
            if (outcome.Refusal == RefusalCode.ElementDisabled && await ReasonAsync(live!, ct).ConfigureAwait(false) is { } reason)
                outcome = outcome with { Hint = $"The element is disabled; nothing sent. The app says about it: \"{reason}\". If that rules out what was asked, stop and say so." };
            // set_value ends the edit with the field's own gesture and proves the app took the value.
            if (step is ActSetValue setValue && outcome.Committed is null)
                outcome = await Commits.AfterSetValueAsync(host.A11y, host.Input, live!, setValue.Value, outcome,
                    host.Settings.Allowed, deadline, ct).ConfigureAwait(false);
            if (step is ActSelect { Option: null } && outcome.Effect == ActionEffect.Confirmed) host.State.Selected = id;
            // check and uncheck are composites: proven by "on" flipping.
            var proof = ActionReadback.For(action)?.Proof ?? ReadbackProof.StateFlips;
            return new(outcome, proof, _refs.Element(id!), id!.Window);
        }

        private async Task<Outcome> ScrollAsync(LiveElement live, ActScroll scroll)
        {
            Outcome outcome = null!;
            for (var n = 0; n < scroll.Amount; n++)
            {
                outcome = await host.A11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Scroll, scroll.Direction), deadline, CancellationToken.None).ConfigureAwait(false);
                if (outcome.Effect is not (ActionEffect.Confirmed or ActionEffect.Unverifiable)) break;
            }
            return outcome;
        }

        /// <summary>
        /// Scrolls what holds an element, or turns the wheel over it, where its app has no scrolling for it
        /// (physical-vocabulary.yaml <c>act.scroll_instead</c>).
        /// </summary>
        private async Task<StepRun> ScrollOtherwiseAsync(LiveElement live, ElementIdentity id, ActScroll scroll, Outcome refused, CancellationToken ct)
        {
            StepRun Ran(Outcome o, string? note = null) => new(o, ReadbackProof.ScrollPositionChanges, _refs.Element(id), id.Window) { Note = note };
            async Task<IReadOnlyList<ObservedNode>> ReadAsync() => (await host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, CancellationToken.None).ConfigureAwait(false)).Nodes;

            var nodes = await ReadAsync().ConfigureAwait(false);
            var at = Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == id.Key, -1);
            int? around = at;
            while (around is { } k && k >= 0 && !ActRules.ScrollHolderRoles.Contains(nodes[k].Role.Role)) around = nodes[k].Parent;
            if (around is not (>= 0 and var held)) return Ran(refused);
            var holder = nodes[held];
            if (held != at && await host.A11y.ResolveAsync(holder.Identity, deadline, ct).ConfigureAwait(false) is { IsKnown: true } found
                && await ScrollAsync(found.Value!, scroll).ConfigureAwait(false) is { Refusal: not RefusalCode.ActionUnsupported } scrolled)
                return Ran(scrolled, $"It does not scroll by itself: {_refs.Element(holder.Identity)}, which it is in, was scrolled.");

            if (host.Input is null || host.Capture is null || !holder.Bounds.IsKnown) return Ran(refused);
            var shown = await ShownAsync(id).ConfigureAwait(false);
            if (shown.Point is not var (x, y)) return Ran(refused with { Hint = $"{_refs.Element(id)} {shown.Why}." });
            if (nodes.FirstOrDefault(n => ActRules.NeverWheelRoles.Contains(n.Role.Role) && Shown(n) && Holds(n.Bounds.Value, x, y)) is { } changes)
                return Ran(refused with { Hint = $"The wheel would change {_refs.Element(changes.Identity)}, which is in the middle of it." });
            var (point, nowhere, _) = await PointAsync(live, null, Spot.Middle, ct).ConfigureAwait(false);
            if (point is null) return Ran(nowhere!);

            var across = scroll.Direction is "left" or "right";
            var view = holder.Bounds.Value;
            var page = Math.Max(1, (int)Math.Round((across ? view.Width : view.Height) / ActRules.WheelNotchPx));
            var notches = Math.Min(PointerPlan.MaxNotches, page * scroll.Amount) * (scroll.Direction is "down" or "right" ? 1 : -1);
            var before = Places(nodes, held);
            var sent = await host.Input.SendAsync(new ScrollInput(point, across ? notches : 0, across ? 0 : notches), id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (sent.Delivery == Delivery.NotDelivered || before.Count == 0) return Ran(sent);

            var until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(ActRules.WheelSettleMs);
            for (var tries = 0; !deadline.Expired; tries++)
            {
                await Task.Delay(Readback.Pause(tries), CancellationToken.None).ConfigureAwait(false);
                nodes = await ReadAsync().ConfigureAwait(false);
                held = Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == holder.Identity.Key, -1);
                if (held < 0) return Ran(sent);
                var now = Places(nodes, held);
                if (now.Count != before.Count || now.Any(p => !before.TryGetValue(p.Key, out var was) || was != p.Value))
                    return Ran(sent with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [new("scroll_readback", "what it holds moved")], Hint = null });
                if (Readback.Over(until, tries)) break;
            }
            bool In(Rect b, Rect of) => b.X >= of.X && b.Y >= of.Y && b.X + b.Width <= of.X + of.Width && b.Y + b.Height <= of.Y + of.Height;
            var all = nodes[0].Bounds.IsKnown && In(view, nodes[0].Bounds.Value) && before.Values.All(b => In(b, view));
            return Ran(sent with
            {
                Effect = ActionEffect.SuspectedNoop,
                Hint = all ? $"Nothing moved: all {before.Count} elements it lists are on the screen already. Take the one you want by its ref or name." : $"Nothing in it moved: it may be as far {scroll.Direction} as it goes.",
            });
        }

        /// <summary>Where the elements right under one are.</summary>
        private static Dictionary<string, Rect> Places(IReadOnlyList<ObservedNode> nodes, int held)
        {
            Dictionary<string, Rect> places = [];
            foreach (var n in nodes)
                if (n.Parent == held && n.Bounds is { IsKnown: true, Value: { Width: > 0, Height: > 0 } b }) places[n.Identity.Key] = b;
            return places;
        }

        private static bool Holds(Rect b, double x, double y) => x >= b.X && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height;

        private async Task<Outcome> SelectItselfAsync(LiveElement live, ElementIdentity id, CancellationToken ct)
        {
            var o = await host.A11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Select), deadline, CancellationToken.None).ConfigureAwait(false);
            return o.Refusal == RefusalCode.ActionUnsupported ? await SelectWithKeysAsync(id, o, ct).ConfigureAwait(false) : o;
        }

        private async Task<Outcome> SelectWithKeysAsync(ElementIdentity id, Outcome refused, CancellationToken ct)
        {
            if (host.Input is { } input && await DropdownKeys.SelectAsync(host.A11y, input, id, host.Settings.Allowed, deadline, ct).ConfigureAwait(false) is { } keyed) return keyed;
            return await Choices.NodeAsync(host.A11y, id, deadline, ct).ConfigureAwait(false) is { } node && Choices.IsDropdown(node)
                ? refused with { Hint = "This is the dropdown itself: give the option's name in option." } : refused;
        }

        /// <summary>
        /// What a set_value that accessibility did not carry out still can be: a number typed into a number part, an option
        /// of a dropdown. Else the refusal says which way works.
        /// </summary>
        private async Task<Outcome> SetOtherwiseAsync(LiveElement live, ObservedNode field, string value, Outcome set, CancellationToken ct)
        {
            var unsupported = set.Refusal == RefusalCode.ActionUnsupported;
            if (field.Role.Role == Role.SpinButton && (unsupported || set.Effect == ActionEffect.SuspectedNoop) && value.Length > 0 && host.Input is not null)
            {
                var typed = await TypeNumberAsync(field.Identity, value).ConfigureAwait(false);
                return typed.Effect == ActionEffect.Refused ? set with { Hint = $"{set.Hint} Typing it was refused too: {typed.Hint}".Trim() } : typed;
            }
            if (!unsupported) return set;
            if (Choices.IsDropdown(field)) return await Choices.SelectAsync(host.A11y, host.Input, live, field, value, host.Settings.Allowed, deadline, ct).ConfigureAwait(false);
            return await DateSlotsAsync(field.Identity, ct).ConfigureAwait(false) is not null
                ? set with { Hint = $"This is a date or time field. {DateFields.Format}" }
                : set with { Hint = $"{set.Hint} If it is a text field that can be edited, type into it with mode replace.".Trim() };
        }

        /// <summary>The parts of a date or time field; null when the element is none, or its parts do not say what they are.</summary>
        private async Task<List<DateFields.Slot>?> DateSlotsAsync(ElementIdentity field, CancellationToken ct) =>
            DateFields.Read(await DatePartsAsync(field, ct).ConfigureAwait(false));

        private async Task<List<(ObservedNode Node, string? Range)>> DatePartsAsync(ElementIdentity field, CancellationToken ct)
        {
            var parts = new List<(ObservedNode Node, string? Range)>();
            foreach (var node in await DateFields.PartsAsync(host.A11y, field, deadline, ct).ConfigureAwait(false))
            {
                if (!node.Properties.TryGetValue(Property.Range, out var range) || !range.IsKnown)
                    range = await host.A11y.ResolveAsync(node.Identity, deadline, ct).ConfigureAwait(false) is { IsKnown: true } live
                        ? (await host.A11y.ReadPropertiesAsync(live.Value!, [Property.Range], deadline, ct).ConfigureAwait(false))[Property.Range] : Evidence<string>.Absent();
                parts.Add((node, range.IsKnown ? range.Value : null));
            }
            return parts;
        }

        /// <summary>Sets a date or time field part by part; null when the element is no such field.</summary>
        private async Task<Outcome?> DateAsync(ElementIdentity field, string value, DateFields.When when, CancellationToken ct)
        {
            var parts = await DatePartsAsync(field, ct).ConfigureAwait(false);
            async Task<Outcome> PressAsync(ElementIdentity part, Key key)
            {
                var (_, unfocused) = await FocusedPartAsync(part).ConfigureAwait(false);
                return unfocused ?? await host.Input!.SendAsync(new KeyChordInput([], key) { Field = part }, part.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            }
            var slots = DateFields.Read(parts);
            var asked = false;
            if (slots is null && host.Input is not null && DateFields.CanAsk(parts, when))
            {
                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Node.Role.Role != Role.SpinButton) continue;
                    var (range, refused) = await DateFields.AskAsync(host.A11y, parts[i].Node.Identity, PressAsync, deadline, ct).ConfigureAwait(false);
                    if (refused is not null) return asked ? refused with { Delivery = Delivery.DeliveredUnverified } : refused;
                    parts[i] = (parts[i].Node, range);
                    asked = true;
                }
                slots = DateFields.Read(parts);
                if (slots is null)
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, DateFields.Route, [new("value_readback", string.Join(", ", parts.Select(p => p.Range)))],
                        Hint: "The parts of this field could not be told apart, and looking changed what they show; set each part by itself.");
            }
            if (slots is null) return null;
            if (DateFields.Plan(slots, when, out var why) is not { } plan)
                return asked
                    ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, DateFields.Route, [], Hint: $"{value} does not fit: {why}; not set, but looking changed what the parts show. {DateFields.Format}")
                    : Outcome.Refused(RefusalCode.ActionUnsupported, DateFields.Route, $"{value} does not fit: {why}; nothing typed. {DateFields.Format}");
            if (host.Input is null) return Outcome.Refused(RefusalCode.ActionUnsupported, DateFields.Route, "This desktop's helper offers no input backend.");
            return await DateFields.SetAsync(host.A11y, plan, value.Trim(), async (part, digits) =>
            {
                // A part replaces its number itself as digits arrive.
                var (live, unfocused) = await FocusedPartAsync(part).ConfigureAwait(false);
                return unfocused ?? await TextTyping.TypeAsync(host.Input, host.A11y, live!, part.Window, digits, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            }, PressAsync, deadline, ct).ConfigureAwait(false);
        }

        private async Task<(LiveElement? Live, Outcome? Refused)> FocusedPartAsync(ElementIdentity part)
        {
            var live = await host.A11y.ResolveAsync(part, deadline, CancellationToken.None).ConfigureAwait(false);
            if (!live.IsKnown) return (null, Outcome.Refused(RefusalCode.StaleElement, DateFields.Route, $"A part of the field could not be found again ({live.Reason})."));
            return await FocusFirstAsync(live.Value!, part, DateFields.Route).ConfigureAwait(false) is { } unfocused ? (null, unfocused.Outcome) : (live.Value, null);
        }

        /// <summary>
        /// Types a number into a number field. One whose text can be emptied is replaced; a part of a date can not, and
        /// replaces its number itself as digits arrive.
        /// </summary>
        private async Task<Outcome> TypeNumberAsync(ElementIdentity part, string number)
        {
            var (live, refused) = await FocusedPartAsync(part).ConfigureAwait(false);
            if (refused is not null) return refused;
            var o = await TextTyping.TypeAsync(host.Input!, host.A11y, live!, part.Window, number, host.Settings.Allowed, deadline, CancellationToken.None, TypingMode.Replace).ConfigureAwait(false);
            if (o is { Refusal: RefusalCode.ActionUnsupported, Delivery: Delivery.NotDelivered })
                o = await TextTyping.TypeAsync(host.Input!, host.A11y, live!, part.Window, number, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            return o with { Committed = o.Committed ?? CommitState.Unproven };
        }

        /// <summary>What the app itself says about an element (its tooltip or description): often why it is disabled.</summary>
        private async Task<string?> ReasonAsync(LiveElement live, CancellationToken ct)
        {
            var read = await host.A11y.ReadPropertiesAsync(live, [Property.Help, Property.Description], deadline, ct).ConfigureAwait(false);
            foreach (var p in new[] { Property.Help, Property.Description })
                if (read.TryGetValue(p, out var v) && v.IsKnown && !string.IsNullOrWhiteSpace(v.Value)) return TextUnits.Slice(v.Value, 0, 200);
            return null;
        }

        private async Task<StepRun> TypeAsync(ActType step, Planned p, CancellationToken ct)
        {
            if (host.Input is null) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "type", "This desktop's helper offers no input backend."));
            LiveElement live;
            ElementIdentity id;
            if (step.IsAimed())
            {
                var (l, i, fail) = await TargetAsync(step, p, "type", ct).ConfigureAwait(false);
                if (fail is not null) return fail;
                // A date field has no text of its own: what is typed lands in one of its parts, in the locale's order.
                if (await Choices.NodeAsync(host.A11y, i!, deadline, ct).ConfigureAwait(false) is { Role: { Role: Role.TextBox, Variant: "date" or "time" } } && await DateSlotsAsync(i!, ct).ConfigureAwait(false) is not null)
                    return new(DateFields.Parse(step.Text) is { } when && await DateAsync(i!, step.Text, when, ct).ConfigureAwait(false) is { } dated ? dated
                        : Outcome.Refused(RefusalCode.ActionUnsupported, "type", $"This is a date or time field: use setValue. {DateFields.Format} Nothing typed."), ReadbackProof.ValueEquals, _refs.Element(i!), i!.Window);
                // Input routes deliver to the focused control: the field gets focus first (nothing is sent when it has it).
                if (await EndOtherEditAsync(step, i!, "type").ConfigureAwait(false) is { } editing) return editing;
                if (await FocusFirstAsync(l!, i!, "type").ConfigureAwait(false) is { } unfocused) return unfocused;
                if (await OtherEditorAsync(i!, "type").ConfigureAwait(false) is { } other) return other;
                (live, id) = await TextOwnerAsync(l!, i!, ct).ConfigureAwait(false);
            }
            else
            {
                var (focused, fail) = await FocusedInCurrentAsync("type", step.Window is not null, ct).ConfigureAwait(false);
                if (fail is not null) return fail;
                if (focused!.IsWindowOnly)
                {
                    if (p.Mode == TypingMode.Replace)
                        return new(Outcome.Refused(RefusalCode.FocusUnproven, "type", "The app does not say what has the keyboard, so what replace would overwrite cannot be read. Nothing sent."));
                    // An app or a field without accessibility: the text goes where the keyboard is, and nothing can read it back.
                    var sent = await TextTyping.SendAsync(host.Input, new TextInput(step.Text), focused.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                    return new(sent, ReadbackProof.None, null, focused.Window, Note: "The app does not say what has the keyboard, so what arrived is not read back: observe the window to check.");
                }
                var resolved = await host.A11y.ResolveAsync(focused, deadline, ct).ConfigureAwait(false);
                if (!resolved.IsKnown) return new(Outcome.Refused(RefusalCode.FocusUnproven, "type", $"The focused element could not be found again ({resolved.Reason})."));
                (live, id) = (resolved.Value!, focused);
                if (await Choices.NodeAsync(host.A11y, id, deadline, ct).ConfigureAwait(false) is { } on && TypingRules.FieldHolders.Contains(on.Role.Role))
                {
                    if (await FocusFirstAsync(live, id, "type").ConfigureAwait(false) is { } unfocused) return unfocused;
                    (live, id) = await TextOwnerAsync(live, id, ct).ConfigureAwait(false);
                }
            }
            var o = await TextTyping.TypeAsync(host.Input, host.A11y, live, id.Window, step.Text, host.Settings.Allowed, deadline, CancellationToken.None, p.Mode).ConfigureAwait(false);
            if (o.Delivery == Delivery.NotDelivered) return new(o, ReadbackProof.ValueEquals, _refs.Element(id), id.Window);
            // Typed text is keystrokes: nothing ends the edit. Committed is decided when focus is seen to leave the field.
            o = o with { Committed = o.Committed ?? CommitState.Unproven };
            var inEditor = o.Evidence.Any(e => e.Kind == TextTyping.EditorReadback);
            if (inEditor && await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false) is { IsKnown: true, Value.Identity: var editor } && editor.Key != id.Key)
                host.State.Editing = new(id, step.Cell, editor);
            Typed? typed = null;
            if (o.Typing == TypingOutcome.Confirmed && await Commits.ValueAsync(host.A11y, live, deadline, ct).ConfigureAwait(false) is { IsKnown: true } after)
                typed = new(id, after.Value!, InEditor: inEditor);
            return new(o, ReadbackProof.ValueEquals, _refs.Element(id), id.Window) { Typed = typed };
        }

        /// <summary>
        /// A pointer step through its capture: sent to the captured window (the batch's current one for a display capture).
        /// A capture is no longer good once an earlier step of this batch proved a change in its window: the content may
        /// have moved inside a window that did not (Capture.Proposal.md D8). The input backend maps the point and refuses
        /// it when the window moved (layout_changed).
        /// </summary>
        private async Task<StepRun> PointerAsync(Planned p)
        {
            if (host.Input is null) return new(Outcome.Refused(RefusalCode.ActionUnsupported, p.Kind, "This desktop's helper offers no input backend."));
            var request = p.Pointer!;
            var capture = CaptureOf(request);
            var window = host.Capture!.Ledger.WindowOf(capture) ?? (_assumed ? null : _current);
            if (window is null)
                return new(Outcome.Refused(RefusalCode.WindowChanged, p.Kind, $"{capture} shows the display, not one window; nothing sent. Capture the window and use a point in that, or give Act the window the point is in."));
            if (window is { } w && _changed.Contains(w))
                return new(Outcome.Refused(RefusalCode.LayoutChanged, p.Kind, $"an earlier step of this batch changed the window since {capture}; capture again"), Window: window);
            var o = await host.Input.SendAsync(request, window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            return new(o, ReadbackProof.None, null, window);
        }

        private async Task<StepRun> KeysAsync(ActKeys step, Planned p, ElementIdentity? selected, CancellationToken ct)
        {
            if (host.Input is null) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "keys", "This desktop's helper offers no input backend."));
            var chord = p.Chord!;
            WindowId window;
            string? target = null, note = null;
            if (step.IsAimed())
            {
                // Keys for a named element: it gets focus first (nothing is sent when it has it already).
                var (live, id, fail) = await TargetAsync(step, p, "keys", ct).ConfigureAwait(false);
                if (fail is not null) return fail;
                if (await EndOtherEditAsync(step, id!, "keys").ConfigureAwait(false) is { } editing) return editing;
                if (await FocusFirstAsync(live!, id!, "keys").ConfigureAwait(false) is { } unfocused) return unfocused;
                if (await OtherEditorAsync(id!, "keys").ConfigureAwait(false) is { } other) return other;
                chord = chord with { Field = id };
                (window, target) = (id!.Window, _refs.Element(id));
            }
            else
            {
                if (selected is not null && _current is { } current) note = await ToSelectedAsync(selected, current, ct).ConfigureAwait(false);
                var (focused, fail) = await FocusedInCurrentAsync("keys", step.Window is not null, ct).ConfigureAwait(false);
                if (fail is not null) return fail;
                chord = chord with { Field = focused };
                window = focused!.Window;
            }
            var o = await host.Input.SendAsync(chord, window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            return new(o, ReadbackProof.None, target, window, Note: note);
        }

        /// <summary>
        /// A selection from one element to another, made as a person makes it: a block of cells by arrows with Shift held (its end need
        /// not be on screen), anything else by a click and a click with Shift held. Proven by what the two ends say afterwards.
        /// </summary>
        private async Task<StepRun> RangeAsync(ActSelectRange step, Planned p, CancellationToken ct)
        {
            const string Route = "select_range";
            if (host.Input is null) return new(Outcome.Refused(RefusalCode.ActionUnsupported, Route, "This desktop's helper offers no input backend."));
            var (live, id, fail) = await TargetAsync(step, p, Route, ct).ConfigureAwait(false);
            if (fail is not null) return fail;
            var (last, end, lost) = await TargetAsync(new ActSelect { Target = step.To.Target, Cell = step.To.Cell }, p, Route, ct).ConfigureAwait(false);
            if (lost is not null) return lost;
            var element = _refs.Element(id!);
            if (end!.Window != id!.Window) return new(Outcome.Refused(RefusalCode.WindowChanged, Route, "The two elements are in different windows; nothing sent."), Target: element, Window: id.Window);
            StepRun Ran(Outcome o) => new(o with { Route = $"{Route}/{o.Route}" }, ReadbackProof.StatePresent, element, id.Window);

            if (step is { Cell: { Place: var from }, To.Cell: { Place: var to } })
            {
                var select = new AccessibleActionRequest(AccessibleAction.Select);
                var chose = await host.A11y.PerformAsync(live!, select, deadline, CancellationToken.None).ConfigureAwait(false);
                if (chose is { Effect: ActionEffect.Confirmed, Delivery: Delivery.NotDelivered })
                {
                    // Already selected, perhaps inside a larger selection, which arrows with Shift would stretch: an arrow without it ends that one.
                    // It moves the cell with the keyboard, which can be any of the selection: at the sheet's edge a key does nothing, so the other way next.
                    foreach (var key in (Key[])[Key.Down, Key.Up])
                    {
                        var ended = await host.Input.SendAsync(new KeyChordInput([], key) { Field = id }, id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                        if (ended.Delivery != Delivery.DeliveredUnverified) return Ran(ended);
                        // The key arrives after an accessibility call made now, which would find the cell still selected and do nothing.
                        var tries = 0;
                        bool? still;
                        for (var until = DateTimeOffset.UtcNow + Readback.Window; (still = await SelectedAsync(id).ConfigureAwait(false)) is true && !Readback.Over(until, tries) && !deadline.Expired;)
                            await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false);
                        if (still is not true) break;
                    }
                    var again = await LookAlikes.ResolveAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false);
                    if (!again.IsKnown) return Ran(Outcome.Refused(RefusalCode.StaleElement, "select"));
                    live = again.Value;
                    chose = await host.A11y.PerformAsync(live!, select, deadline, CancellationToken.None).ConfigureAwait(false);
                }
                if (chose.Effect != ActionEffect.Confirmed && await FocusFirstAsync(live!, id, Route).ConfigureAwait(false) is { } unfocused) return unfocused;
                foreach (var (taps, forward, back) in new[] { (to.Row - from.Row, Key.Down, Key.Up), (to.Column - from.Column, Key.Right, Key.Left) })
                {
                    if (taps == 0) continue;
                    var o = await host.Input.SendAsync(new KeyChordInput([Modifier.Shift], taps > 0 ? forward : back) { Field = id, Taps = Math.Abs(taps) }, id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                    if (o.Delivery != Delivery.DeliveredUnverified || o.Effect == ActionEffect.Partial) return Ran(o);
                }
                return Ran(await ProveRangeAsync(id, end, async () => await SelectedAsync(await CellIdAsync(from).ConfigureAwait(false)).ConfigureAwait(false),
                    async () => await SelectedAsync(await CellIdAsync(to).ConfigureAwait(false)).ConfigureAwait(false),
                    // Rows the app hides are skipped by the arrows, which then go too far.
                    async () => await SelectedAsync(await CellIdAsync(to with { Row = to.Row + (to.Row < from.Row ? -1 : 1) }).ConfigureAwait(false)).ConfigureAwait(false)
                        ?? await SelectedAsync(await CellIdAsync(to with { Column = to.Column + (to.Column < from.Column ? -1 : 1) }).ConfigureAwait(false)).ConfigureAwait(false)).ConfigureAwait(false));
            }

            if (host.Capture is null) return Ran(Outcome.Refused(RefusalCode.CaptureUnavailable, "pointer", "This desktop has no capture backend to place the pointer with."));
            foreach (var (which, text, atEnd, held) in new[] { (live!, step.Text, false, false), (last!, step.To.Text, true, true) })
            {
                await host.A11y.PerformAsync(which, new AccessibleActionRequest(AccessibleAction.ScrollIntoView), deadline, CancellationToken.None).ConfigureAwait(false);
                var (point, refused, _) = await PointAsync(which, text, atEnd ? Spot.End : Spot.Start, ct).ConfigureAwait(false);
                if (refused is not null) return Ran(refused);
                var o = await host.Input.SendAsync(new ClickInput(point!, Modifiers: held ? [Modifier.Shift] : null), id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                if (o.Delivery != Delivery.DeliveredUnverified || o.Effect == ActionEffect.Partial) return Ran(o);
                // Two clicks close together are a double click, which selects a word.
                if (!held) await Task.Delay(ActRules.BetweenClicksMs, CancellationToken.None).ConfigureAwait(false);
            }
            return Ran(await ProveRangeAsync(id, end, () => HasSelectionAsync(id), () => HasSelectionAsync(end), () => Task.FromResult<bool?>(false)).ConfigureAwait(false));

            async Task<ElementIdentity?> CellIdAsync(TableCellAddress at)
            {
                if (at.Row < 0 || at.Column < 0 || _refs.LookUp(step.Cell!.Table, out var tableId) != RefLookup.Found) return null;
                var table = await LookAlikes.ResolveAsync(host.A11y, tableId, deadline, CancellationToken.None).ConfigureAwait(false);
                return table.IsKnown && await host.A11y.CellAsync(table.Value!, at, deadline, CancellationToken.None).ConfigureAwait(false) is { IsKnown: true } cell ? cell.Value!.Identity : null;
            }
        }

        /// <summary>Whether an element says it is selected; null when it cannot be read or cannot be selected.</summary>
        private async Task<bool?> SelectedAsync(ElementIdentity? id) =>
            id is not null && await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false) is { } node
                ? node.States.Present.Contains(State.Selected) ? true : node.States.Unknown.Contains(State.Selected) ? null : false : null;

        /// <summary>Whether an element is selected or, for text, holds a part of the selection.</summary>
        private async Task<bool?> HasSelectionAsync(ElementIdentity id)
        {
            if (await SelectedAsync(id).ConfigureAwait(false) is true) return true;
            var live = await LookAlikes.ResolveAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false);
            if (!live.IsKnown) return null;
            var selection = await host.A11y.TextAsync(live.Value!, TextOperation.ReadSelection, default, deadline, CancellationToken.None).ConfigureAwait(false);
            return selection.IsKnown ? selection.Value!.Length > 0 : null;
        }

        private async Task<Outcome> ProveRangeAsync(ElementIdentity first, ElementIdentity last, Func<Task<bool?>> start, Func<Task<bool?>> end, Func<Task<bool?>> beyond)
        {
            const string Route = "readback";
            bool? a = null, b = null, over = null;
            var tries = 0;
            for (var until = DateTimeOffset.UtcNow + Readback.Window; ; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
            {
                a = await start().ConfigureAwait(false);
                b = await end().ConfigureAwait(false);
                over = await beyond().ConfigureAwait(false);
                if ((a, b) is (true, true) && over is not true || Readback.Over(until, tries) || deadline.Expired) break;
            }
            var ends = $"{_refs.Element(first)} to {_refs.Element(last)}";
            return (a, b, over) switch
            {
                (true, true, not true) => new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new EvidenceItem("selection_readback", $"both ends are selected: {ends}")]),
                (null, _, _) or (_, null, _) => new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, Route, [], Hint: "The app does not say what is selected."),
                (_, _, true) => new Outcome(Delivery.DeliveredVerified, ActionEffect.Partial, Route, [new EvidenceItem("selection_readback", "the selection goes past the last cell")],
                    Hint: "More than the range is selected, as when rows in it are hidden. Check what is hidden before using the selection."),
                _ => new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [new EvidenceItem("selection_readback", $"first {(a is true ? "" : "not ")}selected, last {(b is true ? "" : "not ")}selected")],
                    Hint: "The range is not selected as asked; observe to see what is."),
            };
        }

        private enum Spot { Start, Middle, End }

        /// <summary>
        /// A pointer step at an element, as a person aims: it is brought into view first, and the point is one where the element
        /// shows, not one that something beside it covers.
        /// </summary>
        private async Task<StepRun> AimedPointerAsync(ActElementStep step, Planned p, CancellationToken ct)
        {
            if (host.Input is null) return new(Outcome.Refused(RefusalCode.ActionUnsupported, p.Kind, "This desktop's helper offers no input backend."));
            var (live, id, fail) = await TargetAsync(step, p, p.Kind, ct).ConfigureAwait(false);
            if (fail is not null) return fail;
            StepRun Ran(Outcome o) => new(o, ReadbackProof.None, _refs.Element(id!), id!.Window);

            if (step is ActClick or ActDrag && await EndOtherEditAsync(step, id!, p.Kind).ConfigureAwait(false) is { } editing) return editing;
            LiveElement? drop = null;
            if (step is ActDrag { To: { } to } && (to.Target is not null || to.Cell is not null))
            {
                var (last, end, lost) = await TargetAsync(new ActSelect { Target = to.Target, Cell = to.Cell }, p, p.Kind, ct).ConfigureAwait(false);
                if (lost is not null) return lost;
                if (end!.Window != id!.Window) return Ran(Outcome.Refused(RefusalCode.WindowChanged, p.Kind, "The two elements are in different windows; nothing sent."));
                drop = last;
            }
            var (start, refused, nowhere) = await PointAsync(live!, (step as ActClick)?.Text, Spot.Middle, ct).ConfigureAwait(false);
            if (nowhere && await PressUnseenAsync(step, p, id!, ct).ConfigureAwait(false) is { } pressed) return pressed;
            if (refused is not null) return Ran(refused);
            List<ScreenPoint> at = [start!];
            if (drop is not null)
            {
                var (onto, unseen, _) = await PointAsync(drop, null, Spot.Middle, ct, start!.CaptureId).ConfigureAwait(false);
                if (unseen is not null) return Ran(unseen);
                at.Add(onto!);
            }
            else if (step is ActDrag { To: { } by })
            {
                // The distance is in the desktop's units, as an element's bounds are; the image may be scaled.
                var image = _shot!;
                var onto = start! with { X = start!.X + by.Dx * image.Width / image.NativeBounds.Width, Y = start.Y + by.Dy * image.Height / image.NativeBounds.Height };
                if (onto.X < 0 || onto.Y < 0 || onto.X >= image.Width || onto.Y >= image.Height)
                    return Ran(Outcome.Refused(RefusalCode.ActionUnsupported, p.Kind, $"{by.Dx},{by.Dy} from {_refs.Element(id!)} is outside its window; nothing sent."));
                at.Add(onto);
            }
            if (Input(step, at, out var pointer) is { } bad) return Ran(Outcome.Refused(RefusalCode.ActionUnsupported, p.Kind, bad.Message));
            var sent = await host.Input.SendAsync(pointer!, id!.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (pointer is not ClickInput { Count: 2, Button: PointerButton.Left, Modifiers: null or [] } || sent.Delivery != Delivery.DeliveredUnverified || sent.Effect == ActionEffect.Partial || !await OnlyBoxAsync(id).ConfigureAwait(false)) return Ran(sent);
            var again = await host.Input.SendAsync(pointer, id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            return again.Delivery == Delivery.NotDelivered ? Ran(sent)
                : Ran(again) with { Note = "The first double click only selected the box the text is in, so it was sent once more." };
        }

        /// <summary>
        /// A plain click on a control that shows nowhere, done as its press (physical-vocabulary.yaml <c>act.press_unseen</c>).
        /// Null for any other step or element, and when it has no press either.
        /// </summary>
        private async Task<StepRun?> PressUnseenAsync(ActElementStep step, Planned p, ElementIdentity id, CancellationToken ct)
        {
            if (step is not ActClick { Text: null or "" } || p.Pointer is not null || !PlainClick((ActClick)step)) return null;
            if (await Choices.NodeAsync(host.A11y, id, deadline, ct).ConfigureAwait(false) is not { } node || !ActRules.PressUnseenRoles.Contains(node.Role.Role)) return null;
            var press = new ActPress { Target = _refs.Element(id) };
            var run = await SemanticAsync(press, p with { Step = press, Query = null, Action = AccessibleAction.Press }, ct).ConfigureAwait(false);
            return run.Outcome.Refusal == RefusalCode.ActionUnsupported ? null
                : run with { Note = $"It is not on the screen, so it was pressed through accessibility instead of clicked. {run.Note}".Trim() };
        }

        private static bool PlainClick(ActClick click) =>
            click is { Count: 1, Modifiers: null or [] } && (click.Button is null || click.Button.Trim().Equals("left", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Whether a double click on a text, or on the box it is in, left the keyboard on that box, now selected, and not in the text
        /// (physical-vocabulary.yaml <c>act.open_text</c>). The box must keep it: on the way into the text it has it for a moment.
        /// </summary>
        private async Task<bool> OnlyBoxAsync(ElementIdentity aimed)
        {
            _touched.Add(aimed.Window);
            _sent = DateTimeOffset.UtcNow;
            for (var tries = 0; !deadline.Expired; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
            {
                var asked = DateTimeOffset.UtcNow;
                var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
                if (!held.IsKnown || held.Value!.Identity.Window != aimed.Window) return false;
                var on = held.Value;
                var late = asked - _sent >= TimeSpan.FromMilliseconds(ActRules.OpenTextAfterMs);
                if (on.Role.Role == Role.Document && !late) continue; // on the way from one to the other the document itself has it
                if (!ActRules.OpenTextBoxRoles.Contains(on.Role.Role) || !on.States.Present.Contains(State.Selected)) return false;
                if (late)
                    return (await host.A11y.ReadTreeAsync(aimed.Window, new TreeQuery(Root: on.Identity), deadline, CancellationToken.None).ConfigureAwait(false))
                        .Nodes.Any(n => (n.Identity.Key == aimed.Key || on.Identity.Key == aimed.Key) && ActRules.OpenTextRoles.Contains(n.Role.Role));
            }
            return false;
        }

        /// <summary>
        /// A point in an element's text (or a piece of it), or where the element shows, on a new capture or on the one given.
        /// Found once more with the pointer in the window, the first time in it: until then an app may not know its own place
        /// (physical-vocabulary.yaml <c>act.arrive_first</c>).
        /// </summary>
        private async Task<(ScreenPoint? Point, Outcome? Refused, bool Nowhere)> PointAsync(LiveElement element, string? text, Spot spot, CancellationToken ct, string? on = null)
        {
            var found = await FindPointAsync(element, text, spot, ct, on).ConfigureAwait(false);
            return on is null && found.Point is not null && await ArriveAsync(element.Identity.Window).ConfigureAwait(false)
                ? await FindPointAsync(element, text, spot, ct).ConfigureAwait(false) : found;
        }

        /// <summary>
        /// Brings the pointer into a window, the first time where the window now stands. True when it went: places are read again.
        /// It goes to the middle: at the edges it can come in over a control that is a window of its own to the app, and the app is not told.
        /// </summary>
        private async Task<bool> ArriveAsync(WindowId window)
        {
            if (!ActRules.ArrivesFirst(host.A11y.Platform) || host.Input is null || host.Capture is null) return false;
            if (_shot is null || host.Capture.Ledger.WindowOf(_shot.CaptureId) is { } other && other != window) _shot = await ShootAsync(window).ConfigureAwait(false);
            if (_shot is not { } shot || (host.State.Entered.TryGetValue(window, out var stood) && stood == shot.NativeBounds)) return false;
            var arrived = await host.Input.SendAsync(new HoverInput(new ScreenPoint(shot.Width / 2.0, shot.Height / 2.0, shot.CaptureId)), window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (arrived.Delivery == Delivery.NotDelivered) return false;
            host.State.Entered[window] = shot.NativeBounds;
            return _sentBefore = true;
        }

        private async Task<(ScreenPoint? Point, Outcome? Refused, bool Nowhere)> FindPointAsync(LiveElement element, string? text, Spot spot, CancellationToken ct, string? on = null)
        {
            const string Route = "pointer";
            var id = element.Identity;
            Rect? box = null;
            var whole = false;
            // Of the picture only where the window stands is used, so it is taken while the place in it is looked for.
            var picture = on is null ? ShootAsync(id.Window) : null;
            if (text is { Length: > 0 })
            {
                await host.A11y.PerformAsync(element, new AccessibleActionRequest(AccessibleAction.ScrollIntoView), deadline, CancellationToken.None).ConfigureAwait(false);
                var piece = await TextOperations.BoundsAsync(host.A11y, element, text, deadline, ct).ConfigureAwait(false);
                if (!piece.IsKnown || piece.Value!.Bounds is null)
                    return (null, Outcome.Refused(piece.Reason == "text_ambiguous" ? RefusalCode.TextAmbiguous : piece.Reason == "text_not_found" ? RefusalCode.TextNotFound : RefusalCode.ActionUnsupported, Route,
                        $"Where \"{ComputerObserver.Clip(text)}\" is drawn could not be read ({piece.Reason}); nothing more sent."), false);
                box = piece.Value.Bounds;
            }
            else if (spot != Spot.Middle)
            {
                var length = await host.A11y.TextAsync(element, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
                if (length is { IsKnown: true, Value.Length: > 0 and var n } && await Choices.NodeAsync(host.A11y, id, deadline, ct).ConfigureAwait(false) is { } node && !ChoiceRules.OptionRoles.Contains(node.Role.Role))
                {
                    var letter = await host.A11y.TextAsync(element, TextOperation.RangeBounds, new TextTarget(spot == Spot.End ? n - 1 : 0, 1), deadline, ct).ConfigureAwait(false);
                    box = letter.IsKnown ? letter.Value!.Bounds : null;
                }
            }
            (double X, double Y)? free = null;
            if (box is null)
            {
                whole = true;
                var shown = await ShownAsync(id).ConfigureAwait(false);
                // Not once the other end of a drag has its place: scrolling would move that.
                if (shown.Point is null && on is null)
                {
                    await host.A11y.PerformAsync(element, new AccessibleActionRequest(AccessibleAction.ScrollIntoView), deadline, CancellationToken.None).ConfigureAwait(false);
                    shown = await ShownAsync(id).ConfigureAwait(false);
                }
                if (shown.Point is null) return (null, Outcome.Refused(RefusalCode.ActionUnsupported, Route, $"{_refs.Element(id)} {shown.Why}; nothing more sent."), true);
                free = shown.Point;
            }
            else if (box is not { Width: > 0, Height: > 0 })
                return (null, Outcome.Refused(RefusalCode.ActionUnsupported, Route, $"{_refs.Element(id)} does not say where it is; nothing more sent."), false);
            // Just inside the letter's outer edge: the caret goes to the nearer side of the letter clicked.
            var (x, y) = whole ? free!.Value : box!.Value is var r ? (spot switch
            {
                Spot.Start => r.X + Math.Min(1, r.Width / 4),
                Spot.End => r.X + r.Width - Math.Min(1, r.Width / 4),
                _ => r.X + r.Width / 2,
            }, r.Y + r.Height / 2) : default;
            if (await OnCaptureAsync(x, y, on, picture).ConfigureAwait(false) is { } point) return (point, null, false);
            return (null, Outcome.Refused(RefusalCode.CaptureUnavailable, Route, $"{_refs.Element(id)} is not in view in its window, or the window could not be captured to place the pointer in it; nothing more sent."), false);
        }

        private async Task<CapturedImage?> ShootAsync(WindowId window) =>
            (await host.Capture!.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window), TimeSpan.Zero, deadline, CancellationToken.None).ConfigureAwait(false)).Image;

        /// <summary>A desktop point as a point of a capture of its window: the picture being taken, or the last one, when it is the one named.</summary>
        private async Task<ScreenPoint?> OnCaptureAsync(double x, double y, string? on, Task<CapturedImage?>? picture)
        {
            if (on is not null && _shot?.CaptureId != on) return null;
            if (picture is not null) _shot = await picture.ConfigureAwait(false);
            if (_shot is not { } image) return null;
            var native = image.NativeBounds;
            if (x < native.X || y < native.Y || x >= native.X + native.Width || y >= native.Y + native.Height) return null;
            var (u, v) = CaptureLedger.ToImage(image, x, y);
            return new ScreenPoint(u, v, image.CaptureId);
        }

        /// <summary>
        /// A desktop point where an element shows: in the part of it that its window and the areas it scrolls in leave visible,
        /// the middle if nothing beside it is there too, else a point that only it claims.
        /// </summary>
        private async Task<((double X, double Y)? Point, string Why)> ShownAsync(ElementIdentity id)
        {
            var begun = _around is { } around && around.Window == id.Window ? around.Tree : null;
            _around = null; // once: what is asked again was scrolled
            var nodes = (await (begun ?? host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, CancellationToken.None).AsTask()).ConfigureAwait(false)).Nodes;
            var at = Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == id.Key, -1);
            // A table's cells are not all in the tree.
            var own = at >= 0 ? nodes[at] : await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false);
            if (own is null || !own.Bounds.IsKnown || own.Bounds.Value is not { Width: > 0, Height: > 0 } box) return (null, "does not say where it is");
            var over = false; // in an open menu, which is drawn over what holds its bar (physical-vocabulary.yaml act.drops_down)
            for (int? p = at >= 0 ? own.Parent : null; p is { } k && k >= 0; p = nodes[k].Parent)
            {
                over = over || Shown(own) && nodes[k].Parent is { } bar && bar >= 0 && ActRules.DropsDownFromRoles.Contains(nodes[bar].Role.Role);
                if (over && nodes[k].Parent is >= 0) continue;
                if (nodes[k].Role.Role != Role.ScrollArea && nodes[k].Parent is >= 0 || !Shown(nodes[k])) continue;
                var c = nodes[k].Bounds.Value;
                double left = Math.Max(box.X, c.X), top = Math.Max(box.Y, c.Y), right = Math.Min(box.X + box.Width, c.X + c.Width), bottom = Math.Min(box.Y + box.Height, c.Y + c.Height);
                if (right - left < 1 || bottom - top < 1) return (null, "is not in view and could not be scrolled into it");
                box = new Rect(left, top, right - left, bottom - top);
            }
            var middle = (box.X + box.Width / 2, box.Y + box.Height / 2);
            if (at < 0) return (middle, "");
            if (await LetterAsync(nodes, at, box).ConfigureAwait(false) is { } letter) return (letter, "");
            foreach (var (u, v) in new[] { (.5, .5), (.25, .5), (.75, .5), (.5, .25), (.5, .75), (.1, .5), (.9, .5) })
                if ((box.X + box.Width * u, box.Y + box.Height * v) is var spot && !Shared(nodes, at, spot.Item1, spot.Item2)) return (spot, "");
            return (middle, "");
        }

        /// <summary>
        /// A point on a letter of a text, or of the texts a box holds and nothing else: between them it can be empty, and what lies
        /// behind would be hit (physical-vocabulary.yaml <c>act.aim_at_words</c>). Null for anything else, and when no letter shows.
        /// </summary>
        private async Task<(double X, double Y)?> LetterAsync(IReadOnlyList<ObservedNode> nodes, int at, Rect box)
        {
            List<int> texts = [];
            if (ActRules.AimAtWordsRoles.Contains(nodes[at].Role.Role)) texts.Add(at);
            else if (ActRules.AimAtWordsBoxRoles.Contains(nodes[at].Role.Role))
            {
                for (var i = 0; i < nodes.Count; i++) if (nodes[i].Parent == at) texts.Add(i);
                if (!texts.TrueForAll(i => ActRules.AimAtWordsTextRoles.Contains(nodes[i].Role.Role))) return null;
            }
            (double X, double Y)? covered = null;
            foreach (var i in texts)
            {
                var live = await LookAlikes.ResolveAsync(host.A11y, nodes[i].Identity, deadline, CancellationToken.None).ConfigureAwait(false);
                if (!live.IsKnown || await TextOperations.ReadAllAsync(host.A11y, live.Value!, deadline, CancellationToken.None).ConfigureAwait(false) is not { IsKnown: true, Value: var text }) continue;
                List<int> letters = [];
                var offset = 0;
                foreach (var rune in text!.EnumerateRunes())
                {
                    if (Rune.IsLetterOrDigit(rune)) letters.Add(offset);
                    offset++;
                }
                if (letters.Count == 0) continue;
                foreach (var part in ActRules.AimAtWordsAt)
                {
                    var letter = await host.A11y.TextAsync(live.Value!, TextOperation.RangeBounds, new TextTarget(letters[(int)(part * (letters.Count - 1))], 1), deadline, CancellationToken.None).ConfigureAwait(false);
                    if (!letter.IsKnown || letter.Value!.Bounds is not { Width: > 0, Height: > 0 } b) break; // the app does not say where its letters are
                    var (x, y) = (b.X + b.Width / 2, b.Y + b.Height / 2);
                    if (x < box.X || y < box.Y || x >= box.X + box.Width || y >= box.Y + box.Height) continue;
                    if (!Shared(nodes, at, x, y)) return (x, y);
                    covered ??= (x, y);
                }
            }
            return covered;
        }

        private static bool Shown(ObservedNode n) => n.Bounds.IsKnown && n.Bounds.Value is { Width: > 1, Height: > 1 } && !n.States.Present.Any(ProjectionRules.VisibilityStates.Contains);

        /// <summary>Whether something that neither holds the element nor is in it is said to be at the point too.</summary>
        private static bool Shared(IReadOnlyList<ObservedNode> nodes, int at, double x, double y)
        {
            bool Under(int i, int above) { for (int? p = nodes[i].Parent; p is { } k && k >= 0; p = nodes[k].Parent) if (k == above) return true; return false; }
            for (var i = 0; i < nodes.Count; i++)
                if (i != at && Shown(nodes[i]) && nodes[i].Bounds.Value is var b && x >= b.X && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height && !Under(at, i) && !Under(i, at)) return true;
            return false;
        }

        /// <summary>The menu walk: the current window's menu bar, or the context menu of the step's target.</summary>
        private async Task<StepRun> MenuAsync(ActMenu step, Planned p, CancellationToken ct)
        {
            LiveElement? target = null;
            WindowId window;
            if (step.IsAimed())
            {
                var (live, id, fail) = await TargetAsync(step, p, "menu", ct).ConfigureAwait(false);
                if (fail is not null) return fail;
                (target, window) = (live, id!.Window);
            }
            else if (_current is { } c) window = c;
            else return new(Outcome.Refused(RefusalCode.WindowChanged, "menu", "The batch has no current window; start it in one, or give the step a target."));
            var r = await MenuWalk.RunAsync(host.A11y, host.Input, host.Windows, System(), window, step.Path, target, host.Settings.Allowed,
                host.Settings.AppearWait, _feed, deadline, ct, target is null ? null : refused => ShowMenuByHandAsync(target, target.Identity, refused, ct)).ConfigureAwait(false);
            return new(r.Outcome, ReadbackProof.None, r.Item is { } item ? _refs.Element(item) : null, window,
                Note: r.MayBeOpen ? "A menu may still be open: observe, and send escape before other input." : null);
        }

        private async Task<StepRun> WindowAsync(ActWindowStep step, Planned p)
        {
            WindowId window;
            if (step.Window is { } r) _refs.TryWindow(r, out window);
            // What closes is named, never guessed.
            else if (_current is { } c && !(_assumed && p.Subject == WindowSubject.Close)) window = c;
            else return new(Outcome.Refused(RefusalCode.WindowChanged, p.Kind, "The batch has no current window; name the window."));
            var placement = step is ActPlace place ? new Rect(place.X, place.Y, place.Width, place.Height) : (Rect?)null;
            var o = await WindowOperations.RunAsync(System(), host.Windows, host.A11y, window, new WindowRequest(p.Subject!.Value, placement), host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (p.Subject == WindowSubject.Activate && o.Effect == ActionEffect.Confirmed) Now(window);
            // A window state that should have flipped and did not stops the batch.
            return new(o, ReadbackProof.StatePresent, null, window);
        }

        private async Task<StepRun> OpenAsync(ActOpen open)
        {
            if (host.Settings.Start is not { } start)
                return new(Outcome.Refused(RefusalCode.ActionUnsupported, "open", "Nothing can start apps on this desktop."));
            var opened = await DesktopApps.OpenAsync(start, host.A11y, host.Settings.Apps, open.App, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (opened.Process is { } process) host.State.Opened?.Invoke(process);
            if (opened.Window is { } w) Now(w.Id);
            return new(opened.Outcome, ReadbackProof.None, null, opened.Window?.Id, opened.Window is { } ow ? _refs.Window(ow.Id) : null);
        }

        private async Task<StepRun> WaitAsync(ActWait wait, CancellationToken ct)
        {
            var timeout = WaitEngine.Timeout(wait.Until, wait.TimeoutMs);
            var r = await WaitEngine.RunAsync(host.A11y, _refs, wait.Until, _current, host.State.LastInput, _feed, timeout, deadline, ct).ConfigureAwait(false);
            if (!r.Satisfied)
                return new(Outcome.Refused(r.Refusal ?? RefusalCode.WaitTimeout, "wait", r.Note ?? r.Detail));
            // A window that appeared becomes the current window.
            if (wait.Until.Window is { Gone: false } && r.Window is { } w) Now(w);
            return new(new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, "wait", [new("wait", r.Detail)]), ReadbackProof.None, null, r.Window, r.Matched, r.Note);
        }

        /// <summary>The cell the running step names, with its text.</summary>
        private string? _cell;

        /// <summary>
        /// The element a step names, found again live by identity (never by label or position): a ref, or a query searched
        /// now, waiting for it to appear. The current window moves to the element's.
        /// </summary>
        private async Task<(LiveElement? Live, ElementIdentity? Id, StepRun? Fail)> TargetAsync(ActElementStep step, Planned p, string route, CancellationToken ct)
        {
            ElementIdentity identity;
            if (step.Target is { } reference)
            {
                if (_refs.LookUp(reference, out identity) != RefLookup.Found)
                    return (null, null, new(Outcome.Refused(RefusalCode.StaleElement, route, $"{reference} has expired; observe again.")));
            }
            else if (step.Cell is { } at)
            {
                if (_refs.LookUp(at.Table, out var tableId) != RefLookup.Found)
                    return (null, null, new(Outcome.Refused(RefusalCode.StaleElement, route, $"{at.Table} has expired; observe again.")));
                var table = await LookAlikes.ResolveAsync(host.A11y, tableId, deadline, ct).ConfigureAwait(false);
                if (!table.IsKnown)
                    return (null, null, new(Outcome.Refused(RefusalCode.StaleElement, route, $"The table could not be found again ({table.Reason}). Observe again."), Target: at.Table, Window: tableId.Window));
                CellNames.TryParsePlace(at.At, out var place, out var byName);
                var cell = await host.A11y.CellAsync(table.Value!, place, deadline, ct).ConfigureAwait(false);
                if (!cell.IsKnown)
                    return (null, null, new(Outcome.Refused(RefusalCode.StaleElement, route, $"{at.Table} has no cell {at.At} that could be read ({cell.Reason})."), Target: at.Table, Window: tableId.Window));
                if (ComputerObserver.MisnamedCell(at.Table, byName, place, cell) is { } wrong)
                    return (null, null, new(Outcome.Refused(RefusalCode.ActionUnsupported, route, wrong.Hint), Target: at.Table, Window: tableId.Window, Error: wrong));
                identity = cell.Value!.Identity;
                var held = await host.A11y.ReadTableAsync(table.Value!, TableOperation.CellAt, place, deadline, ct).ConfigureAwait(false);
                if (held.IsKnown) _cell = $"{CellNames.Say(place, byName)} {(held.Value is [{ Length: > 0 } text, ..] ? $"\"{ComputerObserver.Clip(text)}\"" : "(empty)")}";
            }
            else
            {
                var q = p.Query!;
                WindowId window;
                if (q.WindowRef is { } wr) _refs.TryWindow(wr, out window);
                else if (_current is { } c) window = c;
                else return (null, null, new(Outcome.Refused(RefusalCode.WindowChanged, route, "A query needs a window: start the batch in one, or give the query a window.")));
                QueryMatch match;
                if (SearchesAnywhere(p))
                {
                    (window, match, var stopped) = await SearchAnywhereAsync(window, q, route, ct).ConfigureAwait(false);
                    if (stopped is not null) return (null, null, stopped);
                }
                else match = await ActTargets.ResolveAsync(host.A11y, window, q, host.Settings.AppearWait, _feed, deadline, ct).ConfigureAwait(false);
                if (match.Node is null)
                {
                    var error = ActTargets.Failure(match, q, _refs, host.Settings.AppearWait);
                    var code = match.Ambiguous ? RefusalCode.AmbiguousTarget : RefusalCode.StaleElement;
                    return (null, null, new(Outcome.Refused(code, route, error.Hint), Window: window, Error: error));
                }
                identity = match.Node.Identity;
            }
            var live = await LookAlikes.ResolveAsync(host.A11y, identity, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown)
                return (null, null, new(Outcome.Refused(RefusalCode.StaleElement, route, $"The element could not be found again ({live.Reason}); it is gone or changed. Observe again."),
                    Target: _refs.Element(identity), Window: identity.Window));
            Now(identity.Window);
            return (live.Value, identity, null);
        }

        /// <summary>
        /// A query that names no window, waited for in the current one and in a window that a step of this batch opened in front
        /// of it (physical-vocabulary.yaml <c>act.query_target.new_window</c>). What only the new window has is what the batch
        /// opened it for; anything that could be meant for the window behind stops the batch.
        /// </summary>
        private async Task<(WindowId Window, QueryMatch Match, StepRun? Stopped)> SearchAnywhereAsync(WindowId window, ParsedQuery query, string route, CancellationToken ct)
        {
            var until = DateTimeOffset.UtcNow + (host.Settings.AppearWait < deadline.Remaining ? host.Settings.AppearWait : deadline.Remaining);
            Task<QueryMatch> In(WindowId w) => ActTargets.SearchAsync(host.A11y, w, query, deadline, ct);
            bool Exact(QueryMatch m) => query.Name is { } name && m.Candidates.Any(n => ActTargets.IsExact(n, name));
            static bool Shown(QueryMatch m) => m.Candidates.Any(n => !n.States.Present.Contains(State.Hidden));
            Stopwatch? opened = null;
            while (true)
            {
                var late = DateTimeOffset.UtcNow >= until;
                var looked = await LookedAsync(ct).ConfigureAwait(false);
                window = Behind(window, looked) ?? window;
                if (Unknown(window, looked) is { } front && OpenedHere(front.Id))
                {
                    opened ??= Stopwatch.StartNew();
                    var there = await In(front.Id).ConfigureAwait(false);
                    if (there.Candidates.Count > 0 || late || opened.ElapsedMilliseconds >= ActRules.NewWindowFillMs)
                    {
                        var behind = await In(window).ConfigureAwait(false);
                        if (there.Candidates.Count > 0 && (behind.Candidates.Count == 0 || (Exact(there) && !Exact(behind)) || (Shown(there) && !Shown(behind)))) return (front.Id, there, null);
                        if (behind.Candidates.Count > 0 || late) return (window, behind, Stop(front, there, behind));
                    }
                }
                else
                {
                    var match = await In(window).ConfigureAwait(false);
                    if (match.Node is not null || match.Ambiguous || late) return (window, match, null);
                }
                await ActTargets.Pause(_feed, ct).ConfigureAwait(false);
            }

            StepRun Stop(WindowInfo front, QueryMatch there, QueryMatch behind)
            {
                _unknown = front.Id;
                var (now, old) = (_refs.Window(front.Id), _refs.Window(window));
                string First(QueryMatch m) => _refs.Element(m.Candidates[0].Identity);
                return new(Outcome.Refused(RefusalCode.WindowOpened, route,
                    $"{now} \"{(front.Title.IsKnown ? ComputerObserver.Clip(front.Title.Value ?? "") : "")}\" opened in front of {old}. " + (
                        there.Candidates.Count > 0 ? $"Both have a match ({query.Describe()}): {First(there)} in {now}, {First(behind)} in {old}; nothing of this step was sent. Name one by its ref."
                        : behind.Candidates.Count > 0 ? $"The match ({query.Describe()}) is behind it: {First(behind)} in {old}; nothing of this step was sent. Deal with {now} first, or name the ref to go on without it."
                        : $"Neither has a match ({query.Describe()}); nothing of this step was sent. See what {now} shows.")), Window: front.Id);
            }
        }

        /// <summary>
        /// Gives a targeted keys or type step's element keyboard focus, and has it shown before anything is sent: an app can
        /// accept the request and leave the keyboard where it was, in another field. Refused when the keyboard is somewhere
        /// else, or when the element says it does not have it and nothing in its window does.
        /// </summary>
        private async Task<StepRun?> FocusFirstAsync(LiveElement live, ElementIdentity id, string route)
        {
            for (var activated = false; ; activated = true)
            {
                var focus = await host.A11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Focus), deadline, CancellationToken.None).ConfigureAwait(false);
                if (focus.Delivery == Delivery.DeliveryUncertain || (focus.Effect == ActionEffect.Refused && focus.Refusal != RefusalCode.ActionUnsupported))
                    return new(focus with { Route = $"{route}/{focus.Route}" }, Target: _refs.Element(id), Window: id.Window);
                var doubted = await FalselyFocusedAsync(id).ConfigureAwait(false);
                if (focus.Effect == ActionEffect.Confirmed && !doubted) return null;

                // Not shown to have it. In a window that is not in front no element may say so: bring it there and ask again.
                var windows = await host.A11y.ListWindowsAsync(deadline, CancellationToken.None).ConfigureAwait(false);
                if (!activated && windows.Windows.FirstOrDefault(w => w.Id == id.Window) is { Focused: { IsKnown: true, Value: false } })
                {
                    var front = await WindowOperations.RunAsync(System(), host.Windows, host.A11y, id.Window, new WindowRequest(WindowSubject.Activate, null), host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                    if (front.Effect == ActionEffect.Confirmed) continue;
                    // It stays behind (not allowed here, or the desktop declined). Input can reach it there, and lands in
                    // whichever of its fields has its keyboard: that must be this one.
                    if (await KeyboardFocus.ProvenAsync(host.A11y, host.Input, id, deadline).ConfigureAwait(false)) return null;
                    return new(Outcome.Refused(RefusalCode.FocusUnproven, route,
                        $"{_refs.Window(id.Window)} is behind other windows and could not be brought forward, and nothing shows that its keyboard is in {_refs.Element(id)}; nothing sent. Use an action that needs no keyboard (setValue, press, select), or activate the window."),
                        Target: _refs.Element(id), Window: id.Window);
                }

                // The element, something in it (a cell's editor), or what holds it (a sheet) may be what reports the keyboard.
                var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
                if (!doubted && held.IsKnown && (held.Value!.Identity.IsWindowOnly || held.Value.Identity.Key == id.Key
                    || await KeyboardFocus.HoldsAsync(host.A11y, id, held.Value.Identity, deadline).ConfigureAwait(false) || await KeyboardFocus.HoldsAsync(host.A11y, held.Value.Identity, id, deadline).ConfigureAwait(false)
                    || await FieldInAsync(id, wait: false).ConfigureAwait(false) is not null)) return null;
                if (!doubted && !held.IsKnown && focus.Effect != ActionEffect.SuspectedNoop) return null;
                if (await ClickFieldAsync(id).ConfigureAwait(false)) return null;
                var element = _refs.Element(id);
                if (doubted)
                    return new(Outcome.Refused(RefusalCode.FocusUnproven, route,
                        $"{element} says it has the keyboard, and so do the fields beside it, so nothing shows where text would land; nothing typed. Click it, then type without a target."),
                        Target: element, Window: id.Window);
                var why = focus.Refusal == RefusalCode.ActionUnsupported ? $"{element} cannot be given keyboard focus" : $"The app did not move the keyboard to {element}";
                var where = held.IsKnown
                    ? $"the keyboard is in {_refs.Element(held.Value!.Identity)} {RoleInfo.Token(held.Value.Role.Role)}{(held.Value.Name is { IsKnown: true, Value.Length: > 0 } n ? $" \"{n.Value}\"" : "")}"
                    : "it does not say what has it";
                return new(Outcome.Refused(RefusalCode.FocusUnproven, route,
                    $"{why}, and {where}; nothing sent. Click it first, or use an action it offers (showMenu, press)."),
                    Target: element, Window: id.Window);
            }
        }

        /// <summary>What takes the text typed into an element that was given the keyboard: itself, or the field in it.</summary>
        private async Task<(LiveElement Live, ElementIdentity Id)> TextOwnerAsync(LiveElement live, ElementIdentity id, CancellationToken ct) =>
            await FieldInAsync(id, wait: true).ConfigureAwait(false) is { } field && await host.A11y.ResolveAsync(field, deadline, ct).ConfigureAwait(false) is { IsKnown: true } within
                ? (within.Value!, field) : (live, id);

        /// <summary>
        /// The field a holder without text of its own passed the keyboard to (physical-vocabulary.yaml <c>text.field_in</c>): one that
        /// lies in it, though the app does not list it there. Null when the element is no such holder or kept the keyboard.
        /// </summary>
        private async Task<ElementIdentity?> FieldInAsync(ElementIdentity id, bool wait)
        {
            async Task<Rect?> HolderAsync() => await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false) is { Bounds: { IsKnown: true, Value: var box } } node
                && TypingRules.FieldHolders.Contains(node.Role.Role) ? box : null;
            if (await HolderAsync().ConfigureAwait(false) is not { } around) return null;
            var until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(TypingRules.FieldInWithinMs);
            for (var tries = 0; ; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
            {
                var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
                if (held is { IsKnown: true, Value: { Bounds: { IsKnown: true, Value: var box } } field } && field.Identity.Window == id.Window && field.Identity.Key != id.Key && TypingRules.FieldRoles.Contains(field.Role.Role))
                {
                    double x = box.X + box.Width / 2, y = box.Y + box.Height / 2;
                    if (x >= around.X && x < around.X + around.Width && y >= around.Y && y < around.Y + around.Height) return field.Identity;
                    // The two can be told places that do not fit together until the pointer was in the window (act.arrive_first).
                    if (await ArriveAsync(id.Window).ConfigureAwait(false) && await HolderAsync().ConfigureAwait(false) is { } now) { around = now; continue; }
                }
                if (!wait || Readback.Over(until, tries) || deadline.Expired) return null;
            }
        }

        /// <summary>The text that had the keyboard before a step on a cell, when it is not known to be that cell's own editor.</summary>
        private ElementIdentity? _otherEditor;

        /// <summary>
        /// Before a step on a cell: an edit this session left open in another cell is ended, its text kept (physical-vocabulary.yaml
        /// <c>text.cell_editor</c>). An open formula does not give the keyboard up when another cell is given focus: what is typed
        /// for that cell would go on in the formula. Refused when the edit does not end; null when nothing stands in the way.
        /// </summary>
        private async Task<StepRun?> EndOtherEditAsync(ActElementStep step, ElementIdentity id, string route)
        {
            _otherEditor = null;
            if (step is not (ActType or ActKeys) && host.State.Editing is null) return null;
            var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
            if (!held.IsKnown) return null;
            var editor = held.Value!.Identity;
            var edit = host.State.Editing;
            if (edit is not null && edit.Editor.Key != editor.Key) edit = host.State.Editing = null; // it ended meanwhile
            if (editor.IsWindowOnly || editor.Window != id.Window || editor.Key == id.Key || TypingRules.OpensEditor.Contains(held.Value.Role.Role)) return null;
            if (await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false) is not { Role.Role: Role.Cell }) return null;
            if (edit is null)
            {
                if (TypingRules.Editors.Contains(held.Value.Role.Role)) _otherEditor = editor;
                return null;
            }
            // Its own editor: input goes on in it, but a replace means the cell's whole content, which the first key replaces in a cell that is not being edited.
            var own = edit.Cell.Key == id.Key || (step.Cell is { } at && edit.At is { } was && (at.Table, at.Place) == (was.Table, was.Place));
            if (own && step is not ActType { Mode: "replace" }) return null;

            var (key, times) = own ? (TypingRules.DropEditKey, TypingRules.DropEditTimes) : (TypingRules.EndEditKey, 1);
            for (var n = 0; n < times; n++)
            {
                var sent = await host.Input!.SendAsync(new KeyChordInput([], key) { Field = editor }, id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                if (sent.Delivery == Delivery.NotDelivered) return new(sent, Target: _refs.Element(id), Window: id.Window);
                _sentBefore = true;
                _touched.Add(id.Window);
                var after = await LeavesAsync(editor, Readback.Window / times).ConfigureAwait(false);
                if (!after.IsKnown || after.Value!.Identity.Key == editor.Key) continue;
                if (after.Value.Identity.Window != id.Window) break; // the app asks something in another window
                host.State.Editing = null;
                return null;
            }
            return new(Outcome.Refused(RefusalCode.FocusUnproven, route,
                $"{_refs.Element(edit.Cell)} was still being edited, and {KeyInfo.Token(key)} did not end it (the app may not take its text, or asks something about it); nothing sent for {_refs.Element(id)}. Correct the text, or press escape to drop it."),
                Target: _refs.Element(id), Window: id.Window);
        }

        /// <summary>After a cell was given focus: refused when the text that had the keyboard before still has it, for what is typed would land there.</summary>
        private async Task<StepRun?> OtherEditorAsync(ElementIdentity id, string route)
        {
            if (_otherEditor is not { } editor) return null;
            _otherEditor = null;
            var held = await LeavesAsync(editor, Readback.Window / 2).ConfigureAwait(false);
            if (!held.IsKnown || held.Value!.Identity.Key != editor.Key || await KeyboardFocus.HoldsAsync(host.A11y, id, editor, deadline).ConfigureAwait(false)) return null;
            return new(Outcome.Refused(RefusalCode.FocusUnproven, route,
                $"{_refs.Element(editor)} {RoleInfo.Token(held.Value.Role.Role)} keeps the keyboard: a cell is being edited there; nothing sent. Press enter to keep that edit or escape to drop it, or type without a target to go on in it."),
                Target: _refs.Element(id), Window: id.Window);
        }

        /// <summary>What has the keyboard once it left an element, or when the time for that is over.</summary>
        private async Task<Evidence<ObservedNode>> LeavesAsync(ElementIdentity from, TimeSpan within)
        {
            var tries = 0;
            for (var until = DateTimeOffset.UtcNow + within; ; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
            {
                var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
                if ((held.IsKnown && held.Value!.Identity.Key != from.Key) || Readback.Over(until, tries) || deadline.Expired) return held;
            }
        }

        /// <summary>A cell's edit was ended for a step on another, or the pointer was brought into the window: input was sent, whatever became of the step.</summary>
        private bool _sentBefore;

        /// <summary>A field was clicked for its keyboard: input was sent, whatever became of the step.</summary>
        private bool _clickedField;

        /// <summary>Whether an element says it has the keyboard as others beside it do (<see cref="LookAlikes.Disbelieved"/>).</summary>
        private async Task<bool> FalselyFocusedAsync(ElementIdentity id)
        {
            // Only where the window was seen to say so: nothing more is read for every other app.
            if (!host.Observed.Picture.Doubted(_refs.Window(id.Window), id.Key)) return false;
            var nodes = (await host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, CancellationToken.None).ConfigureAwait(false)).Nodes;
            var doubted = LookAlikes.Disbelieved(nodes);
            return Enumerable.Range(0, nodes.Count).Any(i => doubted[i] && nodes[i].Identity.Key == id.Key);
        }

        /// <summary>
        /// Clicks a text field, or an item that is selected already, to give it the keyboard (physical-vocabulary.yaml <c>act.focus_click</c>), where the click can only
        /// land in it: it is on screen, in its window, and nothing beside it claims the same place (an app that does not say where
        /// things are puts them all in one). True when nothing speaks against the keyboard being there afterwards.
        /// </summary>
        private async Task<bool> ClickFieldAsync(ElementIdentity id)
        {
            if (await ClickInItAsync(id, ActRules.FocusClickRoles, ActRules.FocusClickSelectedRoles).ConfigureAwait(false) is not { } clicked || clicked.Delivery == Delivery.NotDelivered || clicked.Effect == ActionEffect.Refused) return false;
            _touched.Add(id.Window);
            _clickedField = true;
            var until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(ActRules.FocusClickWithinMs);
            for (var tries = 0; ; tries++)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                if (!await FalselyFocusedAsync(id).ConfigureAwait(false)) break;
                if (Readback.Over(until, tries) || deadline.Expired) return false;
            }
            var held = await host.A11y.FocusedAsync(deadline, CancellationToken.None).ConfigureAwait(false);
            return !held.IsKnown || held.Value!.Identity.IsWindowOnly || held.Value.Identity.Key == id.Key
                || (held.Value.Identity.Window == id.Window && (await KeyboardFocus.HoldsAsync(host.A11y, id, held.Value.Identity, deadline).ConfigureAwait(false)
                    || await KeyboardFocus.HoldsAsync(host.A11y, held.Value.Identity, id, deadline).ConfigureAwait(false)));
        }

        /// <summary>
        /// Clicks the middle of an element with one of these roles, or a selected one with one of the others, where the click can only land in it: it is on screen, in its
        /// window, and nothing beside it claims the same place. Null when that does not hold.
        /// </summary>
        private async Task<Outcome?> ClickInItAsync(ElementIdentity id, IReadOnlyList<Role> roles, IReadOnlyList<Role>? selected = null)
        {
            if (host.Input is null || host.Capture is null) return null;
            var nodes = (await host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, CancellationToken.None).ConfigureAwait(false)).Nodes;
            var at = Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == id.Key, -1);
            if (at < 0 || !(roles.Contains(nodes[at].Role.Role) || (selected?.Contains(nodes[at].Role.Role) == true && nodes[at].States.Present.Contains(State.Selected))) || !Shown(nodes[at])) return null;
            var box = nodes[at].Bounds.Value;
            double x = box.X + box.Width / 2, y = box.Y + box.Height / 2;
            if (Shared(nodes, at, x, y) || await OnCaptureAsync(x, y, null, ShootAsync(id.Window)).ConfigureAwait(false) is not { } point) return null;
            if (await ArriveAsync(id.Window).ConfigureAwait(false)) return await ClickInItAsync(id, roles, selected).ConfigureAwait(false);
            return await host.Input.SendAsync(new ClickInput(point), id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Gives an element the keyboard and presses space. Null when the element itself does not show that it has it: the
        /// space would go to another one.
        /// </summary>
        private async Task<Outcome?> SpaceOnItAsync(LiveElement live, ElementIdentity id, Outcome refused)
        {
            if (host.Input is null) return null;
            if (await FocusFirstAsync(live, id, refused.Route).ConfigureAwait(false) is { } unfocused) return unfocused.Outcome;
            if (await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false) is not { } node || !node.States.Present.Contains(State.Focused)) return null;
            return await host.Input.SendAsync(new KeyChordInput([], Key.Space) { Field = id }, id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Turns over a box that has no action and no state with a click (physical-vocabulary.yaml <c>act.crossed_boxes</c>). The
        /// box that then has the focus is the one that was hit.
        /// </summary>
        private async Task<Outcome> ClickBoxAsync(ElementIdentity id, Outcome refused)
        {
            refused = refused with { Hint = "The app offers no way to turn this box over, and its place is not certain. Click it in a picture." };
            if (host.Input is null || host.Capture is null) return refused;
            async Task<(ObservedNode Box, List<ObservedNode> Group, ObservedNode Around)?> LookAsync()
            {
                var nodes = (await host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, CancellationToken.None).ConfigureAwait(false)).Nodes;
                return nodes.FirstOrDefault(n => n.Identity.Key == id.Key) is { Parent: { } parent } box
                    ? (box, nodes.Where(n => n.Parent == parent && n.Role.Role == box.Role.Role && n.Bounds.IsKnown).ToList(), nodes[parent]) : null;
            }
            if (await LookAsync().ConfigureAwait(false) is not ({ } box, { } group, { } around) || !Shown(box) || !around.Bounds.IsKnown
                || CrossedBoxes.PointIn(box.Bounds.Value, [.. group.Where(n => n.Identity.Key != id.Key).Select(n => n.Bounds.Value)], around.Bounds.Value) is not var (x, y)
                || await OnCaptureAsync(x, y, null, ShootAsync(id.Window)).ConfigureAwait(false) is not { } point) return refused;
            if (await ArriveAsync(id.Window).ConfigureAwait(false)) return await ClickBoxAsync(id, refused).ConfigureAwait(false);
            var clicked = await host.Input.SendAsync(new ClickInput(point), id.Window, host.Settings.Allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (clicked.Delivery == Delivery.NotDelivered || clicked.Effect == ActionEffect.Refused) return clicked;
            _touched.Add(id.Window);
            clicked = clicked with { Route = $"{refused.Route}:{clicked.Route}", Hint = "The app does not say what this box became: see it in a picture." };
            ObservedNode? hit = null;
            var tries = 0;
            for (var until = DateTimeOffset.UtcNow + Readback.Window; hit?.Identity.Key != id.Key && !Readback.Over(until, tries) && !deadline.Expired; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
                hit = (await LookAsync().ConfigureAwait(false))?.Group.FirstOrDefault(n => n.States.Present.Contains(State.Focused));
            return hit is null || hit.Identity.Key == id.Key ? clicked
                : clicked with { Effect = ActionEffect.Partial, Evidence = [new("focus", $"the click went to {_refs.Element(hit.Identity)} \"{hit.Name.ValueOr("")}\"")], Hint = $"{_refs.Element(hit.Identity)} may have been turned over instead: see it in a picture." };
        }

        /// <summary>The ref of the one box in the row this element is a part of; null when there is none, or several.</summary>
        private async Task<string?> RowBoxAsync(ElementIdentity id, CancellationToken ct)
        {
            var nodes = (await host.A11y.ReadTreeAsync(id.Window, new TreeQuery(), deadline, ct).ConfigureAwait(false)).Nodes;
            var at = Enumerable.Range(0, nodes.Count).FirstOrDefault(i => nodes[i].Identity.Key == id.Key, -1);
            return at >= 0 && NearLabels.RowOf(nodes, at).Where(i => nodes[i].Role.Role == Role.Checkbox).Take(2).ToList() is [var box] ? _refs.Element(nodes[box].Identity) : null;
        }

        /// <summary>
        /// A press, toggle, check or uncheck the app would not hear through accessibility (physical-vocabulary.yaml
        /// <c>act.click_instead</c>, <c>act.space_instead</c>): a click or a space, then whether the control turned over.
        /// </summary>
        private async Task<Outcome> ClickInsteadAsync(LiveElement live, ElementIdentity id, AccessibleAction action, Outcome refused)
        {
            async Task<bool?> OnAsync() => await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false) is { } node ? Readback.IsOn(node.States, Readback.OnStates) : null;
            var seen = await Choices.NodeAsync(host.A11y, id, deadline, CancellationToken.None).ConfigureAwait(false);
            var before = seen is null ? null : Readback.IsOn(seen.States, Readback.OnStates);
            var byKey = ActRules.SpaceInsteadNativeRoles.Contains(seen?.NativeRole);
            if ((byKey ? await SpaceOnItAsync(live, id, refused).ConfigureAwait(false) : await ClickInItAsync(id, ActRules.ClickInsteadRoles).ConfigureAwait(false)) is not { } clicked) return refused;
            if (clicked.Delivery == Delivery.NotDelivered || clicked.Effect == ActionEffect.Refused) return clicked;
            _touched.Add(id.Window);
            var after = before;
            var tries = 0;
            for (var until = DateTimeOffset.UtcNow + Readback.Window; before is not null && (after = await OnAsync().ConfigureAwait(false)) == before && !Readback.Over(until, tries) && !deadline.Expired;)
                await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false);
            clicked = clicked with { Route = $"{refused.Route}:{clicked.Route}" };
            return before is null || after is null ? clicked
                : after != before ? clicked with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [new("state_readback", $"{(before.Value ? "on" : "off")} -> {(after.Value ? "on" : "off")}")] }
                // A press may do its work without turning anything over.
                : action == AccessibleAction.Press ? clicked : clicked with { Effect = ActionEffect.SuspectedNoop, Evidence = [new("state_readback", "unchanged")] };
        }

        /// <summary>
        /// For keys and text without a target: keyboard focus must be shown to be in the current window. Focus in another
        /// window (a dialog that opened) is window_changed, and focus that cannot be read is focus_unproven: input would land
        /// where nothing proves it should. A step that named no window follows the keyboard when the current window has closed.
        /// After a click into the window it goes where the click put it: then the window itself
        /// is the answer.
        /// </summary>
        private async Task<(ElementIdentity? Id, StepRun? Fail)> FocusedInCurrentAsync(string route, bool named, CancellationToken ct)
        {
            if (_current is not { } current)
                return (null, new(Outcome.Refused(RefusalCode.FocusUnproven, route, "The batch has no current window; start it in one, or give the step a target.")));
            // Read for the formats a moment ago, and nothing was heard of any app since.
            var focused = _focus is { } read && read.Heard == _feed?.Count ? read.On : await host.A11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
            if (!focused.IsKnown && host.State.Clicked == current
                && (await host.A11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.FirstOrDefault(w => w.Id == current) is { } clicked && clicked.Focused.IsTrue())
                return (new ElementIdentity(current, current.Value, new Dictionary<string, string>()), null);
            // A step before this one may still be moving it (physical-vocabulary.yaml act.focus_moving).
            var until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(ActRules.FocusMovingWithinMs);
            for (var tries = 0; !focused.IsKnown && _emitted && !Readback.Over(until, tries) && !deadline.Expired; tries++)
            {
                await Task.Delay(Readback.Pause(tries), ct).ConfigureAwait(false);
                focused = await host.A11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
            }
            if (!focused.IsKnown)
                return (null, new(Outcome.Refused(RefusalCode.FocusUnproven, route, $"Keyboard focus could not be read ({focused.Reason}); nothing sent. Give the step a target (the element the input is for).")));
            var id = focused.Value!.Identity;
            // The window closed after the last look, and the keyboard went back to the one behind it.
            if (id.Window != current && !named)
            {
                _looked = null;
                if (Behind(current, await LookedAsync(ct).ConfigureAwait(false)) == id.Window) { Now(id.Window); return (id, null); }
            }
            if (id.Window != current)
                return (null, new(Outcome.Refused(RefusalCode.WindowChanged, route,
                    $"Keyboard focus is in {_refs.Window(id.Window)}, not {_refs.Window(current)}; nothing sent. Activate the window the input is for, or target an element in it."), Window: id.Window));
            return (id, null);
        }

        /// <summary>
        /// For typed fields still waiting: when keyboard focus is somewhere else now, the field's value decides committed
        /// (it held, or the app put its own back). Focus that cannot be read decides nothing.
        /// </summary>
        private async Task ResolveCommitsAsync(List<ActStepResult> results, CancellationToken ct)
        {
            if (_pending.Count == 0) return;
            var budget = deadline.Expired ? Deadline.After(TimeSpan.FromSeconds(2)) : deadline;
            var focused = await host.A11y.FocusedAsync(budget, ct).ConfigureAwait(false);
            if (!focused.IsKnown) return;
            var here = focused.Value!.Identity.Key;
            for (var k = _pending.Count - 1; k >= 0; k--)
            {
                var (index, field) = _pending[k];
                if (field.Field.Key == here) continue;
                var state = field.InEditor
                    ? await Commits.AfterEditorClosedAsync(host.A11y, field.Field, field.Value, budget, ct).ConfigureAwait(false)
                    : await Commits.AfterFocusLeftAsync(host.A11y, field.Field, field.Value, budget, ct).ConfigureAwait(false);
                if (state is null && field.InEditor) continue; // the editor may still be open: a later step can end the edit
                _pending.RemoveAt(k);
                if (state is null) continue;
                results[index] = results[index] with
                {
                    Committed = ResultInfo.Token(state.Value),
                    Warning = state == CommitState.NotCommitted
                        ? $"After focus left the field it no longer holds what was typed: the app did not keep it. {results[index].Warning}".Trim()
                        : results[index].Warning,
                };
            }
        }

        private WindowSystem System() => host.Windows?.System ?? host.A11y.Platform switch
        {
            AccessibilityPlatform.Uia => WindowSystem.Windows,
            AccessibilityPlatform.Ax => WindowSystem.MacOS,
            _ => WindowSystem.LinuxX11,
        };

        private ActStepResult View(int index, string kind, StepRun run, bool stops)
        {
            var o = run.Outcome;
            string? warning = run.Note;
            if (!stops && o.Effect == ActionEffect.SuspectedNoop)
                warning = "The readable state did not change; the step may have done nothing. " + (o.Hint ?? "");
            ComputerError? error = run.Error;
            if (error is null && o.Refusal is { } code) error = new(RefusalInfo.Token(code), o.Hint ?? RefusalInfo.Meaning(code));
            if (error is null && stops) error = new(ResultInfo.Token(o.Effect), o.Hint ?? "The step's read-back did not show its effect.");
            return new ActStepResult
            {
                Index = index,
                Step = kind,
                Target = run.Target,
                Cell = _cell,
                Window = run.Window is { } w ? _refs.Window(w) : null,
                Delivery = ResultInfo.Token(o.Delivery),
                Effect = ResultInfo.Token(o.Effect),
                Retry = error is null ? null : ResultInfo.Token(o.Retry),
                Route = o.Route,
                Evidence = o.Evidence.Count > 0 ? o.Evidence.Select(e => new EvidenceView(e.Kind, e.Detail)).ToList() : null,
                Typing = o.Typing is { } t ? new TypingView(ResultInfo.Token(t), o.Count?.Arrived, o.Count?.Of) : null,
                Committed = o.Committed is { } c ? ResultInfo.Token(c) : null,
                Matched = run.Matched,
                Warning = warning?.Trim() is { Length: > 0 } wt ? wt : null,
                Error = error,
            };
        }

        /// <summary>
        /// Waits until the app is done with the last input; false when nothing was heard of it. The silence of an app that was
        /// never heard says nothing, so it gets all the time a late change takes.
        /// </summary>
        private async Task<bool> SettleAsync(CancellationToken ct)
        {
            if (_feed is null) { await Task.Delay(LateChange, ct).ConfigureAwait(false); return false; }
            var speaks = _looked!.Windows.Any(w => _touched.Contains(w.Id) && _feed.LastFrom(w.ProcessId) is not null);
            var heard = await _feed.SettleAsync(host.State.LastInput, Deadline.After(speaks ? FirstChange : LateChange), Quiet, ct, _sent).ConfigureAwait(false);
            if (heard == SettleResult.StillChanging) await _feed.SettleAsync(host.State.LastInput, Deadline.After(SettleLimit), Quiet, ct, _sent).ConfigureAwait(false);
            return heard != SettleResult.NoChange;
        }

        /// <summary>
        /// Nothing showed what the last input did. Whether to look once more: a change was heard since the reading began, or none
        /// was heard at all and there was time for a late one since. Silence is no reason not to look: what listens to the whole
        /// desktop does not hear all that an app says in one window.
        /// </summary>
        private async Task<bool> ChangesLateAsync(long heard, bool reacted, CancellationToken ct)
        {
            var left = _sent + LateChange - DateTimeOffset.UtcNow;
            if (_feed!.Count == heard && (reacted || left <= TimeSpan.Zero)) return false;
            if (_feed.Count == heard) await _feed.NextAsync(left, ct).ConfigureAwait(false);
            if (_feed.Count != heard) await SettleAsync(ct).ConfigureAwait(false);
            return true;
        }

        private const string NotAnswering = ": the app has stopped answering. It is busy, frozen or has crashed. Nothing in its windows can be read, and input to them may do nothing: " +
            "wait once in case it is busy, and do not keep trying. What it had saved (file_written) stays saved: if nothing else was left to do, the work is done.";

        private ActWindows Windows(WindowInventory before, WindowInventory after)
        {
            var was = before.Windows.Select(w => w.Id).ToHashSet();
            var now = after.Windows.Select(w => w.Id).ToHashSet();
            var opened = after.Windows.Where(w => !was.Contains(w.Id) || w.Id == _unknown).Select(w => _refs.Window(w.Id)).ToList();
            // A window missing from an incomplete listing proves nothing.
            var closedKnown = before.Complete && after.Complete;
            var closed = closedKnown ? before.Windows.Where(w => !now.Contains(w.Id)).Select(w => _refs.Window(w.Id)).ToList() : [];
            var focused = after.Windows.FirstOrDefault(w => w.Focused.IsTrue());
            foreach (var w in after.Windows.Where(w => !was.Contains(w.Id) || w.Id == _unknown)) _touched.Add(w.Id);
            // What this result names, the conversation knows from now on.
            var told = host.Observed.Told;
            foreach (var w in after.Windows.Where(w => !was.Contains(w.Id) || w.Id == _unknown)) told.SeeOpened(w);
            if (closedKnown) foreach (var w in before.Windows.Where(w => !now.Contains(w.Id))) told.SeeClosed(w.Id);
            told.SeeFront(after);
            var silent = after.Windows.Where(w => w.Silent).Select(w => _refs.Window(w.Id)).ToList();
            return new ActWindows(opened, closed, focused is null ? null : _refs.Window(focused.Id), closedKnown, silent.Count == 0 ? null : string.Join(", ", silent) + NotAnswering);
        }

        /// <summary>
        /// For each touched window seen before: what changed anywhere in it since it was last seen, whatever part of it the model
        /// was reading, and the surfaces (menus, popovers, alerts) among what was added. A window that opened is read whole.
        /// The last answer: whether anything but the keyboard focus changed.
        /// </summary>
        /// <param name="ahead">Windows whose reading has begun.</param>
        private async Task<(IReadOnlyList<WindowChanges>?, IReadOnlyList<ElementView>?, bool)> ChangesAsync(IReadOnlyList<string> opened, Dictionary<WindowId, (Task<ObservedTree> Tree, DateTimeOffset At)> ahead, CancellationToken ct)
        {
            var changes = new List<WindowChanges>();
            var surfaces = new List<ElementView>();
            var moved = false;
            foreach (var window in _touched)
            {
                var reference = _refs.Window(window);
                var isNew = opened.Contains(reference);
                if (!isNew && host.Observed.Told.Whole(reference) is null) continue;
                var asked = host.Observed.Told.LastAsked(reference);
                var options = isNew ? host.Settings.Observe : host.Settings.Observe with { ChangesOnly = true, OutlineMaxChars = Math.Min(host.Settings.Observe.OutlineMaxChars, ActRules.ChangesMaxChars) };
                if (ahead.TryGetValue(window, out var begun)) options = options with { Ready = (await begun.Tree.ConfigureAwait(false), begun.At) };
                ObservedTree? walked = null;
                var walkedAt = options.Ready?.At ?? DateTimeOffset.UtcNow;
                if (host.Settings.View is not null) options = options with { Read = t => walked = t, Picture = Unpictured(host).Picture };
                var read = await ComputerObserver.RunAsync(host.A11y, host.Observed, new ObserveTree(reference) { Changes = true }, options, ct).ConfigureAwait(false);
                if (asked is not null) host.Observed.Told.Asked(asked);
                if (read.Tree is not { Changes: { } diff } tree || (diff.Baseline != "used" && !isNew)) continue;
                moved |= tree.BeyondFocus > 0;
                _turned.UnionWith(tree.TurnedOutOfSight);
                if (walked is not null)
                {
                    _trees[window] = (walked, walkedAt, diff.Form == "full");
                    if (diff.Form == "full") host.Observed.Work.SawWhole(reference);
                    _worked.UnionWith(tree.Worked);
                    _told.AddRange(tree.Elements.Select(e => e.Bounds).OfType<RectView>().Select(b => new Rect(b.X, b.Y, b.Width, b.Height)));
                }
                changes.Add(new WindowChanges(reference, tree.Outline, diff, tree.Truncated));
                var added = diff.Added.ToHashSet(StringComparer.Ordinal);
                surfaces.AddRange(tree.Elements.Where(e => added.Contains(e.Ref) && RoleInfo.TryParse(e.Role, out var role) && RoleInfo.Kind(role) == RoleKind.Surface));
            }
            return (changes.Count > 0 ? changes : null, surfaces.Count > 0 ? surfaces : null, moved);
        }

        /// <summary>What was turned on or off, or renamed, where nobody can see it.</summary>
        private readonly HashSet<string> _turned = new(StringComparer.Ordinal);

        /// <summary>Begins to read the windows touched so far that there is something to compare with of.</summary>
        private Dictionary<WindowId, (Task<ObservedTree> Tree, DateTimeOffset At)> ReadAhead(CancellationToken ct) =>
            _touched.Where(w => host.Observed.Told.Whole(_refs.Window(w)) is not null).ToDictionary(w => w,
                w => (ComputerObserver.ReadTreeAsync(host.A11y, w, host.Settings.Observe.WalkMaxNodes, Deadline.After(host.Settings.Observe.Timeout), ct).AsTask(), DateTimeOffset.UtcNow));

        private async Task LookAtFormatsAsync(CancellationToken ct)
        {
            if (!NativeTextRoutes.For(host.A11y.Platform, TextOperation.ReadFormat).Any()) return;
            var texts = new List<ElementIdentity>();
            foreach (var p in planned)
                if (p.Step is ActElementStep { Target: { } target } && _refs.TryElement(target, out var aimed)) texts.Add(aimed);
            var heard = _feed?.Count;
            var focused = await host.A11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
            if (focused.IsKnown)
            {
                texts.Insert(0, focused.Value!.Identity);
                if (heard is { } count) _focus = (focused, count);
            }
            foreach (var text in texts.DistinctBy(t => t.Key).Take(MaxFormats))
                if (await FormatAsync(text, ct).ConfigureAwait(false) is { } runs) _formats.Add((text, runs));
        }

        /// <param name="now">The runs of <see cref="_formats"/> as they are now.</param>
        private List<FormatChange>? Formatting(IReadOnlyList<TextPiece>?[] now)
        {
            var changes = new List<FormatChange>();
            foreach (var ((element, before), read) in _formats.Zip(now))
                if (read is { } after)
                    changes.AddRange(TextFormats.Changes(before, after).Select(c => new FormatChange(_refs.Element(element), ComputerObserver.Clip(c.Text), c.Change)));
            return changes.Count > 0 ? changes : null;
        }

        /// <summary>The runs of an element's text (its first page), or null when it has none or does not say.</summary>
        private async Task<IReadOnlyList<TextPiece>?> FormatAsync(ElementIdentity element, CancellationToken ct)
        {
            var live = await host.A11y.ResolveAsync(element, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown) return null;
            var length = await host.A11y.TextAsync(live.Value!, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
            if (!length.IsKnown || length.Value!.Length == 0) return null;
            var runs = await host.A11y.TextAsync(live.Value!, TextOperation.ReadFormat, new TextTarget(0, Math.Min(length.Value.Length, TextOperations.PageSize)), deadline, ct).ConfigureAwait(false);
            return runs.IsKnown && runs.Value!.Pieces is { Count: > 0 } pieces ? pieces : null;
        }

        /// <summary>On a stop: one read that shows where things are. Never an action.</summary>
        private ActNext Next(ActWindows windows)
        {
            if (windows.Opened is [var opened, ..]) return new("Observe", new ObserveTree(opened, Interactive: true));
            if (_current is { } c)
            {
                var reference = _refs.Window(c);
                return new("Observe", host.Observed.Told.LastAsked(reference) is { } last ? last with { Changes = true } : new ObserveTree(reference, Interactive: true));
            }
            return new("Observe", new ObserveWindows());
        }
    }

    // ------------------------------------------------------------------ helpers

    private static ActResult NotRun(int total, ComputerError error, int? index) => new()
    {
        Ok = false,
        Completed = 0,
        Total = total,
        StoppedAt = index,
        NotAttempted = total,
        InputEmitted = false,
        Steps = [],
        Error = error,
    };

    internal static string Os(AccessibilityPlatform platform) => platform switch
    {
        AccessibilityPlatform.Uia => "windows",
        AccessibilityPlatform.Ax => "macos",
        _ => "linux",
    };

    internal static string KindOf(ActStep step) => step switch
    {
        ActPress => "press",
        ActShowMenu => "showMenu",
        ActConfirm => "confirm",
        ActCancel => "cancel",
        ActToggle => "toggle",
        ActCheck => "check",
        ActUncheck => "uncheck",
        ActExpand => "expand",
        ActCollapse => "collapse",
        ActSelect => "select",
        ActFocus => "focus",
        ActSetValue => "setValue",
        ActIncrement => "increment",
        ActDecrement => "decrement",
        ActScroll => "scroll",
        ActScrollIntoView => "scrollIntoView",
        ActType => "type",
        ActSelectText => "selectText",
        ActSelectRange => "selectRange",
        ActSetCaret => "setCaret",
        ActKeys => "keys",
        ActMenu => "menu",
        ActClick => "click",
        ActScrollAt => "scrollAt",
        ActDrag => "drag",
        ActHover => "hover",
        ActActivate => "activate",
        ActMinimize => "minimize",
        ActMaximize => "maximize",
        ActRestore => "restore",
        ActClose => "close",
        ActPlace => "place",
        ActOpen => "open",
        ActSetClipboard => "setClipboard",
        ActWait => "wait",
        _ => step.GetType().Name,
    };

    private static AccessibleAction? ActionOf(ActStep step) => step switch
    {
        ActPress => AccessibleAction.Press,
        ActShowMenu => AccessibleAction.ShowMenu,
        ActConfirm => AccessibleAction.Confirm,
        ActCancel => AccessibleAction.Cancel,
        ActToggle => AccessibleAction.Toggle,
        ActCheck => AccessibleAction.Check,
        ActUncheck => AccessibleAction.Uncheck,
        ActExpand => AccessibleAction.Expand,
        ActCollapse => AccessibleAction.Collapse,
        ActSelect => AccessibleAction.Select,
        ActFocus => AccessibleAction.Focus,
        ActSetValue => AccessibleAction.SetValue,
        ActIncrement => AccessibleAction.Increment,
        ActDecrement => AccessibleAction.Decrement,
        ActScroll => AccessibleAction.Scroll,
        ActScrollIntoView => AccessibleAction.ScrollIntoView,
        _ => null,
    };

    private static WindowSubject? SubjectOf(ActStep step) => step switch
    {
        ActActivate => WindowSubject.Activate,
        ActMinimize => WindowSubject.Minimize,
        ActMaximize => WindowSubject.Maximize,
        ActRestore => WindowSubject.Restore,
        ActClose => WindowSubject.Close,
        ActPlace => WindowSubject.MoveResize,
        _ => null,
    };
}
