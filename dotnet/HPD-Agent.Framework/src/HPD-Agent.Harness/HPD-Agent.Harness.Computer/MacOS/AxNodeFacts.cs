using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// The native facts of one AX element, read once and answered from that read. The attributes read
/// are those the generated AX rules test, plus the backend's own; a new rule is read without a code change.
/// The value of a secure text field is never read.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class AxNodeFacts : INativeFacts
{
    private static readonly string[] BackendAttributes =
        ["AXRole", "AXSubrole", "AXTitle", "AXDescription", "AXHelp", "AXIdentifier", "AXRoleDescription", "AXMinValue", "AXMaxValue", "AXFocused"];

    /// <summary>Every condition the generated AX tables test: role and state rules, and route-step preconditions.</summary>
    private static IEnumerable<NativeCondition> RuleConditions() =>
        NativeRoleRules.For(AccessibilityPlatform.Ax).SelectMany(r => r.When.Concat(r.Unless))
            .Concat(NativeStateRules.For(AccessibilityPlatform.Ax).SelectMany(r => r.All.Concat(r.Any)))
            .Concat(NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax).SelectMany(r => r.Steps).SelectMany(s => s.When ?? []));

    /// <summary>Attributes read for every element: those the generated AX tables compare, plus the backend's own.</summary>
    internal static readonly string[] Attributes = RuleConditions()
        .Where(c => c.Kind == ConditionKind.AttributeEquals).Select(c => c.Name)
        .Concat(BackendAttributes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Attributes whose settability the generated tables test (rules and route preconditions).</summary>
    internal static readonly string[] SettableChecks = RuleConditions()
        .Where(c => c.Kind == ConditionKind.AttributeSettable).Select(c => c.Name)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Attributes whose presence in the element's own list the generated tables test.</summary>
    private static readonly HashSet<string> ListedChecks = RuleConditions()
        .Where(c => c.Kind == ConditionKind.AttributeListed).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

    private readonly Dictionary<string, Evidence<string>> _attrs;
    private readonly Dictionary<string, Evidence<bool>> _settable;

    private AxNodeFacts(CFRef element, Dictionary<string, Evidence<string>> attrs, Dictionary<string, Evidence<bool>> settable, Evidence<string[]> actions, Evidence<Rect> bounds, Role? parentRole)
    {
        Element = element;
        Token = AxElements.Remember(element.Ptr);
        _attrs = attrs;
        _settable = settable;
        Actions = actions;
        Bounds = bounds;
        ParentRole = parentRole;
        NativeRole = Attr("AXRole") is { IsKnown: true } r ? r.Value : null;
        NativeSubrole = Attr("AXSubrole") is { IsKnown: true } s ? s.Value : null;
    }

    public CFRef Element { get; }
    /// <summary>The element's own attribute names: read only when it answers one whose listing is tested.</summary>
    private Evidence<HashSet<string>> _listed = Evidence<HashSet<string>>.Absent("not read");
    /// <summary>The element's id (<see cref="AxElements"/>), taken while the reference is alive.</summary>
    public string Token { get; }
    public string? NativeRole { get; }
    public string? NativeSubrole { get; }
    public Role? ParentRole { get; }
    public Evidence<string[]> Actions { get; }
    public Evidence<Rect> Bounds { get; }
    /// <summary>Secure, or not known not to be, through the generated <c>secure</c> rules; decided before AXValue is read.</summary>
    public bool Secure { get; private set; } = true;
    public IReadOnlyDictionary<string, Evidence<string>> Values => _attrs;

    public Evidence<string> Attr(string name) => _attrs.TryGetValue(name, out var e) ? e : Evidence<string>.Unknown("not read by this backend");
    public bool Is(string name, string value) => Attr(name) is { IsKnown: true } e && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase);
    public bool HasAction(string action) => Actions.IsKnown && Actions.Value!.Contains(action, StringComparer.Ordinal);

    /// <summary>The name through the generated sources (AXTitle, AXDescription, a label's AXValue), from the values read.</summary>
    public Evidence<string> Name => _name ??= PropertyResolver.Resolve(AccessibilityPlatform.Ax, Property.Name, this, Secure,
        source => source.Members.Count == 1 ? Attr(source.Members[0]) : Evidence<string>.Unknown("not a single attribute"));

    private Evidence<string>? _name;
    public Evidence<string> Description => Attr("AXHelp");
    public Evidence<string> Identifier => Attr("AXIdentifier");

    public Evidence<double> Number(string name) => Attr(name) is { IsKnown: true } e
        ? double.TryParse(e.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? Evidence<double>.Known(d) : Evidence<double>.Unknown("not a number")
        : Evidence<double>.Unknown(Attr(name).Reason);

    public Evidence<bool> Test(NativeCondition c) => c.Kind switch
    {
        ConditionKind.AttributeEquals => Attr(c.Name).Map(v => string.Equals(v, c.Value, StringComparison.OrdinalIgnoreCase)),
        ConditionKind.AttributeListed => Attr(c.Name).IsKnown ? _listed.Map(l => l.Contains(c.Name)) : Evidence<bool>.Known(false),
        ConditionKind.AttributeSettable => _settable.TryGetValue(c.Name, out var s) ? s : Evidence<bool>.Unknown("settability not read"),
        _ => Evidence<bool>.Absent("not an AX condition"),
    };

    /// <summary>Reads an element. Synchronous AX IPC: run it through <see cref="AxCall.Run{T}"/>.</summary>
    public static unsafe AxNodeFacts Read(CFRef element, Role? parentRole)
    {
        var el = element.Ptr;
        // Phase 1: everything but AXValue, which may be a secret.
        var attrs = new Dictionary<string, Evidence<string>>(StringComparer.Ordinal);
        foreach (var a in Attributes)
            if (a != "AXValue") attrs[a] = AxCall.CopyText(el, a);

        var settable = new Dictionary<string, Evidence<bool>>(StringComparer.Ordinal);
        foreach (var a in SettableChecks) settable[a] = AxCall.Settable(el, a);

        nint names;
        var ae = AX.AXUIElementCopyActionNames(el, &names);
        Evidence<string[]> actions;
        if (ae == AXError.Success) { actions = Evidence<string[]>.Known([.. CF.ToStringList(names)]); CF.CFRelease(names); }
        else actions = AxCall.Classify<string[]>(ae);

        var pos = AxCall.Point(el, "AXPosition");
        var size = AxCall.Size(el, "AXSize");
        var bounds = pos.IsKnown && size.IsKnown
            ? size.Value.Width > 0 && size.Value.Height > 0
                ? Evidence<Rect>.Known(new Rect(pos.Value.X, pos.Value.Y, size.Value.Width, size.Value.Height))
                : Evidence<Rect>.Absent("empty bounds")
            : pos.IsAbsent || size.IsAbsent ? Evidence<Rect>.Absent("no position or size") : Evidence<Rect>.Unknown("bounds unreadable");
        var facts = new AxNodeFacts(element, attrs, settable, actions, bounds, parentRole);
        if (ListedChecks.Any(a => attrs.TryGetValue(a, out var v) && v.IsKnown)) facts._listed = AxCall.AttributeNames(el);
        // Phase 2: secure through the generated rules (fail-safe: unknown counts as secure); only then the value.
        facts.Secure = StateResolver.Resolve(AccessibilityPlatform.Ax, RoleResolver.Resolve(AccessibilityPlatform.Ax, facts).Role, facts).MayBeSecure;
        attrs["AXValue"] = facts.Secure ? Evidence<string>.Absent("secure: never read") : AxCall.CopyText(el, "AXValue");
        return facts;
    }

    /// <summary>The element's children, retained.</summary>
    public static Evidence<List<CFRef>> Children(nint element)
    {
        var v = AxCall.Copy(element, "AXChildren");
        if (!v.IsKnown) return v.IsAbsent ? Evidence<List<CFRef>>.Known([]) : Evidence<List<CFRef>>.Unknown(v.Reason);
        using var arr = v.Value!;
        var list = new List<CFRef>();
        var n = CF.CFArrayGetCount(arr.Ptr);
        for (nint i = 0; i < n; i++) list.Add(CFRef.Retain(CF.CFArrayGetValueAtIndex(arr.Ptr, i)));
        return Evidence<List<CFRef>>.Known(list);
    }
}
