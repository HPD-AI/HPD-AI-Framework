using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The native facts of one AT-SPI object, read once and answered from that read.
/// A source that could not be read answers Unknown, so the resolvers fall back
/// instead of guessing.
/// </summary>
internal sealed class AtspiNodeFacts : INativeFacts
{
    private AtspiNodeFacts(string bus, ObjectPath path) { Bus = bus; Path = path; }

    public string Bus { get; }
    public ObjectPath Path { get; }
    public string? NativeRole { get; private set; }
    public uint? RoleNumber { get; private set; }
    public string? NativeSubrole => null;
    public Role? ParentRole { get; private set; }
    public Evidence<string> Name { get; private set; } = Evidence<string>.Unknown();

    /// <summary>The object's own name; <see cref="Name"/> is the spec's (a field's label, where the object has no name of its own).</summary>
    public Evidence<string> OwnName { get; private set; } = Evidence<string>.Unknown();

    /// <summary>
    /// Whether the name is a stable label. A dropdown without a label is named after its chosen option, which changes.
    /// </summary>
    public bool NameIsStable { get; private set; } = true;
    public Evidence<string> Description { get; private set; } = Evidence<string>.Unknown();
    public Evidence<AtspiStates> States { get; private set; } = Evidence<AtspiStates>.Unknown();
    public Evidence<AtspiInterfaces> Interfaces { get; private set; } = Evidence<AtspiInterfaces>.Unknown();

    /// <summary>The names of its actions; a walk reads them only where something asks (<see cref="ReadActionsAsync"/>).</summary>
    public Evidence<string[]> Actions { get; private set; } = Evidence<string[]>.Unknown("not asked");

    /// <summary>The child count, when the walk asked for it before deciding not to enumerate a large self-managed container.</summary>
    public Evidence<int> ChildCount { get; private set; } = Evidence<int>.Unknown("not asked");
    private Evidence<Dictionary<string, string>>? _attributes;
    public Evidence<Rect> Bounds { get; private set; } = Evidence<Rect>.Absent();
    public Evidence<(string Bus, ObjectPath Path)[]> Children { get; private set; } = Evidence<(string, ObjectPath)[]>.Unknown();

    public bool Implements(string iface) => Interfaces.IsKnown && Interfaces.Value.Contains(iface);
    public bool Has(string state) => States.IsKnown && States.Value.Contains(state);

    /// <summary>One object with all its rules may ask, as it is now.</summary>
    public static async Task<AtspiNodeFacts> ReadAsync(AtspiPlaces places, string bus, ObjectPath path, Role? parentRole, Deadline d, CancellationToken ct)
    {
        var f = new AtspiNodeFacts(bus, path) { ParentRole = parentRole };
        var attributes = f.AttributesAsync(places.Connection, d, ct);
        await f.ReadOwnAsync(places.Connection, d, ct).ConfigureAwait(false);
        await Task.WhenAll(attributes, f.ReadBoundsAsync(places, null, d, ct), f.ReadActionsAsync(places.Connection, d, ct), f.ReadNameAsync(places.Connection, d, ct)).ConfigureAwait(false);
        return f;
    }

    /// <summary>One object of a walk, with its children: what the rules of its role ask, and no more.</summary>
    /// <param name="window">The title of the window walked, where known (<see cref="AtspiPlaces.SpaceAsync"/>).</param>
    public static async Task<AtspiNodeFacts> WalkAsync(AtspiPlaces places, string bus, ObjectPath path, Role? parentRole, string? window, int managedChildLimit, Deadline d, CancellationToken ct)
    {
        var f = new AtspiNodeFacts(bus, path) { ParentRole = parentRole };
        var c = places.Connection;
        await f.ReadOwnAsync(c, d, ct).ConfigureAwait(false);
        await Task.WhenAll(f.ReadBoundsAsync(places, window, d, ct), f.ReadChildrenAsync(c, managedChildLimit, d, ct), f.ReadNameAsync(c, d, ct),
            RoleResolver.Asks(AccessibilityPlatform.Atspi, f, ConditionKind.ActionName) ? f.ReadActionsAsync(c, d, ct) : Task.CompletedTask,
            RoleResolver.Asks(AccessibilityPlatform.Atspi, f, ConditionKind.Toolkit, ConditionKind.XmlRole) ? f.AttributesAsync(c, d, ct) : Task.CompletedTask).ConfigureAwait(false);
        return f;
    }

    /// <summary>Asked together: one round trip instead of five. The app answers them in turn all the same.</summary>
    private async Task ReadOwnAsync(DBusConnection c, Deadline d, CancellationToken ct)
    {
        var acc = new Accessible(c, Bus, Path);
        var name = AtspiCall.Run(acc.GetNameAsync, d, ct);
        var description = AtspiCall.Run(acc.GetDescriptionAsync, d, ct);
        var states = AtspiCall.Run(acc.GetStateAsync, d, ct);
        var interfaces = AtspiCall.Run(acc.GetInterfacesAsync, d, ct);
        var role = await AtspiCall.Run(acc.GetRoleAsync, d, ct).ConfigureAwait(false);
        if (role.IsKnown) { RoleNumber = role.Value; NativeRole = AtspiNumbers.RoleName(role.Value); }
        OwnName = Name = await name.ConfigureAwait(false);
        Description = await description.ConfigureAwait(false);
        States = (await states.ConfigureAwait(false)).Map(AtspiStates.Of);
        Interfaces = (await interfaces.ConfigureAwait(false)).Map(AtspiInterfaces.Of);
    }

    private async Task ReadBoundsAsync(AtspiPlaces places, string? window, Deadline d, CancellationToken ct)
    {
        if (Implements("Component")) Bounds = await places.BoundsAsync(Bus, Path, window, d, ct).ConfigureAwait(false);
    }

    private async Task ReadChildrenAsync(DBusConnection c, int managedChildLimit, Deadline d, CancellationToken ct)
    {
        var acc = new Accessible(c, Bus, Path);
        if (!Virtualization.Detect(AccessibilityPlatform.Atspi, null, this).IsFalse())
        {
            // Never enumerate a container that manages its descendants without asking its size first
            // (vocabulary virtualization.rules; a Calc sheet reports ~1.07 billion). Small ones are walked.
            ChildCount = await AtspiCall.Run(acc.GetChildCountAsync, d, ct).ConfigureAwait(false);
            if (!ChildCount.IsKnown || ChildCount.Value > managedChildLimit)
            {
                Children = Evidence<(string, ObjectPath)[]>.Unknown(ChildCount.IsKnown ? $"manages_descendants: {ChildCount.Value} children" : "manages_descendants: child count unreadable");
                return;
            }
        }
        Children = await AtspiCall.Run(acc.GetChildrenAsync, d, ct).ConfigureAwait(false);
    }

    /// <summary>The object attributes, asked once and only where wanted.</summary>
    public async Task<Evidence<Dictionary<string, string>>> AttributesAsync(DBusConnection c, Deadline d, CancellationToken ct) =>
        _attributes ??= await AtspiCall.Run(new Accessible(c, Bus, Path).GetAttributesAsync, d, ct).ConfigureAwait(false);

    /// <summary>
    /// The name by the spec's sources (properties.name.atspi). Only an object a labelling source is for costs more calls;
    /// a label that cannot be read leaves the object's own name.
    /// </summary>
    private async Task ReadNameAsync(DBusConnection c, Deadline d, CancellationToken ct)
    {
        foreach (var source in PropertyResolver.Sources(AccessibilityPlatform.Atspi, Property.Name))
        {
            if (source.Gate is { } gate && !Condition.Evaluate(gate, this).IsTrue()) continue;
            if (source.Members[0] == "Accessible.Name")
            {
                if (!OwnName.IsKnown || OwnName.Value!.Length > 0) break;
            }
            else if (source.Key is { } relation && await RelatedNamesAsync(c, relation, d, ct).ConfigureAwait(false) is { IsKnown: true, Value.Length: > 0 } label)
            {
                Name = label;
                return;
            }
        }
        NameIsStable = NativeRole != "COMBO_BOX";
    }

    /// <summary>The names of the objects this one is related to, joined; Absent when it has no such relation.</summary>
    public async Task<Evidence<string>> RelatedNamesAsync(DBusConnection c, string relation, Deadline d, CancellationToken ct)
    {
        if (AtspiNumbers.Relation(relation) is not { } number) return Evidence<string>.Unknown($"no relation {relation}");
        var set = await AtspiCall.Run(new Accessible(c, Bus, Path).GetRelationSetAsync, d, ct).ConfigureAwait(false);
        if (!set.IsKnown) return Evidence<string>.Unknown(set.Reason);
        var names = new List<string>();
        foreach (var (kind, targets) in set.Value!)
            if (kind == number)
                foreach (var (bus, path) in targets)
                    if (await LabelTextAsync(c, bus, path, d, ct).ConfigureAwait(false) is { Length: > 0 } name) names.Add(name);
        return names.Count > 0 ? Evidence<string>.Known(string.Join(' ', names)) : Evidence<string>.Absent($"no {relation}");
    }

    /// <summary>What a label says: its name, or its text where it has none. The length is asked first: a text is never read to an end nobody named.</summary>
    private static async Task<string?> LabelTextAsync(DBusConnection c, string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        const int Longest = 300;
        if (await AtspiCall.Run(new Accessible(c, bus, path).GetNameAsync, d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } name }) return null;
        if (name.Length > 0) return name;
        var text = new Text(c, bus, path);
        return await AtspiCall.Run(text.GetCharacterCountAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: > 0 and var count }
            ? (await AtspiCall.Run(() => text.GetTextAsync(0, Math.Min(count, Longest)), d, ct).ConfigureAwait(false)).ValueOr("")?.Trim() : null;
    }

    // GetActions returns *localized* names ("Click", "Umschalten"); the vocabulary matches the
    // toolkit's non-localized names ("click", "toggle"), which only GetName(i) returns.
    public async Task ReadActionsAsync(DBusConnection c, Deadline d, CancellationToken ct)
    {
        if (!Interfaces.IsKnown || Actions.IsKnown) return;
        if (!Implements("Action")) { Actions = Evidence<string[]>.Known([]); return; } // the interface list is known and has no Action: it has none
        var action = new Atspi.Bindings.Action(c, Bus, Path);
        var count = await AtspiCall.Run(action.GetNActionsAsync, d, ct).ConfigureAwait(false);
        if (!count.IsKnown) { Actions = Evidence<string[]>.Unknown(count.Reason ?? "NActions unreadable"); return; }
        var names = await Task.WhenAll(Enumerable.Range(0, count.Value).Select(i => AtspiCall.Run(() => action.GetNameAsync(i), d, ct))).ConfigureAwait(false);
        var lost = Array.FindIndex(names, n => !n.IsKnown);
        Actions = lost >= 0 ? Evidence<string[]>.Unknown($"action {lost} name unreadable") : Evidence<string[]>.Known(Array.ConvertAll(names, n => n.Value!));
    }

    private Evidence<Dictionary<string, string>> Attributes => _attributes ?? Evidence<Dictionary<string, string>>.Unknown("not asked");

    public Evidence<bool> Test(NativeCondition c) => c.Kind switch
    {
        // A state set that was read is complete: a missing bit is a known false.
        ConditionKind.State => States.IsKnown ? Evidence<bool>.Known(States.Value.Contains(c.Name)) : States.Map(_ => false),
        ConditionKind.Interface => Interfaces.IsKnown ? Evidence<bool>.Known(Interfaces.Value.Contains(c.Name)) : Interfaces.Map(_ => false),
        ConditionKind.Named => OwnName.Map(n => !string.IsNullOrWhiteSpace(n)),
        ConditionKind.ActionName or ConditionKind.Toolkit or ConditionKind.XmlRole => TestAsked(c),
        _ => Evidence<bool>.Absent("not an AT-SPI condition"),
    };

    // Apart from the states and interfaces: these allocate, and a walk tests those dozens of times per element.
    private Evidence<bool> TestAsked(NativeCondition c) => c.Kind switch
    {
        ConditionKind.ActionName => Actions.IsAbsent ? Evidence.False : Actions.Map(a => a.Contains(c.Name, StringComparer.OrdinalIgnoreCase)),
        ConditionKind.Toolkit => Attributes.Map(a => a.TryGetValue("toolkit", out var toolkit) && string.Equals(toolkit, c.Name, StringComparison.OrdinalIgnoreCase)),
        _ => Attributes.Map(a => a.TryGetValue("xml-roles", out var roles)
            && roles.Split(' ', StringSplitOptions.RemoveEmptyEntries).Intersect(c.Name.Split('|')).Any()),
    };
}
