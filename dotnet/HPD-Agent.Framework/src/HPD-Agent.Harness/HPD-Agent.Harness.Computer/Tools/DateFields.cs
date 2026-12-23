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

    /// <summary>One number part of the field.</summary>
    public sealed record Slot(DatePart Part, ObservedNode Node, double Least);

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
        [.. (await a11y.FindAsync(field.Window, new ElementSearch(Root: field, Roles: new HashSet<Role> { Role.SpinButton }, Limit: 20,
            Properties: new HashSet<Property> { Property.Value, Property.Range }), deadline, ct).ConfigureAwait(false)).Matches.Where(n => n.Identity.Key != field.Key)];

    /// <summary>What each part is; null when one fits nothing or month and hour cannot be told apart.</summary>
    public static List<Slot>? Read(IReadOnlyList<(ObservedNode Node, string? Range)> parts)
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
        if (slots.Any(s => s.Part == DatePart.Hour12) != slots.Any(s => s.Part == DatePart.Meridiem)) return null;
        return slots;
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
    /// Sets the field. <paramref name="type"/> puts text into one part with the keyboard, <paramref name="up"/> sends it the up key.
    /// </summary>
    public static async Task<Outcome> SetAsync(IAccessibilityBackend a11y, IReadOnlyList<(Slot Slot, int Number)> plan, string value,
        Func<ElementIdentity, string, Task<Outcome>> type, Func<ElementIdentity, Task<Outcome>> up, Deadline deadline, CancellationToken ct)
    {
        async Task<string?> NowAsync(Slot s) => await a11y.ResolveAsync(s.Node.Identity, deadline, ct).ConfigureAwait(false) is { IsKnown: true } live
            && (await a11y.ReadPropertiesAsync(live.Value!, [Property.Value], deadline, ct).ConfigureAwait(false))[Property.Value] is { IsKnown: true } v ? v.Value : null;
        async Task<bool> HoldsAsync(Slot s, int n) => SameNumber(await NowAsync(s).ConfigureAwait(false), n);

        // 0 is also what an empty part reads as: a part that should be 0 is typed always.
        var open = new List<(Slot Slot, int Number)>();
        foreach (var p in plan)
            if (p.Number == 0 || !await HoldsAsync(p.Slot, p.Number).ConfigureAwait(false)) open.Add(p);
        if (open.Count == 0) return new(Delivery.NotDelivered, ActionEffect.Confirmed, Route, [new("value_readback", $"already {value}")]);

        var sent = false;
        foreach (var (slot, number) in open)
        {
            Outcome o;
            if (slot.Part == DatePart.Meridiem)
            {
                // Its letters are the language's; the key goes round its two values, from an empty part too.
                o = await up(slot.Node.Identity).ConfigureAwait(false);
                for (var i = 0; i < 2 && o.Delivery != Delivery.NotDelivered && !await UntilAsync(() => HoldsAsync(slot, number)).ConfigureAwait(false); i++)
                    o = await up(slot.Node.Identity).ConfigureAwait(false);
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
        return wrong.Count == 0
            ? new(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new("value_readback", $"every part of {value} reads back")]) { Committed = CommitState.Unproven }
            : new(Delivery.DeliveredVerified, ActionEffect.Partial, Route, [new("value_readback", string.Join("; ", wrong))], Hint: "The field took only a part of the value; it may not allow this date or time.") { Committed = CommitState.Unproven };

        async Task<bool> UntilAsync(Func<Task<bool>> done)
        {
            for (var until = DateTimeOffset.UtcNow + Readback.Window; ; await Task.Delay(Readback.Poll, ct).ConfigureAwait(false))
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
