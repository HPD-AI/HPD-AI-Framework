namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>The native accessibility API a rule table applies to.</summary>
internal enum AccessibilityPlatform
{
    /// <summary>Windows UI Automation.</summary>
    Uia,

    /// <summary>Linux AT-SPI2.</summary>
    Atspi,

    /// <summary>macOS AXUIElement.</summary>
    Ax,
}

/// <summary>Kind of a <see cref="NativeCondition"/>.</summary>
internal enum ConditionKind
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

    /// <summary>UIA: an integer property has a bit set (Name = property, Value = the bit, decimal; e.g. LegacyIAccessibleState and STATE_SYSTEM_PRESSED = 8).</summary>
    PropertyHasBit,

    /// <summary>AT-SPI: a state bit is set (Name = AtspiStateType name, e.g. <c>EDITABLE</c>).</summary>
    State,

    /// <summary>AT-SPI: the object implements an interface (Name = short name, e.g. <c>Selection</c>).</summary>
    Interface,

    /// <summary>AT-SPI: the <c>toolkit</c> object attribute is Name; an element without one has no such toolkit.</summary>
    Toolkit,

    /// <summary>AT-SPI: the <c>xml-roles</c> object attribute is one of Name (<c>|</c>-separated).</summary>
    XmlRole,

    /// <summary>AX: an attribute is settable (Name = attribute).</summary>
    AttributeSettable,

    /// <summary>AX: the element lists an attribute among its own (Name = attribute). Some apps answer for attributes they do not list.</summary>
    AttributeListed,

    /// <summary>AX: an attribute equals Value (Name = attribute).</summary>
    AttributeEquals,

    /// <summary>The parent's canonical role is Name. Evaluated by the resolver from <see cref="INativeFacts.ParentRole"/>.</summary>
    ParentRole,

    /// <summary>AX: the subrole is Name.</summary>
    Subrole,

    /// <summary>AT-SPI: the Action interface offers an action named Name (e.g. GTK 3's switch offers <c>toggle</c>).</summary>
    ActionName,

    /// <summary>AT-SPI: the element has a name of its own.</summary>
    Named,

    /// <summary>The element's native role is Name. Evaluated by the resolver from <see cref="INativeFacts.NativeRole"/>.</summary>
    NativeRole,
}

/// <summary>One native test. Backends answer it; the resolver applies <see cref="Negate"/>.</summary>
internal readonly record struct NativeCondition(ConditionKind Kind, string Name, string? Value = null, bool Negate = false);

/// <summary>
/// What a backend knows about one native element, in the vocabulary of its API.
/// Backends implement this over their bindings; tests implement it over recorded dumps.
/// </summary>
internal interface INativeFacts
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

/// <param name="Unsaid">All holding, the element does not tell this state at all: it is unknown when the rule does not make it present.</param>
internal sealed record StateRule(State State, NativeCondition[] All, NativeCondition[] Any, string[] NativeRoles, Role[] AppliesTo, string? Hook, bool Unproven, NativeCondition[]? Unsaid = null);

/// <summary>A set_attribute step sent again every <paramref name="EveryMs"/> until its state reads back, for at most <paramref name="ForMs"/> (spec <c>repeat</c>).</summary>
internal sealed record StepRepeat(int EveryMs, int ForMs);

/// <param name="Child">When set, the step acts on a child of the element: <c>role:scrollbar</c> (canonical role) or <c>subrole:AXCloseButton</c> (native subrole).</param>
/// <param name="OnlyRole">The step applies only to an element of this canonical role (spec <c>only_role</c>).</param>
/// <param name="OnlyNativeRole">The step applies only to an element of this native role (spec <c>only_native_role</c>).</param>
/// <param name="When">Preconditions in the role-rule grammar (spec <c>when</c>); every one must read Known true.</param>
/// <param name="Owner">AT-SPI: the step acts on the nearest ancestor of this role, by the element's index in its parent (spec <c>owner_role</c>).</param>
/// <param name="FocusFirstInPage">AX: inside a web page the element takes the focus before the call (spec <c>focus_first</c>).</param>
/// <param name="ParentState">AT-SPI: the step applies only to an element whose parent has this native state (spec <c>parent_state</c>).</param>
/// <param name="ParentOffers">AT-SPI: with <paramref name="ParentState"/>, the interface the parent must also offer (spec <c>parent_offers</c>).</param>
/// <param name="ReadsBack">The state that proves this step, where it is not the action's own (spec <c>reads_back</c>).</param>
/// <param name="ClearsSelection">AT-SPI: what the parent has selected is cleared first, as this step alone would leave it (spec <c>clears_selection</c>).</param>
internal sealed record ActionStep(string Mechanism, string Target, string? Call, string[] Arguments, bool Unproven, string? Child = null, Role? OnlyRole = null, string? OnlyNativeRole = null, NativeCondition[]? When = null, Role? Owner = null, StepRepeat? Repeat = null, bool FocusFirstInPage = false, string? ParentToolkit = null, string? ParentState = null, string? ParentOffers = null, State? ReadsBack = null, bool ClearsSelection = false)
{
    /// <summary>
    /// Whether the step's limits and preconditions allow it on this element. A precondition that cannot be
    /// read skips the step: a backend never acts on a guess. Backends skip a step that does not apply.
    /// </summary>
    public bool AppliesTo(Role role, INativeFacts facts) =>
        (OnlyRole is null || OnlyRole == role)
        && (OnlyNativeRole is null || string.Equals(OnlyNativeRole, facts.NativeRole, StringComparison.Ordinal))
        && (When is null || When.All(c => Condition.Evaluate(c, facts).IsTrue()));
}

/// <summary>Whether an action can bring a window forward or take focus. The permission layer gates <see cref="May"/> and <see cref="Yes"/>.</summary>
internal enum ForegroundEffect
{
    No,
    May,
    Yes,
}

/// <param name="SelectsIn">On an option of an element of this role the action chooses it, and closes the list (spec <c>selects_in</c>).</param>
/// <param name="FocusFirst">An element of this role is given the keyboard before the call (spec <c>focus_first</c>).</param>
internal sealed record ActionRoute(AccessibleAction Action, AccessibilityPlatform Platform, ActionStep[] Steps, ForegroundEffect Foreground, Role? SelectsIn = null, Role? FocusFirst = null);

/// <summary>How an action's effect is proven after re-reading the element (spec <c>actions.*.readback.proof</c>).</summary>
internal enum ReadbackProof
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

    /// <summary>The element's bounds match the request (<see cref="ReadbackRule.Part"/>: position or size) within <see cref="ReadbackRule.Tolerance"/>.</summary>
    BoundsMatch,
}

/// <summary>The generated read-back rule of one action, in canonical terms, the same on every OS.</summary>
/// <param name="SecureUnverifiable">A secure field is never read back: the outcome is unverifiable.</param>
/// <param name="Part">For <see cref="ReadbackProof.BoundsMatch"/>: <c>position</c> or <c>size</c>.</param>
/// <param name="Tolerance">For <see cref="ReadbackProof.BoundsMatch"/>: the allowed difference, in the OS's unit.</param>
internal sealed record ReadbackRule(AccessibleAction Action, ReadbackProof Proof, IReadOnlyList<State> States, bool SecureUnverifiable, string? Note, string? Part = null, double Tolerance = 0);

/// <summary>How a canonical property's value is written (spec <c>properties.*.type</c>).</summary>
internal enum PropertyType
{
    /// <summary>Free text.</summary>
    Text,

    /// <summary>A number, invariant culture.</summary>
    Number,

    /// <summary>An integer, invariant culture.</summary>
    Integer,

    /// <summary>A rectangle <c>x,y,width,height</c>.</summary>
    Rect,

    /// <summary>A range <c>min..max</c>.</summary>
    Range,

    /// <summary>A URL.</summary>
    Url,
}

/// <summary>What kind of native member a property source reads.</summary>
internal enum PropertySourceKind
{
    /// <summary>A UIA property or an AT-SPI D-Bus property.</summary>
    Property,

    /// <summary>An AT-SPI method.</summary>
    Method,

    /// <summary>An AX attribute.</summary>
    Attribute,

    /// <summary>Computed by the backend (named in <see cref="PropertySource.Members"/>).</summary>
    Computed,

    /// <summary>An AX C function.</summary>
    Function,
}

/// <summary>
/// One native source of a canonical property, from the spec. Sources of one property and
/// platform are tried in order; see <see cref="PropertyResolver"/>.
/// </summary>
/// <param name="Members">The native member(s): two for a range or rect read from two members.</param>
/// <param name="Key">The object-attribute key, for AT-SPI <c>Accessible.GetAttributes</c>.</param>
/// <param name="Gate">Read only when this holds (a UIA pattern or AT-SPI interface).</param>
/// <param name="Decode">A named decoder (<c>heading_level</c>).</param>
/// <param name="Count">The attribute is an array and the property is its length.</param>
/// <param name="NotNativeRoles">Never read for these native roles, whatever the gate says.</param>
internal sealed record PropertySource(Property Property, AccessibilityPlatform Platform, PropertySourceKind Kind, IReadOnlyList<string> Members, string? Key, NativeCondition? Gate, string? Decode, bool Count, bool Unproven, IReadOnlyList<string>? NotNativeRoles = null);

/// <summary>How a backend hears a native event.</summary>
internal enum EventMechanism
{
    /// <summary>A UIA automation event (UIA_{name}EventId).</summary>
    UiaEvent,

    /// <summary>UIA focus changes (AddFocusChangedEventHandler).</summary>
    UiaFocusChanged,

    /// <summary>UIA structure changes (AddStructureChangedEventHandler).</summary>
    UiaStructureChanged,

    /// <summary>UIA AutomationPropertyChanged for any property the backend reads.</summary>
    UiaAnyPropertyChanged,

    /// <summary>UIA AutomationPropertyChanged for one property (UIA_{name}PropertyId).</summary>
    UiaPropertyChanged,

    /// <summary>A Win32 WinEvent hook (EVENT_SYSTEM_*).</summary>
    WinEvent,

    /// <summary>An AT-SPI D-Bus event signal (<c>Object:StateChanged</c> = interface org.a11y.atspi.Event.Object, member StateChanged).</summary>
    AtspiSignal,

    /// <summary>An AX notification.</summary>
    AxNotification,
}

/// <summary>The native events that signal one canonical event kind on one OS, from the spec.</summary>
internal sealed record NativeEventSource(EventKind Kind, AccessibilityPlatform Platform, EventMechanism Mechanism, IReadOnlyList<string> Names, bool Unproven);

/// <summary>
/// A composite action (check, uncheck; spec <c>actions.*.composite</c>), run by <see cref="CompositeAction"/>.
/// </summary>
/// <param name="WantOn">The state asked for: on (checked/pressed) or off.</param>
/// <param name="Steps">Actions tried in order, each verified as "on" flipping.</param>
/// <param name="RadioSteps">The steps for a radio button; null = refused (a radio button is never unchecked on its own).</param>
internal sealed record CompositeRule(AccessibleAction Action, bool WantOn, IReadOnlyList<AccessibleAction> Steps, IReadOnlyList<AccessibleAction>? RadioSteps);

/// <summary>What a table operation returns.</summary>
internal enum TableResult
{
    /// <summary>One cell's text.</summary>
    Text,

    /// <summary>One text per item (headers).</summary>
    Texts,

    /// <summary>Row numbers, 0-based.</summary>
    Indexes,
}

/// <summary>A table axis a step iterates or indexes by.</summary>
internal enum TableAxis
{
    Row,
    Column,
}

/// <summary>The kind of native member a table step reads.</summary>
internal enum TableMemberKind
{
    /// <summary>A UIA pattern method or an AT-SPI interface method (<see cref="TableRoute.Owner"/> names the pattern or interface).</summary>
    Call,

    /// <summary>An AX attribute.</summary>
    Attribute,

    /// <summary>An AX parameterized attribute, given the operation's arguments.</summary>
    ParameterizedAttribute,
}

/// <summary>
/// One generated way to run a table operation on one OS; a backend tries an operation's steps in order and the
/// first that answers wins. <see cref="Per"/>: call once for each row or column. <see cref="At"/>: take that item
/// of the returned array. <see cref="Then"/>: read this member on each item (<see cref="ThenAt"/>: take that item of it).
/// </summary>
internal sealed record TableRoute(TableOperation Operation, AccessibilityPlatform Platform, TableMemberKind Kind, string? Owner, string Member,
    TableAxis? Per, TableAxis? At, string? Then, TableAxis? ThenAt, bool Unproven);

/// <summary>What a text operation returns (spec <c>text.operations.*.returns</c>).</summary>
internal enum TextResult
{
    /// <summary>A number of code points.</summary>
    Count,

    /// <summary>A piece of the text.</summary>
    Text,

    /// <summary>A code-point range (start, length).</summary>
    Range,

    /// <summary>A caret offset, or the offset under a point.</summary>
    Offset,

    /// <summary>Screen bounds of the target range.</summary>
    Rect,

    /// <summary>Parts of the text in order, each with its range and its bounds or its formatting (<see cref="TextPiece"/>).</summary>
    Pieces,

    /// <summary>A write, proven by reading its proof operation.</summary>
    None,
}

/// <summary>The kind of native member a text step reads or writes.</summary>
internal enum TextMemberKind
{
    /// <summary>A UIA Text-pattern member or an AT-SPI method.</summary>
    Call,

    /// <summary>An AT-SPI D-Bus property or a UIA property.</summary>
    Property,

    /// <summary>An AX attribute.</summary>
    Attribute,

    /// <summary>An AX parameterized attribute.</summary>
    ParameterizedAttribute,

    /// <summary>An AX attribute written with the target range.</summary>
    WriteAttribute,
}

/// <summary>One generated way to run a text operation on one OS; steps are tried in order and the first that answers wins.</summary>
internal sealed record TextRoute(TextOperation Operation, AccessibilityPlatform Platform, TextMemberKind Kind, string? Owner, string Member, string? Then, bool Unproven);

/// <summary>What of a text attribute is shown: whether a test holds (None), or its value as text or as a colour (#rrggbb).</summary>
internal enum TextFormatValue { None, Text, Color }

/// <summary>
/// How one OS's text attributes read as one canonical format (spec <c>text.formats</c>). The first of <see cref="Attributes"/>
/// that is there decides, by any test that is given: a word in <see cref="In"/>, one not in <see cref="NotIn"/>, a number of at
/// least <see cref="AtLeast"/>, or one below or above zero (<see cref="Sign"/> -1 or 1).
/// </summary>
internal sealed record TextFormatRule(string Token, AccessibilityPlatform Platform, string[] Attributes, TextFormatValue Value, double? AtLeast, int Sign, string[] In, string[] NotIn);
