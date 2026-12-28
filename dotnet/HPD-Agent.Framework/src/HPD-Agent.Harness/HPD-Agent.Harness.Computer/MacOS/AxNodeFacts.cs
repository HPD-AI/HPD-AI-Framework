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

    /// <summary>
    /// Attributes a state rule tests to be settable and compares as well. Such a rule fails on an element without the
    /// attribute whatever its settability, so that is not asked.
    /// </summary>
    private static readonly HashSet<string> SettableAndCompared = NativeStateRules.For(AccessibilityPlatform.Ax)
        .SelectMany(r => r.All.Where(c => c.Kind == ConditionKind.AttributeSettable && r.All.Any(o => o.Kind == ConditionKind.AttributeEquals && o.Name == c.Name)))
        .Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

    // What one request asks for. AXValue is never in it: it may be a secret.
    private static readonly AxCall.Names Frame = new("AXPosition", "AXSize");
    private static readonly AxCall.Names WindowNames = new([.. Frame.All, "AXRole", "AXSubrole", "AXTitle", "AXDescription"]);
    private static readonly AxCall.Names Names = new([.. Frame.All, .. Attributes.Where(a => a != "AXValue")]);
    internal static readonly AxCall.Names NamesAndChildren = new([.. Names.All, "AXChildren"]);

    private readonly Dictionary<string, Evidence<string>> _attrs;
    private readonly Dictionary<string, Evidence<bool>> _settable = new(StringComparer.Ordinal);

    private AxNodeFacts(CFRef element, Dictionary<string, Evidence<string>> attrs, Evidence<string[]> actions, Evidence<Rect> bounds, Role? parentRole)
    {
        Element = element;
        Token = AxElements.Remember(element.Ptr);
        _attrs = attrs;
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
        ConditionKind.AttributeSettable => Settable(c.Name),
        _ => Evidence<bool>.Absent("not an AX condition"),
    };

    /// <summary>
    /// Asked the first time a rule tests it. The state rules are resolved once while the element is read, so what they test is
    /// held from then on; an action's precondition is asked just before the action (<see cref="AxCall.Run{T}"/>).
    /// </summary>
    private Evidence<bool> Settable(string name)
    {
        if (_settable.TryGetValue(name, out var known)) return known;
        if (Element.IsClosed) return Evidence<bool>.Unknown("settability not read");
        return _settable[name] = SettableAndCompared.Contains(name) && Attr(name).IsAbsent ? Evidence<bool>.Absent("no such attribute") : AxCall.Settable(Element.Ptr, name);
    }

    /// <summary>Reads an element. Synchronous AX IPC: run it through <see cref="AxCall.Run{T}"/>.</summary>
    public static AxNodeFacts Read(CFRef element, Role? parentRole) => Read(element, parentRole, Names).Facts;

    /// <summary>The element and its children, retained; one that has no such attribute has none.</summary>
    public static (AxNodeFacts Facts, Evidence<List<CFRef>> Children) ReadWithChildren(CFRef element, Role? parentRole) => Read(element, parentRole, NamesAndChildren);

    /// <summary>What a list of windows says of one: its name, id and frame. Its actions, states and value are not read.</summary>
    public static AxNodeFacts ReadWindow(CFRef window)
    {
        var (attrs, bounds, _) = Ask(window.Ptr, WindowNames);
        return new AxNodeFacts(window, attrs, Evidence<string[]>.Unknown("not read"), bounds, null);
    }

    /// <summary>An element's frame alone.</summary>
    public static Evidence<Rect> BoundsOf(CFRef element) => Ask(element.Ptr, Frame).Bounds;

    internal static (Dictionary<string, Evidence<string>> Attributes, Evidence<Rect> Bounds, Evidence<List<CFRef>> Children) Ask(nint element, AxCall.Names names)
    {
        var attrs = new Dictionary<string, Evidence<string>>(names.All.Length, StringComparer.Ordinal);
        Evidence<CGPoint> pos = default;
        Evidence<CGSize> size = default;
        Evidence<List<CFRef>> children = default;
        AxCall.Batch(element, names, (name, v) =>
        {
            if (name == "AXPosition") pos = v.Then(AxCall.PointOf);
            else if (name == "AXSize") size = v.Then(AxCall.SizeOf);
            else if (name == "AXChildren") children = v.IsAbsent ? Evidence<List<CFRef>>.Known([]) : v.Then(AxCall.ItemsOf);
            else attrs[name] = v.Then(AxCall.Render);
        });
        var bounds = pos.IsKnown && size.IsKnown
            ? size.Value.Width > 0 && size.Value.Height > 0
                ? Evidence<Rect>.Known(new Rect(pos.Value.X, pos.Value.Y, size.Value.Width, size.Value.Height))
                : Evidence<Rect>.Absent("empty bounds")
            : pos.IsAbsent || size.IsAbsent ? Evidence<Rect>.Absent("no position or size") : Evidence<Rect>.Unknown("bounds unreadable");
        return (attrs, bounds, children);
    }

    private static unsafe (AxNodeFacts Facts, Evidence<List<CFRef>> Children) Read(CFRef element, Role? parentRole, AxCall.Names what)
    {
        var el = element.Ptr;
        // Phase 1: everything but AXValue.
        var (attrs, bounds, children) = Ask(el, what);
        nint names;
        var ae = AX.AXUIElementCopyActionNames(el, &names);
        Evidence<string[]> actions;
        if (ae == AXError.Success) { actions = Evidence<string[]>.Known([.. CF.ToStringList(names)]); CF.CFRelease(names); }
        else actions = AxCall.Classify<string[]>(ae);
        var facts = new AxNodeFacts(element, attrs, actions, bounds, parentRole);
        if (ListedChecks.Any(a => attrs.TryGetValue(a, out var v) && v.IsKnown)) facts._listed = AxCall.AttributeNames(el);
        // Phase 2: secure through the generated rules (fail-safe: unknown counts as secure); only then the value.
        facts.Secure = StateResolver.Resolve(AccessibilityPlatform.Ax, RoleResolver.Resolve(AccessibilityPlatform.Ax, facts).Role, facts).MayBeSecure;
        attrs["AXValue"] = facts.Secure ? Evidence<string>.Absent("secure: never read") : AxCall.CopyText(el, "AXValue");
        return (facts, children);
    }

    /// <summary>The element's children, retained.</summary>
    public static Evidence<List<CFRef>> Children(nint element) => AxCall.Items(element, "AXChildren", missingIsEmpty: true);
}
