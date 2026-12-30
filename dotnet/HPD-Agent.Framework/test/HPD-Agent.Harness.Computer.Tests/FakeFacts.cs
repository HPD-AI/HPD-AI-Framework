using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// Native facts given as a table. A condition not listed reads as Absent, or as
/// Unknown when <see cref="UnknownByDefault"/> is set; <see cref="Unknown"/> lists
/// names that read as Unknown.
/// </summary>
internal sealed class FakeFacts(string? nativeRole, string? subrole = null, Role? parent = null) : INativeFacts
{
    public string? NativeRole { get; } = nativeRole;
    public string? NativeSubrole { get; } = subrole;
    public Role? ParentRole { get; } = parent;

    public HashSet<string> True { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);
    public bool Named { get; init; }
    public bool UnknownByDefault { get; init; }

    public FakeFacts With(params string[] names) { foreach (var n in names) True.Add(n); return this; }
    public FakeFacts WithValue(string name, string value) { Values[name] = value; return this; }
    public FakeFacts WithUnknown(params string[] names) { foreach (var n in names) Unknown.Add(n); return this; }

    public Evidence<bool> Test(NativeCondition c)
    {
        if (Unknown.Contains(c.Name)) return Evidence<bool>.Unknown("test");
        return c.Kind switch
        {
            ConditionKind.Named => Evidence<bool>.Known(Named),
            ConditionKind.PropertyEquals or ConditionKind.AttributeEquals =>
                Values.TryGetValue(c.Name, out var v) ? Evidence<bool>.Known(string.Equals(v, c.Value, StringComparison.OrdinalIgnoreCase))
                : UnknownByDefault ? Evidence<bool>.Unknown() : Evidence<bool>.Absent(),
            ConditionKind.PropertyHasBit =>
                Values.TryGetValue(c.Name, out var bits) ? Evidence<bool>.Known((long.Parse(bits, System.Globalization.CultureInfo.InvariantCulture) & long.Parse(c.Value!, System.Globalization.CultureInfo.InvariantCulture)) != 0)
                : UnknownByDefault ? Evidence<bool>.Unknown() : Evidence<bool>.Absent(),
            ConditionKind.PropertyIn =>
                Values.TryGetValue(c.Name, out var e) ? Evidence<bool>.Known(c.Value!.Split('|').Contains(e, StringComparer.Ordinal))
                : UnknownByDefault ? Evidence<bool>.Unknown() : Evidence<bool>.Absent(),
            _ => True.Contains(c.Name) ? Evidence.True : UnknownByDefault ? Evidence<bool>.Unknown() : Evidence.False,
        };
    }
}
