using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// A date or time field made of number parts, set from one ISO value (physical-vocabulary.yaml <c>act.date_parts</c>). The
/// parts are told apart by the range each reports: their labels are in the user's language, their order is the locale's.
/// </summary>
internal static class DateFields
{
    public const string Route = "set_value:date_parts";
    public const string Format = "Give it as 2027-03-14, 2027-03-14T14:30, 2027-03 or 14:30, whatever order the field shows.";
    private static readonly string[] Dates = ["yyyy-MM-dd"], Months = ["yyyy-MM"], Times = ["HH:mm", "HH:mm:ss"],
        Both = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"];
    private static readonly DatePart[] DateParts = [DatePart.Year, DatePart.Month, DatePart.Day];
    /// <summary>The order the parts are typed in: the day last of the date, so a field never sees 31 in a shorter month.</summary>
    private static readonly DatePart[] Order = [DatePart.Year, DatePart.Month, DatePart.Day, DatePart.Hour24, DatePart.Hour12, DatePart.Minute, DatePart.Second, DatePart.Meridiem];

    /// <summary>A value to set: what it names, and the moment it is.</summary>
    public readonly record struct When(DateTime At, bool HasDay, bool HasMonth, bool HasTime);

    /// <summary>One part of the field. <paramref name="Words"/>: a half of the day that is text, which only the hour can set.</summary>
    public sealed record Slot(DatePart Part, ObservedNode Node, double Least, bool Words = false);

    public static When? Parse(string text)
    {
        text = text.Trim();
        DateTime? Read(string[] formats) => DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        return Read(Dates) is { } d ? new(d, true, true, false)
            : Read(Both) is { } b ? new(b, true, true, true)
            : Read(Months) is { } m ? new(m, false, true, false)
            : Read(Times) is { } t ? new(t, false, false, true) : null;
    }

    /// <summary>The field's number parts, in the order it shows them.</summary>
    public static async Task<List<ObservedNode>> PartsAsync(IAccessibilityBackend a11y, ElementIdentity field, Deadline deadline, CancellationToken ct) =>
        [.. (await a11y.FindAsync(field.Window, new ElementSearch(Root: field, Roles: new HashSet<Role> { Role.SpinButton, Role.TextBox }, Limit: 20,
            Properties: new HashSet<Property> { Property.Value, Property.Range }), deadline, ct).ConfigureAwait(false)).Matches.Where(n => n.Identity.Key != field.Key)];

    /// <summary>What each part is; null when one fits nothing or month and hour cannot be told apart.</summary>
    public static List<Slot>? Read(IReadOnlyList<(ObservedNode Node, string? Range)> parts)
    {
        // One text part beside the numbers can only be the half of the day; it stands where the clock is.
        var words = parts.Where(p => p.Node.Role.Role == Role.TextBox).ToList();
        if (words.Count > 1) return null;
        var numbers = parts.Where(p => p.Node.Role.Role == Role.SpinButton).ToList();
        if (Numbers(numbers, words.Count == 1) is not { } slots) return null;
        return words.Count == 0 ? slots : [.. slots, new(DatePart.Meridiem, words[0].Node, 0, Words: true)];
    }

    private static List<Slot>? Numbers(List<(ObservedNode Node, string? Range)> parts, bool words)
    {
        var ranges = parts.Select(p => Bounds(p.Range)).ToList();
        if (parts.Count < 2 || ranges.Any(r => r is null)) return null;
        bool Fits(DatePart part, double most) => DatePartRules.Kinds.First(k => k.Part == part) is var k && most >= k.Least && most <= k.Most;
        var dated = ranges.Any(r => Fits(DatePart.Year, r!.Value.Most) || Fits(DatePart.Day, r.Value.Most));
        var slots = new List<Slot>();
        for (var i = 0; i < parts.Count; i++)
        {
            var (least, most) = ranges[i]!.Value;
            var kind = DatePartRules.Kinds.Where(k => most >= k.Least && most <= k.Most && slots.All(s => s.Part != k.Part) && (dated || k.Part != DatePart.Month)).Select(k => (DatePart?)k.Part).FirstOrDefault();
            if (kind is null) return null;
            slots.Add(new(kind.Value, parts[i].Node, least));
        }
        // An hour read as the month would stand apart from the day and the year.
        var date = Enumerable.Range(0, slots.Count).Where(i => DateParts.Contains(slots[i].Part)).ToList();
        if (date.Count > 0 && date[^1] - date[0] != date.Count - 1) return null;
        // A 12-hour clock without its half of the day would take 14:30 for 2:30.
        if (slots.Any(s => s.Part == DatePart.Hour12) != (words || slots.Any(s => s.Part == DatePart.Meridiem))) return null;
        return slots;
    }

    /// <summary>
    /// Whether the parts say nothing of their ranges and could be asked: they are as many as the value has, so that no other
    /// element's numbers are changed by it.
    /// </summary>
    public static bool CanAsk(IReadOnlyList<(ObservedNode Node, string? Range)> parts, When when)
    {
        var numbers = parts.Where(p => p.Node.Role.Role == Role.SpinButton).ToList();
        var words = parts.Count - numbers.Count;
        if (numbers.Select(p => p.Range).Distinct().Count() > 1 || words > (when.HasTime ? 1 : 0)) return false;
        var date = when.HasDay ? 3 : when.HasMonth ? 2 : 0;
        return numbers.Count == date + (when.HasTime ? 2 : 0) || when.HasTime && numbers.Count == date + 3;
    }

    /// <summary>
    /// The range of a part by what the End key makes of it: its largest value. A year has no end to go to, and stays as it was.
    /// </summary>
    public static async Task<(string? Range, Outcome? Refused)> AskAsync(IAccessibilityBackend a11y, ElementIdentity part, Func<ElementIdentity, Key, Task<Outcome>> press, Deadline deadline, CancellationToken ct)
    {
        async Task<string?> ReadAsync() => await a11y.ResolveAsync(part, deadline, ct).ConfigureAwait(false) is { IsKnown: true } live
            && (await a11y.ReadPropertiesAsync(live.Value!, [Property.Value], deadline, ct).ConfigureAwait(false))[Property.Value] is { IsKnown: true } v ? v.Value : null;
        var before = await ReadAsync().ConfigureAwait(false);
        var sent = await press(part, Key.End).ConfigureAwait(false);
        if (sent.Delivery == Delivery.NotDelivered) return (null, sent);
        string? now;
        var tries = 0;
        for (var until = DateTimeOffset.UtcNow + Readback.Window; (now = await ReadAsync().ConfigureAwait(false)) == before && DateTimeOffset.UtcNow < until && !deadline.Expired;)
            await Task.Delay(Readback.Pause(tries++), ct).ConfigureAwait(false);
        var most = double.TryParse(now, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;
        if (now == before && (most == 0 || most > 59)) return ("1..9999", null);
        return (PropertyFormat.Range(most is 11 or 23 or 59 ? 0 : 1, most), null);
    }

    /// <summary>The number each part takes, in typing order; null with the reason when the value and the field do not match.</summary>
    public static List<(Slot Slot, int Number)>? Plan(IReadOnlyList<Slot> slots, When when, out string? why)
    {
        bool Has(DatePart p) => slots.Any(s => s.Part == p);
        var time = slots.Any(s => !DateParts.Contains(s.Part));
        why = slots.Any(s => DateParts.Contains(s.Part)) != when.HasMonth ? when.HasMonth ? "the field is a time, and the value has a date" : "the field has a date, and the value has none"
            : Has(DatePart.Day) && !when.HasDay && when.HasMonth ? "the field has a day, and the value has none"
            : !Has(DatePart.Day) && when.HasDay ? "the value has a day, and the field has none"
            : time != when.HasTime ? time ? "the field also has a time, and the value has none" : "the field has no time, and the value has one"
            : !Has(DatePart.Second) && when.At.Second != 0 ? "the field has no seconds"
            : null;
        if (why is not null) return null;
        int Number(Slot s) => s.Part switch
        {
            DatePart.Year => when.At.Year,
            DatePart.Month => when.At.Month,
            DatePart.Day => when.At.Day,
            DatePart.Hour24 => s.Least >= 1 && when.At.Hour == 0 ? 24 : when.At.Hour,
            DatePart.Hour12 => when.At.Hour % 12 is var h && h == 0 && s.Least >= 1 ? 12 : h,
            DatePart.Minute => when.At.Minute,
            DatePart.Second => when.At.Second,
            _ => (int)s.Least + when.At.Hour / 12,
        };
        return [.. slots.OrderBy(s => Array.IndexOf(Order, s.Part)).Select(s => (s, Number(s)))];
    }

    /// <summary>As it is typed: two digits, a year four, so that a part does not wait for another digit.</summary>
    public static string Digits(DatePart part, int number) => number.ToString(part == DatePart.Year ? "D4" : "D2", CultureInfo.InvariantCulture);

    /// <summary>
    /// Sets the field. <paramref name="type"/> puts text into one part with the keyboard, <paramref name="press"/> sends it a key.
    /// </summary>
    public static async Task<Outcome> SetAsync(IAccessibilityBackend a11y, IReadOnlyList<(Slot Slot, int Number)> plan, string value,
        Func<ElementIdentity, string, Task<Outcome>> type, Func<ElementIdentity, Key, Task<Outcome>> press, Deadline deadline, CancellationToken ct)
    {
        async Task<(string? Value, string? Number)> ReadAsync(Slot s)
        {
            if (await a11y.ResolveAsync(s.Node.Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true } live) return (null, null);
            var read = await a11y.ReadPropertiesAsync(live.Value!, [Property.Value, Property.Number], deadline, ct).ConfigureAwait(false);
            string? Of(Property p) => read.TryGetValue(p, out var v) && v.IsKnown ? v.Value : null;
            return (Of(Property.Value), Of(Property.Number));
        }
        async Task<string?> NowAsync(Slot s) => (await ReadAsync(s).ConfigureAwait(false)).Value;
        // A part can read as a word (AM) and still say where in its range it stands.
        async Task<bool> HoldsAsync(Slot s, int n) => await ReadAsync(s).ConfigureAwait(false) is var (value, number) && (SameNumber(value, n) || s.Part == DatePart.Meridiem && SameNumber(number, n));

        // A half of the day in words follows the hour: 00 is the first, 13 the second, whatever either is called.
        string? half = null;
        var inWords = plan.Where(p => p.Slot.Words).Select(p => p.Slot).FirstOrDefault();
        if (inWords is not null)
        {
            var hour = plan.First(p => p.Slot.Part == DatePart.Hour12).Slot;
            var late = plan.First(p => p.Slot == inWords).Number == 1;
            var primed = await type(hour.Node.Identity, late ? "13" : "00").ConfigureAwait(false);
            if (primed.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain) return primed;
            if (!await UntilAsync(() => HoldsAsync(hour, late ? 1 : 12)).ConfigureAwait(false))
                return new(Delivery.DeliveredUnverified, ActionEffect.Partial, Route, [new("value_readback", $"the hour reads {await NowAsync(hour).ConfigureAwait(false) ?? "nothing"}")],
                    Hint: "The hour does not take a 24-hour number, so the half of the day could not be set; set the parts one by one.") { Committed = CommitState.Unproven };
            half = await NowAsync(inWords).ConfigureAwait(false);
            plan = [.. plan.Where(p => p.Slot != inWords)];
        }

        // 0 is also what an empty part reads as: a part that should be 0 is typed always.
        var open = new List<(Slot Slot, int Number)>();
        foreach (var p in plan)
            if (p.Number == 0 || !await HoldsAsync(p.Slot, p.Number).ConfigureAwait(false)) open.Add(p);
        if (open.Count == 0 && half is null) return new(Delivery.NotDelivered, ActionEffect.Confirmed, Route, [new("value_readback", $"already {value}")]);

        var sent = inWords is not null;
        foreach (var (slot, number) in open)
        {
            Outcome o;
            if (slot.Part == DatePart.Meridiem)
            {
                // Its letters are the language's; the key goes round its two values, from an empty part too.
                o = await press(slot.Node.Identity, Key.Up).ConfigureAwait(false);
                for (var i = 0; i < 2 && o.Delivery != Delivery.NotDelivered && !await UntilAsync(() => HoldsAsync(slot, number)).ConfigureAwait(false); i++)
                    o = await press(slot.Node.Identity, Key.Up).ConfigureAwait(false);
            }
            else o = await type(slot.Node.Identity, Digits(slot.Part, number)).ConfigureAwait(false);
            if (o.Delivery == Delivery.NotDelivered && o.Effect == ActionEffect.Refused)
                return sent ? o with { Delivery = Delivery.DeliveredUnverified, Hint = $"The field is only partly set: the {Name(slot.Part)} was refused. {o.Hint}" } : o;
            sent = true;
            if (o.Delivery == Delivery.DeliveryUncertain) return o;
        }

        var wrong = new List<string>();
        foreach (var (slot, number) in plan)
            if (!await UntilAsync(() => HoldsAsync(slot, number)).ConfigureAwait(false))
                wrong.Add($"the {Name(slot.Part)} reads {await NowAsync(slot).ConfigureAwait(false) ?? "nothing"} instead of {number}");
        if (inWords is not null && await NowAsync(inWords).ConfigureAwait(false) is var last && last != half) wrong.Add($"the half of the day reads {last ?? "nothing"} instead of {half}");
        return wrong.Count == 0
            ? new(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new("value_readback", $"every part of {value} reads back")]) { Committed = CommitState.Unproven }
            : new(Delivery.DeliveredVerified, ActionEffect.Partial, Route, [new("value_readback", string.Join("; ", wrong))], Hint: "The field took only a part of the value; it may not allow this date or time.") { Committed = CommitState.Unproven };

        async Task<bool> UntilAsync(Func<Task<bool>> done)
        {
            var tries = 0;
            for (var until = DateTimeOffset.UtcNow + Readback.Window; ; await Task.Delay(Readback.Pause(tries++), ct).ConfigureAwait(false))
            {
                if (await done().ConfigureAwait(false)) return true;
                if (DateTimeOffset.UtcNow >= until || deadline.Expired) return false;
            }
        }
    }

    private static string Name(DatePart part) => part switch { DatePart.Hour24 or DatePart.Hour12 => "hour", DatePart.Meridiem => "half of the day", _ => part.ToString().ToLowerInvariant() };

    private static bool SameNumber(string? read, int number) => double.TryParse(read, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n == number;

    private static (double Least, double Most)? Bounds(string? range) =>
        range?.Split("..") is [var a, var b] && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var least)
            && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var most) ? (least, most) : null;
}
