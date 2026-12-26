using System.Globalization;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Scrolling one page in a direction. A scroll area moves by its bar's value, checked by where its content stands (a bar can
/// take a value and leave the content). Web regions have no bar: a part one page away is brought into view. The page actions a
/// scroll area lists are not used: apps answer them with an error, and some move the other way.
/// </summary>
internal sealed partial class AxBackend
{
    /// <summary>Parts looked at to find the one to reveal.</summary>
    private const int MostParts = 400;

    /// <summary>What a scroll moves: <see cref="Bar"/> of the area around the element, or the element's own <see cref="Parts"/>, seen when it stood at <see cref="Region"/>.</summary>
    private sealed record Scroller(CFRef Area, Rect View, CFRef? Bar, CFRef? Content, double Value, List<CFRef> Parts, Rect? Region = null);

    private static async Task<Outcome> ScrollAsync(AxElement el, AccessibleActionRequest request, string route, ActionRoute ladder, Deadline deadline, CancellationToken ct)
    {
        if (request.Value is not ("up" or "down" or "left" or "right")) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "Scroll up, down, left or right.");
        var found = await AxCall.Run(() => FindScroller(el, request.Value), deadline, ct).ConfigureAwait(false);
        if (found.IsAbsent) return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"This {el.Facts.NativeRole} does not scroll {request.Value}: {found.Reason}.");
        if (!found.IsKnown) return Outcome.Uncertain(route, found.Reason) with { Delivery = Delivery.NotDelivered };
        var s = found.Value!;
        var forward = request.Value is "down" or "right";
        var before = await AxCall.Run(() => Stands(s), deadline, ct).ConfigureAwait(false);
        Outcome AtTheEnd() => new(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new EvidenceItem("scroll_readback", $"already as far {request.Value} as it goes: {Extent(s)}")]);
        if (s.Bar is not null && (forward ? s.Value >= 1 : s.Value <= 0)) return AtTheEnd();
        // All of the content in view: the bar is there and has nothing to move.
        if (s.Bar is not null && s.Content is not null && await AxCall.Run(() => Bounds(s.Content) is { } all ? Evidence<bool>.Known(request.Value is "up" or "down" ? all.Height <= s.View.Height : all.Width <= s.View.Width) : Evidence<bool>.Unknown("no bounds"), deadline, ct).ConfigureAwait(false) is { IsKnown: true, Value: true }) return AtTheEnd();

        foreach (var step in ladder.Steps)
        {
            var rung = await AxCall.Run(() => Evidence<(string How, Func<AXError> Act)?>.Known(ScrollRung(s, step, request.Value)), deadline, ct).ConfigureAwait(false);
            if (!rung.IsKnown) return Outcome.Uncertain(route, rung.Reason) with { Delivery = Delivery.NotDelivered };
            if (rung.Value is not { } call)
            {
                // The end only when parts are seen in view and none beyond: with no readable place it is not known.
                if (s.Bar is null && step.Child is null) return before.IsKnown ? AtTheEnd() : Outcome.Uncertain(route, before.Reason) with { Delivery = Delivery.NotDelivered };
                continue;
            }
            var stepRoute = $"{route}:{call.How}";
            var result = await AxCall.Run(() => Evidence<AXError>.Known(call.Act()), deadline, ct).ConfigureAwait(false);
            if (!result.IsKnown) return Outcome.Uncertain(stepRoute, result.Reason);
            if (result.Value is AXError.ActionUnsupported or AXError.AttributeUnsupported or AXError.NotImplemented) continue; // nothing moved: the next rung may
            if (result.Value == AXError.CannotComplete) return Outcome.Uncertain(stepRoute, "the app did not answer in time (AXError.CannotComplete)");
            if (result.Value != AXError.Success)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: $"The call returned {result.Value}; read the element before retrying.");
            var was = Shown(el, before);
            return await Readback.VerifyAsync(request, stepRoute, was,
                async c => (await AxCall.Run(() => Stands(s), deadline, c).ConfigureAwait(false)) is { IsAbsent: false } now ? Evidence<ElementSnapshot>.Known(Shown(el, now)) : Evidence<ElementSnapshot>.Absent("gone"),
                async c => await AxCall.Run(() => WindowGone(el), deadline, c).ConfigureAwait(false), deadline, ct).ConfigureAwait(false);
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"This {el.Facts.NativeRole} does not let itself be scrolled.");
    }

    /// <summary>What the end was judged by.</summary>
    private static string Extent(Scroller s) => s.Bar is not null
        ? FormattableString.Invariant($"bar at {s.Value:0.###}, view {s.View.Width:0.#}x{s.View.Height:0.#}, content {(s.Content is not null && Bounds(s.Content) is { } all ? FormattableString.Invariant($"{all.Width:0.#}x{all.Height:0.#}") : "unread")}")
        : FormattableString.Invariant($"{s.Parts.Count} parts, view {s.View.Y:0.#}+{s.View.Height:0.#}, last part {(s.Parts.Count > 0 && Bounds(s.Parts[^1]) is { } last ? FormattableString.Invariant($"{last.Y:0.#}+{last.Height:0.#}") : "unread")}");

    private static ElementSnapshot Shown(AxElement el, Evidence<string> stands) =>
        new(new StateResolution(new HashSet<State>(), new HashSet<State>(), new HashSet<State>()), Evidence<string>.Unknown("not read"), Evidence<double>.Unknown("not read"), stands, el.Facts.Secure) { Bounds = el.Facts.Bounds };

    /// <summary>
    /// The scroll area of an element: itself, or one of the two containers around it (a table is inside its scroll area).
    /// Inside a web page the search ends: the page scrolling is not the region scrolling.
    /// </summary>
    private static Evidence<Scroller> FindScroller(AxElement el, string direction)
    {
        var attribute = direction is "up" or "down" ? "AXVerticalScrollBar" : "AXHorizontalScrollBar";
        var at = el.Facts.Element;
        var inPage = false;
        for (var up = 0; up < 3; up++)
        {
            if (AxCall.Copy(at.Ptr, attribute) is { IsKnown: true } bar && AxCall.CopyText(bar.Value!.Ptr, "AXValue") is { IsKnown: true } text
                && double.TryParse(text.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && Bounds(at) is { } view)
                return Evidence<Scroller>.Known(new(at, view, bar.Value, First(at, "AXContents"), value, []));
            var parent = AxCall.Copy(at.Ptr, "AXParent");
            if (!parent.IsKnown) break;
            at = parent.Value!;
            if (AxCall.CopyText(at.Ptr, "AXRole") is { IsKnown: true, Value: "AXWebArea" }) { inPage = true; break; }
        }
        if (!inPage && !InPage(el.Facts.Element)) return Evidence<Scroller>.Absent("no scroll bar that way (all of it may be in view)");
        if (!el.Facts.Bounds.IsKnown) return Evidence<Scroller>.Unknown(el.Facts.Bounds.Reason);
        // The page itself reaches beyond the window: its view is what the window shows of it.
        var own = el.WindowBounds.IsKnown ? Overlap(el.Facts.Bounds.Value, el.WindowBounds.Value) : el.Facts.Bounds.Value;
        if (own is not { } visible) return Evidence<Scroller>.Absent("it is out of view: scroll it into view first");
        var parts = Parts(el.Facts.Element, visible);
        return parts.Count == 0 ? Evidence<Scroller>.Absent("it holds nothing to scroll") : Evidence<Scroller>.Known(new(el.Facts.Element, visible, null, null, 0, parts, el.Facts.Bounds.Value));
    }

    private static bool InPage(CFRef element)
    {
        var at = element;
        for (var up = 0; up < 60; up++)
        {
            if (AxCall.CopyText(at.Ptr, "AXRole") is { IsKnown: true, Value: "AXWebArea" }) return true;
            if (AxCall.Copy(at.Ptr, "AXParent") is not { IsKnown: true } parent) return false;
            at = parent.Value!;
        }
        return false;
    }

    private static (string, Func<AXError>)? ScrollRung(Scroller s, ActionStep step, string direction)
    {
        var forward = direction is "down" or "right";
        switch (step.Mechanism)
        {
            case "set_attribute" when s.Bar is { } bar:
            {
                if (AxCall.Settable(bar.Ptr, step.Target) is not { IsKnown: true, Value: true }) return null;
                // A bar's value is 0 to 1 over what does not fit: a page of that needs the content's length.
                if (s.Content is null || Bounds(s.Content) is not { } all) return null;
                var (visible, total) = direction is "up" or "down" ? (s.View.Height, all.Height) : (s.View.Width, all.Width);
                if (total <= visible) return null;
                var page = visible * RevealPlan.PageShare / (total - visible);
                var to = Math.Clamp(s.Value + (forward ? page : -page), 0, 1);
                return ($"scrollbar.{step.Target}={to.ToString("0.###", CultureInfo.InvariantCulture)}", () =>
                {
                    using var n = CFRef.Own(CF.CreateNumber(to));
                    return AX.AXUIElementSetAttributeValue(bar.Ptr, CF.Str(step.Target), n.Ptr);
                });
            }
            case "action" when step.Child is not null:
            {
                // Named per direction ("down=AXIncrement").
                var action = step.Arguments.FirstOrDefault(a => a.StartsWith(direction + "=", StringComparison.Ordinal))?[(direction.Length + 1)..];
                return s.Bar is { } bar && action is not null ? ($"scrollbar.{action}", () => AX.AXUIElementPerformAction(bar.Ptr, CF.Str(action))) : null;
            }
            case "action" when s.Bar is null:
            {
                var places = Places(s.Parts);
                if (RevealPlan.Pick(s.View, direction, places) is not { } pick) return null;
                // Asked without looking it up: web engines take it on every element and list it on none.
                return ($"part {pick + 1}.{step.Target}", () => AX.AXUIElementPerformAction(s.Parts[pick].Ptr, CF.Str(step.Target)));
            }
            default: return null;
        }
    }

    /// <summary>Where the content stands in its area; the bar's value when the content's place cannot be read.</summary>
    private static Evidence<string> Stands(Scroller s)
    {
        if (s.Bar is null)
        {
            if (Bounds(s.Area) is not { } now) return Evidence<string>.Unknown("where the region is could not be read");
            return RevealPlan.Position(s.View, s.Region ?? now, now, Places(s.Parts)) is { } p ? Evidence<string>.Known(p) : Evidence<string>.Unknown("no part in view tells where it stands");
        }
        if (s.Content is not null && AxCall.Point(s.Content.Ptr, "AXPosition") is { IsKnown: true } at && AxCall.Point(s.Area.Ptr, "AXPosition") is { IsKnown: true } own)
            return Evidence<string>.Known(FormattableString.Invariant($"content at {at.Value.X - own.Value.X:0.#},{at.Value.Y - own.Value.Y:0.#}"));
        return AxCall.CopyText(s.Bar.Ptr, "AXValue").Map(v => "bar at " + v);
    }

    /// <summary>The smallest things of a region in document order, containers longer than the view opened.</summary>
    private static List<CFRef> Parts(CFRef region, Rect view)
    {
        var parts = new List<CFRef>();
        var stack = new Stack<(CFRef, int)>();
        Open(region, 0);
        while (stack.Count > 0 && parts.Count < MostParts)
        {
            var (e, depth) = stack.Pop();
            if (depth < 12 && Bounds(e) is { } b && (b.Height > view.Height || b.Width > view.Width) && Open(e, depth)) continue;
            parts.Add(e);
        }
        return parts;

        bool Open(CFRef e, int depth)
        {
            if (AxNodeFacts.Children(e.Ptr) is not { IsKnown: true, Value: { Count: > 0 } kids }) return false;
            for (var i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], depth + 1));
            return true;
        }
    }

    private static List<Rect> Places(List<CFRef> parts) => parts.ConvertAll(p => Bounds(p) ?? new Rect(0, 0, 0, 0));

    private static Rect? Bounds(CFRef e) =>
        AxCall.Point(e.Ptr, "AXPosition") is { IsKnown: true } p && AxCall.Size(e.Ptr, "AXSize") is { IsKnown: true } z ? new Rect(p.Value.X, p.Value.Y, z.Value.Width, z.Value.Height) : null;

    private static Rect? Overlap(Rect a, Rect b)
    {
        var (x, y) = (Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        var (w, h) = (Math.Min(a.X + a.Width, b.X + b.Width) - x, Math.Min(a.Y + a.Height, b.Y + b.Height) - y);
        return w > 1 && h > 1 ? new Rect(x, y, w, h) : null;
    }

    private static CFRef? First(CFRef e, string attribute)
    {
        if (AxCall.Copy(e.Ptr, attribute) is not { IsKnown: true } v) return null;
        using var list = v.Value!;
        return CF.CFGetTypeID(list.Ptr) == CF.CFArrayGetTypeID() && CF.CFArrayGetCount(list.Ptr) > 0 ? CFRef.Retain(CF.CFArrayGetValueAtIndex(list.Ptr, 0)) : null;
    }
}
