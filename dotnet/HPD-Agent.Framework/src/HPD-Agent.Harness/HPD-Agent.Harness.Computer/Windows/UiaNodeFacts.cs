using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// The UIA properties the backend reads for every element, in one cache request, and how
/// their values are rendered for the rules: booleans as <c>true</c>/<c>false</c>, enum values
/// by their metadata name without prefix (<c>On</c>, <c>Expanded</c>, <c>HeadingLevel2</c>).
/// The unit tests check that every property and pattern the generated UIA rules name is here.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static class UiaProperties
{
    /// <summary>Properties the backend itself needs beyond what the generated tables name.</summary>
    private static readonly string[] BackendProperties =
    [
        "ControlType", "FrameworkId", "NativeWindowHandle",
        "RangeValueSmallChange", "ScrollVerticalScrollPercent", "ScrollHorizontalScrollPercent", "LegacyIAccessibleState",
    ];

    /// <summary>Patterns the backend itself needs beyond what the generated tables name.</summary>
    private static readonly string[] BackendPatterns = ["Table", "Text", "ItemContainer", "VirtualizedItem"];

    /// <summary>
    /// Never cached: BoundingRectangle is read through its typed getter, and ValueValue is read live and
    /// only for a non-secure element (a cache request reads every element, password fields included).
    /// </summary>
    internal static readonly HashSet<string> NotCached = new(StringComparer.Ordinal) { "BoundingRectangle", "ValueValue" };

    /// <summary>
    /// Properties read for every element: those the generated rules and property sources name
    /// (<see cref="NativeReferences.UiaProperties"/>) plus the backend's own. A new rule is read without a code change.
    /// </summary>
    public static readonly (string Name, UIA_PROPERTY_ID Id)[] Read = Resolve(
        NativeReferences.UiaProperties.Concat(BackendProperties).Where(n => !NotCached.Contains(n)), n => $"UIA_{n}PropertyId", out UnresolvedProperties);

    /// <summary>Pattern availability flags read for every element (UIA_Is{pattern}PatternAvailablePropertyId).</summary>
    public static readonly (string Name, UIA_PROPERTY_ID Id)[] Patterns = Resolve(
        NativeReferences.UiaPatterns.Concat(BackendPatterns), n => $"UIA_Is{n}PatternAvailablePropertyId", out UnresolvedPatterns);

    /// <summary>Names the generated tables use that the Win32 metadata has no id for. Must be empty (unit test).</summary>
    internal static readonly string[] UnresolvedProperties, UnresolvedPatterns;

    private static (string, UIA_PROPERTY_ID)[] Resolve(IEnumerable<string> names, Func<string, string> member, out string[] unresolved)
    {
        var found = new List<(string, UIA_PROPERTY_ID)>();
        var missing = new List<string>();
        foreach (var name in names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (Enum.TryParse<UIA_PROPERTY_ID>(member(name), out var id)) found.Add((name, id));
            else missing.Add(name);
        unresolved = [.. missing];
        return [.. found];
    }

    // Pattern properties, longest prefix first (SelectionItem before Selection).
    private static readonly string[] PatternPrefixes =
        ["SelectionItem", "Selection", "ToggleToggle", "ExpandCollapse", "RangeValue", "Value", "Scroll", "Window", "Grid", "LegacyIAccessible"];

    /// <summary>
    /// The pattern a property belongs to (<c>ToggleToggleState</c> -> <c>Toggle</c>), or null for a core property.
    /// UIA answers a pattern property with a default even when the element lacks the pattern
    /// (ToggleState Indeterminate, ExpandCollapseState LeafNode); that default is not evidence.
    /// </summary>
    internal static string? OwnerPattern(string property) =>
        PatternPrefixes.FirstOrDefault(p => property.StartsWith(p, StringComparison.Ordinal)) is { } prefix
            ? prefix == "ToggleToggle" ? "Toggle" : prefix
            : null;

    /// <summary>
    /// Optional core properties: read with ignoreDefaultValue, so a provider that does not set
    /// them answers "not supported" (Absent) instead of a UIA default such as IsDataValidForForm=false.
    /// </summary>
    internal static readonly HashSet<string> NoDefault = new(StringComparer.Ordinal)
        { "IsDataValidForForm", "IsRequiredForForm", "HeadingLevel", "IsDialog", "FullDescription", "HelpText" };

    /// <summary>One cache request with every property above, with full references.</summary>
    public static IUIAutomationCacheRequest CreateCacheRequest(IUIAutomation automation, TreeScope scope = TreeScope.TreeScope_Element)
    {
        var cache = automation.CreateCacheRequest();
        foreach (var (_, id) in Read) cache.AddProperty(id);
        foreach (var (_, id) in Patterns) cache.AddProperty(id);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId);
        cache.put_TreeScope(scope);
        cache.put_AutomationElementMode(AutomationElementMode.AutomationElementMode_Full);
        return cache;
    }

    /// <summary>Renders one property value. Unsupported (the reserved not-supported object) or empty is Absent.</summary>
    public static Evidence<string> Render(string name, ref ComVariant v) => v.VarType switch
    {
        VarEnum.VT_EMPTY or VarEnum.VT_UNKNOWN => Evidence<string>.Absent("not supported"),
        VarEnum.VT_BOOL => Evidence<string>.Known(v.As<bool>() ? "true" : "false"),
        VarEnum.VT_BSTR => Evidence<string>.Known(v.As<string>() ?? ""),
        VarEnum.VT_R8 => Evidence<string>.Known(v.As<double>().ToString("R", CultureInfo.InvariantCulture)),
        VarEnum.VT_I4 => RenderInt(name, v.As<int>()),
        var t => Evidence<string>.Unknown($"unhandled VARIANT type {t}"),
    };

    internal static Evidence<string> RenderInt(string name, int value) => name switch
    {
        _ when UiaEnums.IsEnumProperty(name) => UiaEnums.ValueName(name, value) is { } member
            ? Evidence<string>.Known(member) : Evidence<string>.Unknown($"{name} value {value} is not in the metadata"),
        "HeadingLevel" => UiaEnums.HeadingLevelName(value) is { } level ? Evidence<string>.Known(level) : Evidence<string>.Unknown($"HeadingLevel value {value} is not in the metadata"),
        _ => Evidence<string>.Known(value.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>The control type name as the rules use it (<c>UIA_ButtonControlTypeId</c> -> <c>Button</c>).</summary>
    public static string ControlTypeName(int id) => ControlTypes.GetOrAdd(id, NameOf);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> ControlTypes = new();

    private static string NameOf(int id)
    {
        var name = ((UIA_CONTROLTYPE_ID)id).ToString();
        return name.StartsWith("UIA_", StringComparison.Ordinal) && name.EndsWith("ControlTypeId", StringComparison.Ordinal)
            ? name["UIA_".Length..^"ControlTypeId".Length]
            : "ControlType" + id.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The native facts of one UIA element, read once from its cache and answered from that read.
/// A property that could not be read answers Unknown, so the resolvers fall back instead of guessing.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal sealed class UiaNodeFacts : INativeFacts
{
    /// <summary>Where each property read stands in <see cref="_props"/>, and what it says on an element without its pattern.</summary>
    private static readonly (string? Owner, Evidence<string> Without, bool NoDefault)[] About = [.. UiaProperties.Read.Select(p =>
        (UiaProperties.OwnerPattern(p.Name), Evidence<string>.Absent($"no {UiaProperties.OwnerPattern(p.Name)} pattern"), UiaProperties.NoDefault.Contains(p.Name)))];
    private static readonly Dictionary<string, int> At = UiaProperties.Read.Select((p, i) => (p.Name, i)).ToDictionary(p => p.Name, p => p.i, StringComparer.Ordinal);

    /// <summary>The pattern sets met so far: elements of a kind have the same.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, Evidence<HashSet<string>>> PatternSets = new();

    private readonly Evidence<string>[] _props;

    internal UiaNodeFacts(Dictionary<string, Evidence<string>> props, Evidence<HashSet<string>> patterns, Evidence<string> runtimeId, Evidence<Rect> bounds, Role? parentRole)
        : this([.. UiaProperties.Read.Select(p => props.TryGetValue(p.Name, out var e) ? e : NotRead)], patterns, runtimeId, bounds, parentRole) { }

    private UiaNodeFacts(Evidence<string>[] props, Evidence<HashSet<string>> patterns, Evidence<string> runtimeId, Evidence<Rect> bounds, Role? parentRole)
    {
        _props = props;
        Patterns = patterns;
        RuntimeId = runtimeId;
        Bounds = bounds;
        ParentRole = parentRole;
        NativeRole = Prop("ControlType") is { IsKnown: true } ct && int.TryParse(ct.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            ? UiaProperties.ControlTypeName(id)
            : null;
    }

    public string? NativeRole { get; }
    public string? NativeSubrole => null;
    public Role? ParentRole { get; }
    public Evidence<HashSet<string>> Patterns { get; }
    public Evidence<string> RuntimeId { get; }
    public Evidence<Rect> Bounds { get; }

    public Evidence<string> Name => Prop("Name");
    public Evidence<string> Description => Prop("FullDescription") is { IsKnown: true, Value.Length: > 0 } d ? d : Prop("HelpText");
    public Evidence<string> AutomationId => Prop("AutomationId");
    /// <summary>Every property read, by name in ordinal order.</summary>
    public IEnumerable<(string Name, Evidence<string> Value)> Properties => UiaProperties.Read.Select((p, i) => (p.Name, _props[i]));

    private static Evidence<string> NotRead => Evidence<string>.Unknown("not read by this backend");
    public Evidence<string> Prop(string name) => At.TryGetValue(name, out var i) ? _props[i] : NotRead;
    public bool Has(string pattern) => Patterns.IsKnown && Patterns.Value!.Contains(pattern);
    public bool Is(string property, string value) => Prop(property) is { IsKnown: true } e && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase);
    public Evidence<double> Number(string property) => Prop(property) is { IsKnown: true } e
        ? double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Evidence<double>.Known(d) : Evidence<double>.Unknown("not a number")
        : Evidence<double>.Unknown(Prop(property).Reason);

    public Evidence<bool> Test(NativeCondition c) => c.Kind switch
    {
        ConditionKind.Pattern => Patterns.Map(p => p.Contains(c.Name)),
        ConditionKind.PropertyTrue => Prop(c.Name).Map(v => v == "true"),
        ConditionKind.PropertyEquals => Prop(c.Name).Map(v => string.Equals(v, c.Value, StringComparison.OrdinalIgnoreCase)),
        ConditionKind.PropertyIn => Prop(c.Name).Map(v => c.Value!.Split('|').Contains(v, StringComparer.Ordinal)),
        ConditionKind.PropertyHasBit => Prop(c.Name).Map(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && long.TryParse(c.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bit) && (n & bit) != 0),
        _ => Evidence<bool>.Absent("not a UIA condition"),
    };

    /// <summary>Reads every cached value of an element built with <see cref="UiaProperties.CreateCacheRequest"/>. Runs in-process.</summary>
    public static UiaNodeFacts FromCache(IUIAutomationElement el, Role? parentRole)
    {
        ulong has = 0;
        string? failed = null;
        for (var i = 0; i < UiaProperties.Patterns.Length; i++)
        {
            var (pattern, id) = UiaProperties.Patterns[i];
            var e = Cached(el, id, pattern);
            if (e.IsKnown && e.Value == "true") has |= 1UL << i;
            else if (e.IsUnknown) failed ??= $"Is{pattern}PatternAvailable: {e.Reason}";
        }
        var known = PatternSets.GetOrAdd(has, static bits => Evidence<HashSet<string>>.Known(UiaProperties.Patterns.Where((_, i) => (bits >> i & 1) != 0).Select(p => p.Name).ToHashSet(StringComparer.Ordinal)));
        var set = known.Value!;
        var patterns = failed is null ? known : Evidence<HashSet<string>>.Unknown(failed);

        var props = new Evidence<string>[UiaProperties.Read.Length];
        for (var i = 0; i < props.Length; i++)
        {
            var (owner, without, noDefault) = About[i];
            if (owner is not null && !(patterns.IsKnown && set.Contains(owner))) props[i] = patterns.IsKnown ? without : Evidence<string>.Unknown(patterns.Reason);
            else props[i] = Cached(el, UiaProperties.Read[i].Id, UiaProperties.Read[i].Name, noDefault);
        }

        // A cell with no selection of its own to ask: it is selected when the cursor is on it, or when its table interface says so.
        if (set.Contains("GridItem") && !set.Contains("SelectionItem") && set.Contains("LegacyIAccessible") && props[At["FrameworkId"]].Value != "WinForm"
            && props[At["LegacyIAccessibleState"]] is { IsKnown: true } said && long.TryParse(said.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var state))
        {
            const long Selected = 0x2, Focused = 0x4; // STATE_SYSTEM_SELECTED, STATE_SYSTEM_FOCUSED (oleacc.h)
            if ((state & Selected) == 0 && ((state & Focused) != 0 || BridgedCell.Selected(el) is true))
                props[At["LegacyIAccessibleState"]] = Evidence<string>.Known((state | Selected).ToString(CultureInfo.InvariantCulture));
        }

        Evidence<Rect> bounds;
        try
        {
            var r = el.get_CachedBoundingRectangle();
            bounds = r.right <= r.left || r.bottom <= r.top
                ? Evidence<Rect>.Absent("empty bounds")
                : Evidence<Rect>.Known(new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top));
        }
        catch (Exception e) { bounds = UiaCall.Classify<Rect>(e.HResult); }
        return new UiaNodeFacts(props, patterns, CachedRuntimeId(el), bounds, parentRole);
    }

    public static Evidence<string> CachedRuntimeId(IUIAutomationElement el) => Cached(el, UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId, null);

    /// <summary>The value, of an element read by a request that asks for it.</summary>
    public static Evidence<string> CachedValue(IUIAutomationElement el) => Cached(el, UIA_PROPERTY_ID.UIA_ValueValuePropertyId, "ValueValue");

    private static Evidence<string> Cached(IUIAutomationElement el, UIA_PROPERTY_ID id, string? name, bool ignoreDefault = false)
    {
        ComVariant v = default;
        try
        {
            v = ignoreDefault ? el.GetCachedPropertyValueEx(id, true) : el.GetCachedPropertyValue(id);
            return name is null ? RuntimeIdString(v) : UiaProperties.Render(name, ref v);
        }
        catch (Exception e)
        {
            return UiaCall.Classify<string>(e.HResult);
        }
        finally
        {
            v.Dispose();
        }
    }

    /// <summary>The runtime id (a SAFEARRAY of VT_I4) as dotted text, e.g. <c>42.394566.4.1</c>.</summary>
    private static unsafe Evidence<string> RuntimeIdString(ComVariant v)
    {
        if (v.VarType != (VarEnum.VT_ARRAY | VarEnum.VT_I4)) return Evidence<string>.Absent("no runtime id");
        var psa = (SAFEARRAY*)v.GetRawDataRef<nint>();
        if (psa is null) return Evidence<string>.Absent("no runtime id");
        if (PInvoke.SafeArrayGetLBound(psa, 1, out var lo).Failed || PInvoke.SafeArrayGetUBound(psa, 1, out var hi).Failed)
            return Evidence<string>.Unknown("runtime id unreadable");
        if (PInvoke.SafeArrayAccessData(psa, out var data).Failed) return Evidence<string>.Unknown("runtime id unreadable");
        try
        {
            var parts = new string[hi - lo + 1];
            for (var i = 0; i < parts.Length; i++) parts[i] = ((int*)data)[i].ToString(CultureInfo.InvariantCulture);
            return Evidence<string>.Known(string.Join('.', parts));
        }
        finally
        {
            PInvoke.SafeArrayUnaccessData(psa);
        }
    }
}
