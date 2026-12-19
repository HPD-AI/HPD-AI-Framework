namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>The native accessibility API a rule table applies to.</summary>
public enum AccessibilityPlatform
{
    /// <summary>Windows UI Automation.</summary>
    Uia,

    /// <summary>Linux AT-SPI2.</summary>
    Atspi,

    /// <summary>macOS AXUIElement.</summary>
    Ax,
}

/// <summary>Kind of a <see cref="NativeCondition"/>.</summary>
public enum ConditionKind
{
    /// <summary>UIA: a control pattern is available (Name = pattern, e.g. <c>Toggle</c>).</summary>
    Pattern,

    /// <summary>UIA: a boolean property is true (Name = property, e.g. <c>IsDialog</c>).</summary>
    PropertyTrue,

    /// <summary>UIA: a property equals Value (Name = property).</summary>
    PropertyEquals,

    /// <summary>
    /// UIA: an enum-valued property is one of Value (<c>|</c>-separated enum names, e.g.
    /// <c>HeadingLevel1|...|HeadingLevel9</c>). Backends answer with the metadata enum name of the value.
    /// </summary>
    PropertyIn,

    /// <summary>AT-SPI: a state bit is set (Name = AtspiStateType name, e.g. <c>EDITABLE</c>).</summary>
    State,

    /// <summary>AT-SPI: the object implements an interface (Name = short name, e.g. <c>Selection</c>).</summary>
    Interface,

    /// <summary>AT-SPI: the <c>xml-roles</c> object attribute is one of Name (<c>|</c>-separated).</summary>
    XmlRole,

    /// <summary>AX: an attribute is settable (Name = attribute).</summary>
    AttributeSettable,

    /// <summary>AX: an attribute equals Value (Name = attribute).</summary>
    AttributeEquals,

    /// <summary>The parent's canonical role is Name. Evaluated by the resolver from <see cref="INativeFacts.ParentRole"/>.</summary>
    ParentRole,

    /// <summary>AX: the subrole is Name.</summary>
    Subrole,

    /// <summary>AT-SPI: the Action interface offers an action named Name (e.g. GTK 3's switch offers <c>toggle</c>).</summary>
    ActionName,
}

/// <summary>One native test. Backends answer it; the resolver applies <see cref="Negate"/>.</summary>
public readonly record struct NativeCondition(ConditionKind Kind, string Name, string? Value = null, bool Negate = false);

/// <summary>
/// What a backend knows about one native element, in the vocabulary of its API.
/// Backends implement this over their bindings; tests implement it over recorded dumps.
/// </summary>
public interface INativeFacts
{
    /// <summary>UIA control type name (<c>Button</c>), AT-SPI role name (<c>PUSH_BUTTON</c>... <c>BUTTON</c>) or AX role (<c>AXButton</c>).</summary>
    string? NativeRole { get; }

    /// <summary>AX subrole, if any. Null elsewhere.</summary>
    string? NativeSubrole { get; }

    /// <summary>The canonical role already resolved for the parent, or null when there is no parent or it is not resolved.</summary>
    Role? ParentRole { get; }

    /// <summary>Answers a native condition without applying <see cref="NativeCondition.Negate"/>.</summary>
    Evidence<bool> Test(NativeCondition condition);
}

internal sealed record RoleRule(string NativeRole, string[] Subroles, NativeCondition[] When, NativeCondition[] Unless, Role Role, string? Variant, bool Unproven);

internal sealed record StateRule(State State, NativeCondition[] All, NativeCondition[] Any, string[] NativeRoles, Role[] AppliesTo, string? Hook, bool Unproven);

internal sealed record ActionStep(string Mechanism, string Target, string? Call, string[] Arguments, bool Unproven);

/// <summary>Whether an action can bring a window forward or take focus. The permission layer gates <see cref="May"/> and <see cref="Yes"/>.</summary>
public enum ForegroundEffect
{
    No,
    May,
    Yes,
}

internal sealed record ActionRoute(AccessibleAction Action, AccessibilityPlatform Platform, ActionStep[] Steps, ForegroundEffect Foreground);

/// <summary>How an action's effect is proven after re-reading the element (spec <c>actions.*.readback.proof</c>).</summary>
public enum ReadbackProof
{
    /// <summary>Nothing generic proves the effect: the outcome is unverifiable.</summary>
    None,

    /// <summary>"On" (any of <see cref="ReadbackRule.States"/> present) differs from before.</summary>
    StateFlips,

    /// <summary>The state is present (positive evidence).</summary>
    StatePresent,

    /// <summary>The state is absent; Unknown is not absent.</summary>
    StateAbsent,

    /// <summary>The value equals the request; numbers compare as numbers.</summary>
    ValueEquals,

    /// <summary>The numeric value went up.</summary>
    ValueIncreases,

    /// <summary>The numeric value went down.</summary>
    ValueDecreases,

    /// <summary>The scroll position differs from before.</summary>
    ScrollPositionChanges,

    /// <summary>The window is missing from a complete window listing.</summary>
    WindowAbsent,
}

/// <summary>The generated read-back rule of one action, in canonical terms, the same on every OS.</summary>
/// <param name="SecureUnverifiable">A secure field is never read back: the outcome is unverifiable.</param>
public sealed record ReadbackRule(AccessibleAction Action, ReadbackProof Proof, IReadOnlyList<State> States, bool SecureUnverifiable, string? Note);
