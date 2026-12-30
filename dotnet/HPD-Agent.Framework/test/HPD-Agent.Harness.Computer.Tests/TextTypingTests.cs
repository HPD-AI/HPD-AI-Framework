using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Typing modes and outcomes (physical-vocabulary.yaml text.modes, text.outcomes) against a fake field.</summary>
public class TextTypingTests
{
    private sealed class Field(string value, bool secure = false) : IAccessibilityBackend, IInputBackend
    {
        public string Value = value;
        public Func<string, string>? Transform; // what the app makes of typed text (autocorrect, a dropped tail)
        public bool SetValueWorks = true;
        public string? WhenEmptied; // what the app puts there itself when it is emptied
        public int LateReads; // readings after typing that still show the old value, as an app that updates late
        public TimeSpan Stopped; // how long the first reading after typing takes, as when the computer stops this program
        public TimeSpan LateFor; // or how long after typing they do
        private readonly System.Diagnostics.Stopwatch _sinceTyped = new();
        public int Slow, Stalls = int.MaxValue; // each reading after typing shows this many letters more, up to there
        private int _reads;
        public string? Editor; // an open cell editor's text: typing goes there and the field shows it only once it closes
        public bool IsCell;
        public (int Start, int Length)? Selected; // typing replaces it
        public string? Shows; // what the field holds after typing, whole
        public bool Deaf; // the text never arrives
        private string? _old;
        public LiveElement Element { get; } = new RemoteTests.FakeElement(new ElementIdentity(new WindowId("w"), "f", new Dictionary<string, string>()));

        public IReadOnlyList<InputRoute> AvailableRoutes { get; set; } = [];
        public bool Refuses; // no route could send
        public int Sets;
        public ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken ct = default) => new(Evidence<bool>.Unknown("not in this fake"));

        public ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken ct = default)
        {
            if (Refuses) return new(Outcome.Refused(RefusalCode.BackgroundUnavailable, "fake.type"));
            Sent.Add((TextInput)request);
            var t = Sent[^1].Text;
            if (IsCell) { Editor = (Editor ?? "") + (Transform?.Invoke(t) ?? t); return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake.type", [])); }
            _old = Value;
            _sinceTyped.Restart();
            if (Deaf) return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake.type", []));
            var (at, over) = Selected ?? (Value.Length, 0);
            Value = Shows ?? Value[..at] + (Transform?.Invoke(t) ?? t) + Value[(at + over)..];
            return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake.type", []));
        }

        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default)
        {
            if (_old is not null && Stopped > TimeSpan.Zero) { System.Threading.Thread.Sleep(Stopped); Stopped = TimeSpan.Zero; }
            return new(new Dictionary<Property, Evidence<string>> { [Property.Value] = element.Identity.NativeId == "editor" ? Evidence<string>.Known(Editor!) : element.Identity.NativeId is ['p', _] and var p ? Evidence<string>.Known(Lines![p[1] - '0']) : secure ? Evidence<string>.Absent(TextOperations.SecureReason) : Evidence<string>.Known(_old is not null && (LateReads-- > 0 || _sinceTyped.Elapsed < LateFor) ? _old : _old is not null && Slow > 0 ? Value[..Math.Min(Value.Length, Math.Min(++_reads * Slow, Stalls))] : Value) });
        }

        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default)
        {
            if (request.Action != AccessibleAction.SetValue || !SetValueWorks) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "fake"));
            Sets++;
            Value = request.Value ?? "";
            if (WhenEmptied is not null) { Value = WhenEmptied; return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, "fake.set_value", [])); }
            return new(new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, "fake.set_value", [new("readback", "set")]));
        }

        public AccessibilityPlatform Platform { get; init; } = AccessibilityPlatform.Atspi;
        public List<TextInput> Sent { get; } = [];
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());
        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        private ObservedNode Node(ElementIdentity id, Role role) => new(0, null, 0, new RoleResolution(role, null, true, false, false),
            new StateResolution(new HashSet<State>(), new HashSet<State>(), new HashSet<State>()), Evidence<string>.Known(""), Evidence<string>.Absent(),
            Evidence<Rect>.Known(new Rect(0, 0, 10, 10)), id, null, null, new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<Property, Evidence<string>>());
        public string[]? Lines, Was; // each line is a paragraph of its own, after typing and before it; "@" is the field's own place
        private ObservedNode Paragraph(string line, int i) => line == "@" ? Node(Element.Identity, Role.Paragraph) with { Index = i }
            : Node(new ElementIdentity(new WindowId("w"), "p" + i, new Dictionary<string, string>()), Role.Paragraph) with
                { Index = i, Properties = line == "two" ? new Dictionary<Property, Evidence<string>>() : new() { [Property.Value] = line.Length == 0 ? Evidence<string>.Absent() : Evidence<string>.Known(line) } };
        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default) =>
            Lines is not null ? new(new ObservedTree(window, query.Root is not null ? [Paragraph("@", 0)] : [.. (_old is null ? Was! : Lines).Select(Paragraph)], true, null)) :
            new(new ObservedTree(window, [Node(Element.Identity, IsCell ? Role.Cell : Role.TextBox)], true, null));
        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Known(Editor is null
            ? Node(Element.Identity, IsCell ? Role.Cell : Role.TextBox)
            : Node(new ElementIdentity(new WindowId("w"), "editor", new Dictionary<string, string>()), Role.TextBox)));
        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) => new(Evidence<LiveElement>.Known(new RemoteTests.FakeElement(identity)));
        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
            operation == TextOperation.SelectRange && WhenEmptied is not null ? Select(target) : new(operation == TextOperation.ReadSelection && Selected is { } s ? Evidence<TextAnswer>.Known(new TextAnswer(Start: s.Start, Length: s.Length)) : Evidence<TextAnswer>.Absent("no text interface"));
        private ValueTask<Evidence<TextAnswer>> Select(TextTarget target)
        {
            Selected = (target.Start, target.Length);
            return new(Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length)));
        }
        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public async Task A_replace_takes_all_of_what_the_app_put_into_the_emptied_field()
    {
        var f = new Field("A1") { WhenEmptied = "Manage names" };
        (await Type(f, "B5:B6", TypingMode.Replace)).Effect.Should().Be(ActionEffect.Confirmed);
        f.Value.Should().Be("B5:B6");
    }

    private static ValueTask<Outcome> Type(Field f, string text, TypingMode mode = TypingMode.Insert) =>
        TextTyping.TypeAsync(f, f, f.Element, new WindowId("w"), text, Effect.FocusSteal, Deadline.After(TimeSpan.FromSeconds(5)), mode: mode);

    [Theory]
    [InlineData(int.MaxValue, ActionEffect.Confirmed)]
    [InlineData(400, ActionEffect.Partial)]
    internal async Task A_long_text_is_waited_for_as_long_as_more_of_it_shows_up(int stalls, ActionEffect effect)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // 50 ms between readings: 30 of them are longer than the read-back window.
        (await Type(new Field("") { Slow = 20, Stalls = stalls }, new string('x', 600))).Effect.Should().Be(effect);
        if (effect == ActionEffect.Confirmed) clock.Elapsed.Should().BeGreaterThan(Readback.Window);
    }

    [Fact]
    public async Task A_replace_that_cannot_be_typed_leaves_the_old_text()
    {
        var field = new Field("old") { Refuses = true, AvailableRoutes = InputRouteCatalog.All.Where(r => r.Id == InputRouteIds.X11XtestKeymap).ToList() };
        async Task<Outcome> Replace(Effect allowed) =>
            await TextTyping.TypeAsync(field, field, field.Element, new WindowId("w"), "new", allowed, Deadline.After(TimeSpan.FromSeconds(5)), mode: TypingMode.Replace);

        (await Replace(Effect.None)).Delivery.Should().Be(Delivery.NotDelivered);
        field.Sets.Should().Be(0, "no route may be used, so nothing is cleared");

        (await Replace(Effect.FocusSteal)).Hint.Should().Contain("holds its old text again");
        field.Value.Should().Be("old");
    }

    [Fact]
    public async Task Insert_is_confirmed_when_the_field_holds_the_text()
    {
        var f = new Field("hello");
        var o = await Type(f, " world");
        (o.Typing, o.Effect, o.Count).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed, new PartialCount(6, 6)));
    }

    [Theory]
    [InlineData("8080", "port = 8080")] // shares its last character with what it replaces
    [InlineData("3000", "port = 3000")] // the same text again
    [InlineData("30001", "port = 30001")]
    public async Task Typing_over_a_selection_is_confirmed_even_when_the_two_share_characters(string text, string value)
    {
        var f = new Field("port = 3000") { Selected = (7, 4) };
        var o = await Type(f, text);
        f.Value.Should().Be(value);
        (o.Typing, o.Effect).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed));
    }

    [Fact]
    public async Task Typing_over_a_selection_that_drops_text_says_how_much_arrived()
    {
        var o = await Type(new Field("port = 3000") { Selected = (7, 4), Transform = t => t[..3] }, "8080");
        (o.Typing, o.Count).Should().Be((TypingOutcome.Partial, new PartialCount(3, 4)));
    }

    [Fact]
    public async Task Typing_over_a_selection_that_changes_nothing_is_not_confirmed()
    {
        var o = await Type(new Field("port = 3000") { Selected = (7, 4), Deaf = true }, "8080");
        o.Effect.Should().Be(ActionEffect.SuspectedNoop);
    }

    [Theory]
    [InlineData(TypingMode.Insert)]
    [InlineData(TypingMode.Replace)]
    internal async Task Text_that_shows_a_moment_later_is_confirmed(TypingMode mode)
    {
        var o = await Type(new Field("old") { LateReads = 3 }, "Rome", mode);
        (o.Typing, o.Effect).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed));
    }

    [Fact]
    public async Task Text_is_looked_for_more_than_once_when_the_computer_stopped_this_program()
    {
        var o = await Type(new Field("old") { LateReads = 3, Stopped = Readback.Window + TimeSpan.FromMilliseconds(200) }, "Rome");
        (o.Typing, o.Effect).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed));
    }

    [Fact]
    public async Task Replace_empties_the_field_first_and_compares_the_whole_value()
    {
        var f = new Field("old text");
        var o = await Type(f, "new");
        o.Typing.Should().Be(TypingOutcome.Confirmed, "insert finds the text inside the value");
        f.Value = "old text";
        var r = await Type(f, "new", TypingMode.Replace);
        f.Value.Should().Be("new");
        (r.Typing, r.Effect).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed));
    }

    [Fact]
    public async Task A_dropped_tail_is_partial_with_the_count_that_arrived()
    {
        var f = new Field("") { Transform = t => t[..3] };
        var o = await Type(f, "abcdef");
        (o.Typing, o.Effect, o.Count, o.Refusal).Should().Be((TypingOutcome.Partial, ActionEffect.Partial, new PartialCount(3, 6), RefusalCode.TextDropped));
    }

    [Fact]
    public async Task A_long_text_goes_in_parts_where_an_apps_queue_has_an_end()
    {
        var text = string.Concat(Enumerable.Repeat("0123456789", 199)) + "123456789\ud83d\ude00" + new string('b', 2500); // the pair would lie across the end of the first part
        var f = new Field("held ") { Platform = AccessibilityPlatform.Uia };
        (await Type(f, text)).Typing.Should().Be(TypingOutcome.Confirmed);
        f.Sent.Select(s => (s.Text.Length, s.CaughtUp)).Should().Equal((1999, false), (2000, true), (502, true));
        f.Value.Should().Be("held " + text);

        f = new Field("held ") { Platform = AccessibilityPlatform.Uia, Transform = t => t[1..] }; // never all of it: the rest goes at the backend's own pace
        await Type(f, new string('a', 3000));
        f.Sent.Select(s => (s.Text.Length, s.CaughtUp)).Should().Equal((2000, false), (1000, false));

        f = new Field("held ");
        await Type(f, text);
        f.Sent.Should().ContainSingle();

        f = new Field("\n") { Platform = AccessibilityPlatform.Uia, Shows = new string('a', 2000) }; // an empty rich text's line break is gone once something is typed
        await Type(f, new string('a', 3000));
        f.Sent.Select(s => s.CaughtUp).Should().Equal(false, true);
    }

    [Fact]
    public async Task Text_that_was_seen_to_arrive_does_not_hold_back_the_next()
    {
        var f = new Field("");
        await Type(f, "one");
        f.Transform = t => t[1..];
        await Type(f, "two");
        f.Transform = null;
        await Type(f, "three");
        f.Sent.Select(s => s.CaughtUp).Should().Equal(false, true, false);
    }

    [Fact]
    public async Task A_space_that_a_page_shows_as_one_that_does_not_break_is_the_typed_space()
    {
        var f = new Field("") { Transform = t => t[..^1] + "\u00a0" };
        (await Type(f, "one two ")).Typing.Should().Be(TypingOutcome.Confirmed);
        f = new Field("");
        (await Type(f, "one\u00a0two")).Typing.Should().Be(TypingOutcome.Confirmed);
        f.Value.Should().Be("one\u00a0two", "it is typed as it was given");
    }

    [Theory]
    [InlineData(400, TypingOutcome.Confirmed)] // the app is given time for what is missing
    [InlineData(4, null)] // of a short text nothing is missing for long
    internal async Task An_app_that_shows_nothing_for_a_while_is_given_time_for_the_length_of_the_text(int length, TypingOutcome? typed)
    {
        var o = await Type(new Field("") { LateFor = TimeSpan.FromSeconds(2) }, new string('a', length));
        (o.Typing == TypingOutcome.Confirmed).Should().Be(typed == TypingOutcome.Confirmed);
    }

    [Fact]
    public async Task Autocorrect_is_contradicted_and_never_retyped()
    {
        var f = new Field("I said ") { Transform = _ => "the" };
        var o = await Type(f, "teh");
        o.Typing.Should().Be(TypingOutcome.Contradicted, "\"the\" is not a prefix of \"teh\": the app changed it");
        o.Hint.Should().Contain("Do not retype");
        f.Value.Should().Be("I said the", "typing ran once");
    }

    [Fact]
    public void Typing_in_the_middle_of_a_field_is_found_by_the_difference()
    {
        TextTyping.Inserted("hello world", "hello brave world").Should().Be("brave ");
        TextTyping.Inserted("ab", "ab").Should().BeEmpty();
        TextTyping.Inserted("", "é✓").Should().Be("é✓");
    }

    [Fact]
    public async Task A_secure_field_is_never_read_back()
    {
        var f = new Field("", secure: true);
        var o = await Type(f, "s3cret");
        (o.Typing, o.Effect).Should().Be((TypingOutcome.Unverifiable, ActionEffect.Unverifiable));
        o.Evidence.Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_refuses_when_the_field_can_neither_be_set_nor_selected()
    {
        var f = new Field("keep me") { SetValueWorks = false };
        var o = await Type(f, "x", TypingMode.Replace);
        (o.Delivery, o.Refusal).Should().Be((Delivery.NotDelivered, RefusalCode.ActionUnsupported));
        f.Value.Should().Be("keep me");
    }

    [Theory]
    [InlineData(TypingMode.Insert)]
    [InlineData(TypingMode.Replace)]
    internal async Task Text_typed_into_a_cell_is_read_back_from_the_editor_it_opens(TypingMode mode)
    {
        var f = new Field("10") { IsCell = true, SetValueWorks = false };
        var o = await Type(f, "1", mode);
        (o.Typing, o.Effect, o.Count).Should().Be((TypingOutcome.Confirmed, ActionEffect.Confirmed, new PartialCount(1, 1)));
        o.Evidence.Should().ContainSingle(e => e.Kind == TextTyping.EditorReadback);
        f.Value.Should().Be("10", "the edit is still open");
    }

    [Fact]
    public async Task An_editor_that_changes_the_text_is_contradicted()
    {
        var f = new Field("") { IsCell = true, Transform = _ => "The" };
        var o = await Type(f, "teh");
        (o.Typing, o.Effect).Should().Be((TypingOutcome.Contradicted, ActionEffect.Partial));
        o.Hint.Should().Contain("Do not retype");
    }

    [Theory] // a line break is compared as a line break, whichever characters the app keeps it as
    [InlineData("a\r\nb", "\r\n")]
    [InlineData("a\nb", "\r\n")]
    [InlineData("a\rb", "\r")]
    [InlineData("a\nb", "\n")]
    public async Task Typed_lines_are_confirmed_whatever_line_ends_the_app_keeps(string typed, string kept)
    {
        var field = new Field("x" + kept) { Transform = t => TextUnits.Lines(t).Replace("\n", kept, StringComparison.Ordinal) };
        var o = await TextTyping.TypeAsync(field, field, field.Element, new WindowId("w"), typed, Effect.None, Deadline.After(TimeSpan.FromSeconds(5)));
        (o.Typing, o.Count).Should().Be((TypingOutcome.Confirmed, new PartialCount(3, 3)));
    }

    [Theory]
    [InlineData("", "one", TypingMode.Insert, new[] { "@", "after" }, new[] { "@", "", "two", "after" }, ActionEffect.Confirmed, 8)]
    [InlineData("old", "one", TypingMode.Replace, new[] { "@", "after" }, new[] { "@", "", "two", "after" }, ActionEffect.Confirmed, 8)]
    [InlineData("tail", "twotail", TypingMode.Insert, new[] { "x", "@" }, new[] { "x", "one", "", "@" }, ActionEffect.Confirmed, 8)] // at its start: the new lines go before it
    [InlineData("ab", "aone", TypingMode.Insert, new[] { "@" }, new[] { "@", "", "twob" }, ActionEffect.Confirmed, 8)] // in its middle
    [InlineData("", "one", TypingMode.Insert, new[] { "@" }, new[] { "@", "", "tw" }, ActionEffect.Partial, 7)] // the end is missing, and said so
    [InlineData("", "one", TypingMode.Insert, new[] { "@", "old", "text" }, new[] { "@", "old", "text" }, ActionEffect.Partial, 3)] // what follows was there before
    [InlineData("", "one", TypingMode.Insert, new[] { "@" }, new[] { "@" }, ActionEffect.Unverifiable, null)] // nothing after it can be read
    [InlineData("two", "two", TypingMode.Insert, new[] { "one", "", "@" }, new[] { "one", "", "@" }, ActionEffect.SuspectedNoop, null)] // nothing arrived: the same text was there already
    internal async Task Text_of_several_lines_is_read_back_from_the_paragraphs_it_made(string before, string after, TypingMode mode, string[] was, string[] lines, ActionEffect effect, int? arrived)
    {
        var field = new Field(before) { Shows = after, Was = was, Lines = lines };
        var done = await TextTyping.TypeAsync(field, field, field.Element, new WindowId("w"), "one\n\ntwo", Effect.None, Deadline.After(TimeSpan.FromSeconds(5)), mode: mode);
        (done.Effect, done.Count?.Arrived).Should().Be((effect, arrived));
        (done.Refusal == RefusalCode.TextDropped).Should().Be(effect == ActionEffect.Partial);
    }

    [Fact]
    public void What_was_never_read_is_unknown() => default(Evidence<string>).IsUnknown.Should().BeTrue();
}
