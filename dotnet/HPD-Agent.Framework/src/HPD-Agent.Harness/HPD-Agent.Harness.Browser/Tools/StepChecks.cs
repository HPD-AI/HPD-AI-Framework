using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// What can be said of a list of steps, a look or a picture without a browser. All of it is looked at before the first step is done, so that a list with a mistake sends nothing.
/// What the page has to say (is it there, can it be used) is not asked here.
/// </summary>
internal static partial class StepChecks
{
    public const int MaxSteps = 64, MaxTyped = 20_000, MaxWaitMs = 60_000, MaxRows = 2_000, MaxMatches = 100, MaxTableRows = 200;

    /// <summary>The mistakes of a list, by the index of the step; empty when there is none.</summary>
    public static IReadOnlyDictionary<int, BrowserError> Of(IReadOnlyList<BrowserStep> steps, int most = MaxSteps)
    {
        var wrong = new SortedDictionary<int, BrowserError>();
        if (steps.Count > most) wrong[most] = Wrong($"A call has at most {most} steps, and this one has {steps.Count}.", "Send the rest in another call.");
        var typed = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            typed += steps[i] switch { TypeStep t => t.Text?.Length ?? 0, FillStep f => f.Fields.Sum(static x => x is ValueField v ? v.Value.Length : 0), _ => 0 };
            if (Of(steps[i]) is { } error) wrong.TryAdd(i, error);
            else if (typed > MaxTyped) wrong.TryAdd(i, Wrong($"A call writes at most {MaxTyped} characters.", "Split the text over several calls."));
        }
        return wrong;
    }

    public static BrowserError? Of(BrowserStep step)
    {
        if (step.Tab is { } tab && !(tab == NewTab ? step is NavigateStep : TabName().IsMatch(tab)))
            return tab == NewTab ? Wrong("Only navigate opens a new tab.", "{\"step\": \"navigate\", \"tab\": \"new\", \"to\": \"https://...\"}") : Wrong($"'{tab}' is no name of a tab.", "Tabs are named in every answer, e.g. \"t2\"; \"new\" opens one.");
        return step switch
        {
            NavigateStep s => (s.To is null && s.Size is null ? Wrong("It is not said where to.", "Give to, size or both.") : null) ?? (s.To is null ? (s.Tab == NewTab ? Wrong("A new tab needs an address.", "{\"step\": \"navigate\", \"tab\": \"new\", \"to\": \"https://...\"}") : null) : To(s)) ?? Size(s.Size) ?? (s.Browser is not null && s.Tab != NewTab ? Wrong("A browser is chosen for a new tab only.", "Add \"tab\": \"new\".") : null),
            ClickStep s => At(s.On) ?? OneOf("button", s.Button, "left", "right", "middle") ?? Between("count", s.Count, 1, 3) ?? Modifiers(s.Modifiers),
            FillStep s => Fields(s),
            TypeStep s => string.IsNullOrEmpty(s.Text) && s.Keys is null && !(s.Replace && s.Text is not null) ? Wrong("There is nothing to type.", "Give text, keys or both.") : (s.Keys is { } keys ? Chord(keys) : null) ?? Thing(s.On, "on") ?? (s.Replace && (s.On is null || s.Text is null) ? Wrong("replace needs on and text: what shall be replaced, and by what.", null) : null),
            HoverStep s => At(s.On),
            DragStep s => At(s.On) ?? At(s.To, "to") ?? Modifiers(s.Modifiers) ?? (s.On.Capture is { } from && s.To.Capture is { } into && from != into ? Wrong("The two points are of two pictures.", "Take both from the newer one.") : null),
            ScrollStep s => s.To is not null == (s.Down is not null || s.Right is not null)
                ? Wrong("Scroll either to something or by screens.", "Give to, or down and right.")
                : Thing(s.To, "to") ?? (s.On is null ? null : At(s.On)) ?? Screens("down", s.Down) ?? Screens("right", s.Right) ?? Modifiers(s.Modifiers),
            WaitStep s => Said("address", s.Address) is { } empty ? empty : s.On is not null && s.Address is not null
                ? Wrong("Wait for one thing at a time.", "Give on or address, and another wait for the other.")
                : s.Gone && s.On is null && s.Address is null ? Wrong("It is not said what shall be gone.", "Give on or address.")
                : Thing(s.On, "on") ?? (s.TimeoutMs is { } ms ? Between("timeoutMs", ms, 1, MaxWaitMs) : null),
            CollectStep s => Thing(s.On, "on") ?? Thing(s.More, "more") ?? Between("limit", s.Limit, 1, MaxRows) ?? From(s.From),
            HandOverStep s => Words("why", s.Why),
            ScriptStep s => Words("code", s.Code) ?? Thing(s.On, "on"),
            RawStep s => Words("method", s.Method) ?? (s.Params is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) } ? Wrong("params is an object.", "{\"step\": \"send\", \"method\": \"...\", \"params\": {...}}") : null),
            _ => null,
        };
    }

    public static BrowserError? Of(BrowserLook look)
    {
        if (look.Tab is { } tab && !TabName().IsMatch(tab)) return Wrong($"'{tab}' is no name of a tab.", "Tabs are named in every answer, e.g. \"t2\".");
        return look switch
        {
            TreeLook s => Thing(s.On, "on") ?? (s.MaxDepth is { } depth ? Between("maxDepth", depth, 1, 50) : null) ?? From(s.From),
            FindLook s => s.On is null && s.Pattern is null ? Wrong("It is not said what to look for.", "Give on, pattern or both.")
                : Thing(s.On, "on") ?? (s.On?.Ref is not null ? Wrong("find looks by words.", "To see what b12 is, use tree with it.") : null) ?? Pattern(s.Pattern) ?? Between("limit", s.Limit, 1, MaxMatches),
            TextLook s => Thing(s.On, "on") ?? From(s.From),
            TableLook s => Thing(s.On, "on") ?? Between("limit", s.Limit, 1, MaxTableRows) ?? From(s.From),
            _ => null,
        };
    }

    /// <summary>A picture: of a thing, of a part of an earlier one, or of all of the page.</summary>
    public static BrowserError? OfPicture(string? tab, On? on, bool whole)
    {
        if (tab is not null && !TabName().IsMatch(tab)) return Wrong($"'{tab}' is no name of a tab.", "Tabs are named in every answer, e.g. \"t2\".");
        if (on is null) return null;
        if (whole) return Wrong("A picture is of one thing or of the whole page.", "Leave out on or whole.");
        if (on.Capture is null) return Thing(on, "on");
        return on is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } && !HasWords(on) ? null : Wrong("A part of a picture needs x, y, width and height in its pixels.", "{\"capture\": \"cap-3\", \"x\": 10, \"y\": 10, \"width\": 190, \"height\": 110}");
    }

    public const string NewTab = "new";

    // ------------------------------------------------------------ things

    /// <summary>By ref or by words, or a point of a picture.</summary>
    private static BrowserError? At(On? on, string member = "on")
    {
        if (on is { Capture: null } && (on.X ?? on.Y) is not null) return Wrong($"{member} has a place and no picture.", "x and y are of a picture: {\"capture\": \"cap-3\", \"x\": 210, \"y\": 88}.");
        if (on?.Capture is null) return Thing(on, member, needed: true);
        if (Said(member + ".capture", on.Capture) is { } unnamed) return unnamed;
        // With both, as labels give them, it is the point, and the thing has to be there.
        if (HasWords(on) && Thing(on with { Capture = null, X = null, Y = null, Width = null, Height = null }, member) is { } wrong) return wrong;
        if (on.Width is not null || on.Height is not null) return Wrong($"{member} is a point here, and not a part of a picture.", "Leave out width and height.");
        return on is { X: >= 0, Y: >= 0 } ? null : Wrong($"{member} needs x and y, in the picture's pixels.", "{\"capture\": \"cap-3\", \"x\": 210, \"y\": 88}");
    }

    private static BrowserError? Thing(On? on, string member, bool needed = false, int depth = 0)
    {
        if (on is null) return needed ? Wrong($"{member} is missing.", "Give a ref, e.g. {\"ref\": \"b12\"}, or words, e.g. {\"name\": \"Search\"}.") : null;
        if (on.Capture is not null || on.X is not null || on.Y is not null || on.Width is not null || on.Height is not null)
            return Wrong($"{member} cannot be a place of a picture here.", "Give a ref or words. Only click, hover, drag and the on of scroll take a point.");
        if (!HasWords(on)) return Wrong($"{member} says nothing.", "Give a ref, e.g. {\"ref\": \"b12\"}, or words, e.g. {\"name\": \"Search\"}.");
        if (on.Ref is { } name && !RefName().IsMatch(name)) return Wrong($"'{name}' is no ref.", "Refs are in the page's text, e.g. b12. To name something by its words, use name or text.");
        if (on is { Ref: null, Role: null, Name: null, Text: null, State: null }) return Wrong($"{member} says only where, and not what.", "Add role, name or text.");
        if ((Said(member + ".name", on.Name) ?? Said(member + ".text", on.Text) ?? Known(member + ".role", on.Role, Roles) ?? Known(member + ".state", on.State, States)) is { } wrong) return wrong;
        if (on.Nth is < 0) return Wrong("nth counts from 0.", null);
        return Thing(on.In, member + ".in", depth: depth + 1);
    }

    private static bool HasWords(On on) => on.Ref is not null || on.Role is not null || on.Name is not null || on.Text is not null || on.State is not null || on.In is not null || on.Nth is not null;

    // ------------------------------------------------------------ members

    private static BrowserError? To(NavigateStep step)
    {
        if (step.To is { } word && !word.Contains(':') && word is not ("back" or "forward" or "reload"))
            return new(Refusal.UrlNotAllowed.Token(), $"'{word}' is no whole address.", "Give one with https://, or back, forward or reload.");
        if (step.To is "back" or "forward" or "reload")
            return step.Tab == NewTab ? Wrong($"A new tab cannot go {(step.To == "reload" ? "and load anew" : step.To)}.", "Give an address.") : null;
        try { BrowserSteps.CheckUrl(step.To!); return null; }
        catch (BrowserException e) { return new(e.Refusal.Token(), e.Message); }
    }

    private static BrowserError? Size(PageSize? size) => size is null ? null : Between("size.width", size.Width, 200, 4000) ?? Between("size.height", size.Height, 200, 4000);

    private static BrowserError? Fields(FillStep step)
    {
        if (step.Fields.Count == 0) return Wrong("There are no fields to fill in.", "{\"on\": {\"name\": \"Email\"}, \"value\": \"ada@example.com\"}");
        if (Thing(step.In, "in") is { } where) return where;
        for (var i = 0; i < step.Fields.Count; i++)
            if ((Thing(step.Fields[i].On, $"fields[{i}].on", needed: true) ?? step.Fields[i] switch
                {
                    FilesField { Files: var files } when files.Count == 0 || files.Any(string.IsNullOrWhiteSpace) => Wrong($"fields[{i}].files has no name of a file.", null),
                    SecretField { Secret: var name } => Words($"fields[{i}].secret", name),
                    _ => null,
                }) is { } error) return error;
        return null;
    }

    private static BrowserError? Chord(string keys)
    {
        try { KeyChord.Parse(keys); return null; }
        catch (BrowserException e) { return new(e.Refusal.Token(), e.Message); }
    }

    private static BrowserError? Modifiers(IReadOnlyList<string>? names) => names?.Select(static n => Modifier(n.ToLowerInvariant())).FirstOrDefault(static e => e is not null);

    private static BrowserError? Modifier(string name) => name == KeyChord.Primary || BrowserKeys.Modifiers.Any(m => m.Name == name) ? null
        : Wrong($"'{name}' is no key that can be held.", $"These can: {KeyChord.Primary}, {string.Join(", ", BrowserKeys.Modifiers.Select(static m => m.Name))}.");

    private static BrowserError? Pattern(string? pattern)
    {
        if (pattern is null) return null;
        if (pattern.Length == 0) return Said("pattern", pattern);
        try { _ = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase); return null; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return Wrong($"The pattern cannot be used: {e.Message}", "Look-arounds and back references are not taken."); }
    }

    private static BrowserError? OneOf(string member, string? value, params ReadOnlySpan<string> known) =>
        value is null || known.Contains(value) ? null : Wrong($"{member} '{value}' is not known.", $"It is one of {string.Join(", ", known.ToArray())}.");
    private static BrowserError? Between(string member, int value, int least, int most) => value >= least && value <= most ? null : Wrong($"{member} is {value}.", $"It is from {least} to {most}.");
    private static BrowserError? Screens(string member, double? value) => value is null or (>= -50 and <= 50) ? null : Wrong($"{member} is {value} screens.", "It is from -50 to 50.");
    private static BrowserError? Words(string member, string value) => string.IsNullOrWhiteSpace(value) ? Wrong($"{member} is empty.", null) : null;
    /// <summary>Empty words fit everything, which nobody means.</summary>
    private static BrowserError? Said(string member, string? value) => value is not null && string.IsNullOrWhiteSpace(value) ? Wrong($"{member} is empty.", "Give words, or leave it out.") : null;

    /// <summary>A role or state nobody has is never found, and waiting for it to be gone would succeed at once.</summary>
    private static BrowserError? Known(string member, string? value, IReadOnlyList<string> known) =>
        value is null || known.Contains(value) ? null : Wrong($"{member} '{value}' is not known.", Words(value, known));

    private static string Words(string value, IReadOnlyList<string> known) =>
        ReferenceEquals(known, States) ? $"States are {string.Join(", ", known)}. What is not so has none: wait with gone for a state to end." : CommandCatalog.Nearest(value, known) is { Length: > 0 } near ? $"The nearest are {string.Join(", ", near)}." : "Use the words of the page's text, such as button, link, textbox, checkbox, combobox, heading, row, table or dialog, or name and text alone.";

    private static readonly IReadOnlyList<string> Roles = Table("roles").Concat(Table("aria")).Concat(Table("ariaRoles")).Distinct().ToArray(), States = Table("states").ToArray();

    private static IEnumerable<string> Table(string name)
    {
        using var tables = JsonDocument.Parse(PageTables.Json);
        var table = tables.RootElement.GetProperty(name);
        return table.ValueKind == JsonValueKind.Array ? [.. table.EnumerateArray().Select(static r => r.GetString()!)] : [.. table.EnumerateObject().Select(static r => r.Name)];
    }

    private static BrowserError? From(int? from) => from is < 0 ? Wrong("from counts from 0.", "Give back the next of an earlier answer.") : null;
    private static BrowserError Wrong(string message, string? hint) => new(Refusal.InvalidStep.Token(), message, hint);

    [GeneratedRegex("^t[1-9][0-9]*$")] private static partial Regex TabName();
    [GeneratedRegex("^b[1-9][0-9]*$")] private static partial Regex RefName();
}
