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
    /// <summary>Properties read for every element (name = UIA_{name}PropertyId).</summary>
    public static readonly (string Name, UIA_PROPERTY_ID Id)[] Read =
    [
        ("ControlType", UIA_PROPERTY_ID.UIA_ControlTypePropertyId),
        ("LocalizedControlType", UIA_PROPERTY_ID.UIA_LocalizedControlTypePropertyId),
        ("Name", UIA_PROPERTY_ID.UIA_NamePropertyId),
        ("AutomationId", UIA_PROPERTY_ID.UIA_AutomationIdPropertyId),
        ("ClassName", UIA_PROPERTY_ID.UIA_ClassNamePropertyId),
        ("FrameworkId", UIA_PROPERTY_ID.UIA_FrameworkIdPropertyId),
        ("ProcessId", UIA_PROPERTY_ID.UIA_ProcessIdPropertyId),
        ("NativeWindowHandle", UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId),
        ("IsEnabled", UIA_PROPERTY_ID.UIA_IsEnabledPropertyId),
        ("HasKeyboardFocus", UIA_PROPERTY_ID.UIA_HasKeyboardFocusPropertyId),
        ("IsKeyboardFocusable", UIA_PROPERTY_ID.UIA_IsKeyboardFocusablePropertyId),
        ("IsPassword", UIA_PROPERTY_ID.UIA_IsPasswordPropertyId),
        ("IsOffscreen", UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId),
        ("IsDialog", UIA_PROPERTY_ID.UIA_IsDialogPropertyId),
        ("HeadingLevel", UIA_PROPERTY_ID.UIA_HeadingLevelPropertyId),
        ("IsRequiredForForm", UIA_PROPERTY_ID.UIA_IsRequiredForFormPropertyId),
        ("IsDataValidForForm", UIA_PROPERTY_ID.UIA_IsDataValidForFormPropertyId),
        ("HelpText", UIA_PROPERTY_ID.UIA_HelpTextPropertyId),
        ("FullDescription", UIA_PROPERTY_ID.UIA_FullDescriptionPropertyId),
        ("ToggleToggleState", UIA_PROPERTY_ID.UIA_ToggleToggleStatePropertyId),
        ("ExpandCollapseExpandCollapseState", UIA_PROPERTY_ID.UIA_ExpandCollapseExpandCollapseStatePropertyId),
        ("SelectionItemIsSelected", UIA_PROPERTY_ID.UIA_SelectionItemIsSelectedPropertyId),
        ("SelectionCanSelectMultiple", UIA_PROPERTY_ID.UIA_SelectionCanSelectMultiplePropertyId),
        ("ValueIsReadOnly", UIA_PROPERTY_ID.UIA_ValueIsReadOnlyPropertyId),
        ("RangeValueValue", UIA_PROPERTY_ID.UIA_RangeValueValuePropertyId),
        ("RangeValueSmallChange", UIA_PROPERTY_ID.UIA_RangeValueSmallChangePropertyId),
        ("ScrollVerticalScrollPercent", UIA_PROPERTY_ID.UIA_ScrollVerticalScrollPercentPropertyId),
        ("ScrollHorizontalScrollPercent", UIA_PROPERTY_ID.UIA_ScrollHorizontalScrollPercentPropertyId),
        ("WindowIsModal", UIA_PROPERTY_ID.UIA_WindowIsModalPropertyId),
        ("GridRowCount", UIA_PROPERTY_ID.UIA_GridRowCountPropertyId),
        ("LegacyIAccessibleState", UIA_PROPERTY_ID.UIA_LegacyIAccessibleStatePropertyId),
    ];

    /// <summary>Pattern availability flags read for every element (UIA_Is{pattern}PatternAvailablePropertyId).</summary>
    public static readonly (string Pattern, UIA_PROPERTY_ID Id)[] Patterns =
    [
        ("Invoke", UIA_PROPERTY_ID.UIA_IsInvokePatternAvailablePropertyId),
        ("Toggle", UIA_PROPERTY_ID.UIA_IsTogglePatternAvailablePropertyId),
        ("ExpandCollapse", UIA_PROPERTY_ID.UIA_IsExpandCollapsePatternAvailablePropertyId),
        ("SelectionItem", UIA_PROPERTY_ID.UIA_IsSelectionItemPatternAvailablePropertyId),
        ("Selection", UIA_PROPERTY_ID.UIA_IsSelectionPatternAvailablePropertyId),
        ("Value", UIA_PROPERTY_ID.UIA_IsValuePatternAvailablePropertyId),
        ("RangeValue", UIA_PROPERTY_ID.UIA_IsRangeValuePatternAvailablePropertyId),
        ("Window", UIA_PROPERTY_ID.UIA_IsWindowPatternAvailablePropertyId),
        ("Grid", UIA_PROPERTY_ID.UIA_IsGridPatternAvailablePropertyId),
        ("GridItem", UIA_PROPERTY_ID.UIA_IsGridItemPatternAvailablePropertyId),
        ("Table", UIA_PROPERTY_ID.UIA_IsTablePatternAvailablePropertyId),
        ("TableItem", UIA_PROPERTY_ID.UIA_IsTableItemPatternAvailablePropertyId),
        ("Scroll", UIA_PROPERTY_ID.UIA_IsScrollPatternAvailablePropertyId),
        ("ScrollItem", UIA_PROPERTY_ID.UIA_IsScrollItemPatternAvailablePropertyId),
        ("LegacyIAccessible", UIA_PROPERTY_ID.UIA_IsLegacyIAccessiblePatternAvailablePropertyId),
        ("Text", UIA_PROPERTY_ID.UIA_IsTextPatternAvailablePropertyId),
        ("ItemContainer", UIA_PROPERTY_ID.UIA_IsItemContainerPatternAvailablePropertyId),
        ("VirtualizedItem", UIA_PROPERTY_ID.UIA_IsVirtualizedItemPatternAvailablePropertyId),
    ];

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

    /// <summary>One cache request with every property above, for the element only, with full references.</summary>
    public static IUIAutomationCacheRequest CreateCacheRequest(IUIAutomation automation)
    {
        var cache = automation.CreateCacheRequest();
        foreach (var (_, id) in Read) cache.AddProperty(id);
        foreach (var (_, id) in Patterns) cache.AddProperty(id);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId);
        cache.put_TreeScope(TreeScope.TreeScope_Element);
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
        "ToggleToggleState" => Name(value, "Off", "On", "Indeterminate"),
        "ExpandCollapseExpandCollapseState" => Name(value, "Collapsed", "Expanded", "PartiallyExpanded", "LeafNode"),
        "HeadingLevel" => UiaEnums.HeadingLevelName(value) is { } level ? Evidence<string>.Known(level) : Evidence<string>.Unknown($"HeadingLevel value {value} is not in the metadata"),
        _ => Evidence<string>.Known(value.ToString(CultureInfo.InvariantCulture)),
    };

    private static Evidence<string> Name(int value, params string[] names) =>
        value >= 0 && value < names.Length ? Evidence<string>.Known(names[value]) : Evidence<string>.Unknown($"enum value {value} out of range");

    /// <summary>The control type name as the rules use it (<c>UIA_ButtonControlTypeId</c> -> <c>Button</c>).</summary>
    public static string ControlTypeName(int id)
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
    private readonly Dictionary<string, Evidence<string>> _props;

    internal UiaNodeFacts(Dictionary<string, Evidence<string>> props, Evidence<HashSet<string>> patterns, Evidence<string> runtimeId, Evidence<Rect> bounds, Role? parentRole)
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
    public bool IsPassword => Prop("IsPassword") is { IsKnown: true, Value: "true" };
    public IReadOnlyDictionary<string, Evidence<string>> Properties => _props;

    public Evidence<string> Prop(string name) => _props.TryGetValue(name, out var e) ? e : Evidence<string>.Unknown("not read by this backend");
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
        _ => Evidence<bool>.Absent("not a UIA condition"),
    };

    /// <summary>Reads every cached value of an element built with <see cref="UiaProperties.CreateCacheRequest"/>. Runs in-process.</summary>
    public static UiaNodeFacts FromCache(IUIAutomationElement el, Role? parentRole)
    {
        Evidence<HashSet<string>> patterns;
        var set = new HashSet<string>(StringComparer.Ordinal);
        string? failed = null;
        foreach (var (pattern, id) in UiaProperties.Patterns)
        {
            var e = Cached(el, id, v => UiaProperties.Render(pattern, ref v));
            if (e.IsKnown && e.Value == "true") set.Add(pattern);
            else if (e.IsUnknown) failed ??= $"Is{pattern}PatternAvailable: {e.Reason}";
        }
        patterns = failed is null ? Evidence<HashSet<string>>.Known(set) : Evidence<HashSet<string>>.Unknown(failed);

        var props = new Dictionary<string, Evidence<string>>(StringComparer.Ordinal);
        foreach (var (name, id) in UiaProperties.Read)
        {
            if (UiaProperties.OwnerPattern(name) is { } owner && !(patterns.IsKnown && set.Contains(owner)))
            {
                props[name] = patterns.IsKnown ? Evidence<string>.Absent($"no {owner} pattern") : Evidence<string>.Unknown(patterns.Reason);
                continue;
            }
            props[name] = Cached(el, id, v => UiaProperties.Render(name, ref v), ignoreDefault: UiaProperties.NoDefault.Contains(name));
        }

        var runtimeId = Cached(el, UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId, RuntimeIdString);
        Evidence<Rect> bounds;
        try
        {
            var r = el.get_CachedBoundingRectangle();
            bounds = r.right <= r.left || r.bottom <= r.top
                ? Evidence<Rect>.Absent("empty bounds")
                : Evidence<Rect>.Known(new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top));
        }
        catch (Exception e) { bounds = UiaCall.Classify<Rect>(e.HResult); }
        return new UiaNodeFacts(props, patterns, runtimeId, bounds, parentRole);
    }

    private static Evidence<string> Cached(IUIAutomationElement el, UIA_PROPERTY_ID id, Func<ComVariant, Evidence<string>> render, bool ignoreDefault = false)
    {
        ComVariant v = default;
        try
        {
            v = ignoreDefault ? el.GetCachedPropertyValueEx(id, true) : el.GetCachedPropertyValue(id);
            return render(v);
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
