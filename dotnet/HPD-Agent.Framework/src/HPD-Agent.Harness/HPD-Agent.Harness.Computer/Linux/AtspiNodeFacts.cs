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
        var role = await AtspiCall.Run(acc.GetRoleAsync, d, ct).ConfigureAwait(false);
        if (role.IsKnown) { f.RoleNumber = role.Value; f.NativeRole = AtspiNumbers.RoleName(role.Value); }
        f.Name = await AtspiCall.Run(acc.GetNameAsync, d, ct).ConfigureAwait(false);
        f.Description = await AtspiCall.Run(acc.GetDescriptionAsync, d, ct).ConfigureAwait(false);
        f.AccessibleId = await AtspiCall.Run(acc.GetAccessibleIdAsync, d, ct).ConfigureAwait(false);
        f.States = (await AtspiCall.Run(acc.GetStateAsync, d, ct).ConfigureAwait(false)).Map(StateNames);
        f.Interfaces = (await AtspiCall.Run(acc.GetInterfacesAsync, d, ct).ConfigureAwait(false)).Map(i => i.Select(Short).ToHashSet(StringComparer.Ordinal));
        f.Attributes = await AtspiCall.Run(acc.GetAttributesAsync, d, ct).ConfigureAwait(false);
        if (f.Implements("Action"))
            f.Actions = await ReadActionNamesAsync(new Atspi.Bindings.Action(c, bus, path), d, ct).ConfigureAwait(false);
        else if (f.Interfaces.IsKnown)
            f.Actions = Evidence<string[]>.Known([]); // the interface list is known and has no Action: it has none
        if (f.Implements("Component"))
            f.Bounds = (await AtspiCall.Run(() => new Component(c, bus, path).GetExtentsAsync(0), d, ct).ConfigureAwait(false)) // 0 = ATSPI_COORD_TYPE_SCREEN
                .Map(e => new Rect(e.Item1, e.Item2, e.Item3, e.Item4));
        if (children && !Virtualization.Detect(AccessibilityPlatform.Atspi, null, f).IsFalse())
        {
            // Never enumerate a container that manages its descendants without asking its size first
            // (vocabulary virtualization.rules; a Calc sheet reports ~1.07 billion). Small ones are walked.
            var count = await AtspiCall.Run(acc.GetChildCountAsync, d, ct).ConfigureAwait(false);
            f.ChildCount = count;
            f.Children = count.IsKnown && count.Value <= managedChildLimit
                ? await AtspiCall.Run(acc.GetChildrenAsync, d, ct).ConfigureAwait(false)
                : Evidence<(string, ObjectPath)[]>.Unknown(count.IsKnown ? $"manages_descendants: {count.Value} children" : "manages_descendants: child count unreadable");
        }
        else if (children)
            f.Children = await AtspiCall.Run(acc.GetChildrenAsync, d, ct).ConfigureAwait(false);
        return f;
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
        ConditionKind.ActionName => Actions.IsAbsent ? Evidence.False : Actions.Map(a => a.Contains(c.Name, StringComparer.Ordinal)),
        ConditionKind.XmlRole => Attributes.Map(a => a.TryGetValue("xml-roles", out var roles)
            && roles.Split(' ', StringSplitOptions.RemoveEmptyEntries).Intersect(c.Name.Split('|')).Any()),
        _ => Evidence<bool>.Absent("not an AT-SPI condition"),
    };

    /// <summary>AT-SPI state is two 32-bit words; bit n is AtspiStateType n.</summary>
    private static HashSet<string> StateNames(uint[] words)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var w = 0; w < words.Length; w++)
            for (var b = 0; b < 32; b++)
                if ((words[w] & (1u << b)) != 0 && AtspiNumbers.StateName((uint)(w * 32 + b)) is { } name) names.Add(name);
        return names;
    }

    private static string Short(string iface) => iface.StartsWith("org.a11y.atspi.", StringComparison.Ordinal) ? iface["org.a11y.atspi.".Length..] : iface;
}
