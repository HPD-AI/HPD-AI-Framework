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
    public Evidence<string> AccessibleId { get; private set; } = Evidence<string>.Unknown();
    public Evidence<HashSet<string>> States { get; private set; } = Evidence<HashSet<string>>.Unknown();
    public Evidence<HashSet<string>> Interfaces { get; private set; } = Evidence<HashSet<string>>.Unknown();
    public Evidence<string[]> Actions { get; private set; } = Evidence<string[]>.Absent();

    /// <summary>The child count, when the walk asked for it before deciding not to enumerate a large self-managed container.</summary>
    public Evidence<int> ChildCount { get; private set; } = Evidence<int>.Unknown("not asked");
    public Evidence<Dictionary<string, string>> Attributes { get; private set; } = Evidence<Dictionary<string, string>>.Unknown();
    public Evidence<Rect> Bounds { get; private set; } = Evidence<Rect>.Absent();
    public Evidence<(string Bus, ObjectPath Path)[]> Children { get; private set; } = Evidence<(string, ObjectPath)[]>.Unknown();

    public bool Implements(string iface) => Interfaces.IsKnown && Interfaces.Value!.Contains(iface);
    public bool Has(string state) => States.IsKnown && States.Value!.Contains(state);

    public static async Task<AtspiNodeFacts> ReadAsync(DBusConnection c, string bus, ObjectPath path, Role? parentRole, bool children, Deadline d, CancellationToken ct, int managedChildLimit = 0)
    {
        var f = new AtspiNodeFacts(bus, path) { ParentRole = parentRole };
        var acc = new Accessible(c, bus, path);
        // Asked together: one round trip instead of seven. The app answers them in turn all the same.
        var roleRead = AtspiCall.Run(acc.GetRoleAsync, d, ct);
        var nameRead = AtspiCall.Run(acc.GetNameAsync, d, ct);
        var descriptionRead = AtspiCall.Run(acc.GetDescriptionAsync, d, ct);
        var idRead = AtspiCall.Run(acc.GetAccessibleIdAsync, d, ct);
        var statesRead = AtspiCall.Run(acc.GetStateAsync, d, ct);
        var interfacesRead = AtspiCall.Run(acc.GetInterfacesAsync, d, ct);
        var attributesRead = AtspiCall.Run(acc.GetAttributesAsync, d, ct);
        await Task.WhenAll(roleRead, nameRead, descriptionRead, idRead, statesRead, interfacesRead, attributesRead).ConfigureAwait(false);
        var role = await roleRead.ConfigureAwait(false);
        if (role.IsKnown) { f.RoleNumber = role.Value; f.NativeRole = AtspiNumbers.RoleName(role.Value); }
        f.OwnName = f.Name = await nameRead.ConfigureAwait(false);
        f.Description = await descriptionRead.ConfigureAwait(false);
        f.AccessibleId = await idRead.ConfigureAwait(false);
        f.States = (await statesRead.ConfigureAwait(false)).Map(StateNames);
        f.Interfaces = (await interfacesRead.ConfigureAwait(false)).Map(i => i.Select(Short).ToHashSet(StringComparer.Ordinal));
        f.Attributes = await attributesRead.ConfigureAwait(false);
        // The next round, likewise: what depends on the interfaces and the states.
        var boundsRead = f.Implements("Component") ? AtspiCall.Run(() => new Component(c, bus, path).GetExtentsAsync(0), d, ct) : null; // 0 = ATSPI_COORD_TYPE_SCREEN
        var ownChildren = children && Virtualization.Detect(AccessibilityPlatform.Atspi, null, f).IsFalse();
        var childrenRead = ownChildren ? AtspiCall.Run(acc.GetChildrenAsync, d, ct) : null;
        if (f.Implements("Action"))
            f.Actions = await ReadActionNamesAsync(new Atspi.Bindings.Action(c, bus, path), d, ct).ConfigureAwait(false);
        else if (f.Interfaces.IsKnown)
            f.Actions = Evidence<string[]>.Known([]); // the interface list is known and has no Action: it has none
        await f.NameAsync(c, d, ct).ConfigureAwait(false);
        if (boundsRead is not null)
            f.Bounds = (await boundsRead.ConfigureAwait(false)).Map(e => new Rect(e.Item1, e.Item2, e.Item3, e.Item4));
        if (children && childrenRead is null)
        {
            // Never enumerate a container that manages its descendants without asking its size first
            // (vocabulary virtualization.rules; a Calc sheet reports ~1.07 billion). Small ones are walked.
            var count = await AtspiCall.Run(acc.GetChildCountAsync, d, ct).ConfigureAwait(false);
            f.ChildCount = count;
            f.Children = count.IsKnown && count.Value <= managedChildLimit
                ? await AtspiCall.Run(acc.GetChildrenAsync, d, ct).ConfigureAwait(false)
                : Evidence<(string, ObjectPath)[]>.Unknown(count.IsKnown ? $"manages_descendants: {count.Value} children" : "manages_descendants: child count unreadable");
        }
        else if (childrenRead is not null)
            f.Children = await childrenRead.ConfigureAwait(false);
        return f;
    }

    /// <summary>
    /// The name by the spec's sources (properties.name.atspi). Only an object a labelling source is for costs more calls;
    /// a label that cannot be read leaves the object's own name.
    /// </summary>
    private async Task NameAsync(DBusConnection c, Deadline d, CancellationToken ct)
    {
        foreach (var source in NativePropertySources.For(AccessibilityPlatform.Atspi, Property.Name))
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
                    if (await AtspiCall.Run(new Accessible(c, bus, path).GetNameAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value.Length: > 0 } name) names.Add(name.Value!);
        return names.Count > 0 ? Evidence<string>.Known(string.Join(' ', names)) : Evidence<string>.Absent($"no {relation}");
    }

    // GetActions returns *localized* names ("Click", "Umschalten"); the vocabulary matches the
    // toolkit's non-localized names ("click", "toggle"), which only GetName(i) returns.
    private static async Task<Evidence<string[]>> ReadActionNamesAsync(Atspi.Bindings.Action action, Deadline d, CancellationToken ct)
    {
        var count = await AtspiCall.Run(action.GetNActionsAsync, d, ct).ConfigureAwait(false);
        if (!count.IsKnown) return Evidence<string[]>.Unknown(count.Reason ?? "NActions unreadable");
        var names = new string[count.Value];
        for (var i = 0; i < names.Length; i++)
        {
            var index = i;
            var name = await AtspiCall.Run(() => action.GetNameAsync(index), d, ct).ConfigureAwait(false);
            if (!name.IsKnown) return Evidence<string[]>.Unknown($"action {index} name unreadable");
            names[i] = name.Value!;
        }
        return Evidence<string[]>.Known(names);
    }

    public Evidence<bool> Test(NativeCondition c) => c.Kind switch
    {
        // A state set that was read is complete: a missing bit is a known false.
        ConditionKind.State => States.Map(s => s.Contains(c.Name)),
        ConditionKind.Interface => Interfaces.Map(s => s.Contains(c.Name)),
        ConditionKind.ActionName => Actions.IsAbsent ? Evidence.False : Actions.Map(a => a.Contains(c.Name, StringComparer.OrdinalIgnoreCase)),
        ConditionKind.Toolkit => Attributes.Map(a => a.TryGetValue("toolkit", out var toolkit) && string.Equals(toolkit, c.Name, StringComparison.OrdinalIgnoreCase)),
        ConditionKind.XmlRole => Attributes.Map(a => a.TryGetValue("xml-roles", out var roles)
            && roles.Split(' ', StringSplitOptions.RemoveEmptyEntries).Intersect(c.Name.Split('|')).Any()),
        _ => Evidence<bool>.Absent("not an AT-SPI condition"),
    };

    /// <summary>AT-SPI state is two 32-bit words; bit n is AtspiStateType n.</summary>
    internal static HashSet<string> StateNames(uint[] words)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var w = 0; w < words.Length; w++)
            for (var b = 0; b < 32; b++)
                if ((words[w] & (1u << b)) != 0 && AtspiNumbers.StateName((uint)(w * 32 + b)) is { } name) names.Add(name);
        return names;
    }

    private static string Short(string iface) => iface.StartsWith("org.a11y.atspi.", StringComparison.Ordinal) ? iface["org.a11y.atspi.".Length..] : iface;
}
