namespace HPD.Agent;

/// <summary>How a run layer's value for a member is combined with the value beneath it.</summary>
public enum Combine
{
    /// <summary>The higher layer's value replaces the lower one.</summary>
    Replace,
    /// <summary>The higher layer keeps every lower item and may only add (deny lists; non-nullable enums ordered loosest to strictest).</summary>
    Narrow,
    /// <summary>
    /// Every higher item must already be in the lower layer (allow lists). A list no lower layer set is unrestricted: the higher list is
    /// accepted as it is and bounds the layers above it. A list that was set empty allows nothing.
    /// </summary>
    Subset,
    /// <summary>
    /// The higher layer's value is the most the lower one may keep: the result is the lesser of the two, and asking for more changes nothing.
    /// For nullable permissions (booleans, enums ordered loosest to strictest, and the agent's environment access). Null sets no limit.
    /// </summary>
    Limit,
}

/// <summary>
/// Marks a <c>sealed partial record</c> as one settings type used for the definition and for a run. The generator writes the
/// presence-tracking property bodies and the <see cref="ISettings{TSelf}.Members"/> table.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nested groups.</b> A member whose type is itself an <c>[AgentConfig]</c> record (<c>public partial VoiceTurnSettings Turn { get; init; } = new();</c>)
/// is a nested settings group. A group is layered member by member with the nested record's own <see cref="Combine"/> rules, so a run can change
/// one member of a group without replacing it. It has no attribute of its own: it is run-settable when any member inside it carries
/// <see cref="RunConfigAttribute"/>, and a run that sets a definition-only member inside it is refused with the full path. A reset pointer names
/// a member at any depth (<c>/voice/turn/completeSilence</c>) or a whole group (<c>/voice/turn</c>), which returns to the definition's value.
/// Strict-reader errors carry the full nested path (<c>voice.turn.bogus</c>). The <see cref="Section"/> of a nested record is not used; the
/// parent's path is. A group is never null and has no presence of its own: it counts as set when any member inside it is set.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AgentConfigAttribute : Attribute
{
    /// <summary>
    /// Gets or sets the wire name of the section this record is read from (for example <c>toolOutputs</c>). Strict-reader errors use it as the
    /// root of their path, so an unknown member reports <c>toolOutputs.enable</c> and not a generic root. Defaults to <c>settings</c>.
    /// </summary>
    public string? Section { get; set; }

    /// <summary>
    /// Gets or sets whether this record is a section of the agent definition and of every run, declared in a library outside core. The library's
    /// source generator then writes <c>config.Browser</c> and <c>config.WithBrowser(...)</c> on <see cref="AgentConfig"/> (and the same on
    /// <see cref="AgentRunConfig"/> when a member carries <see cref="RunConfigAttribute"/>) and registers the section, so JSON such as
    /// <c>{ "browser": { "headless": true } }</c> is read and written beside the core sections. Requires <see cref="Section"/>, a camelCase name unique
    /// across every loaded library. Leave it false for a record a harness or middleware takes as its configuration, and for nested groups.
    /// </summary>
    public bool AgentSection { get; set; }
}

/// <summary>Marks a member of an <see cref="AgentConfigAttribute"/> record that a run may change. A member without it is definition-only.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class RunConfigAttribute : Attribute
{
    /// <summary>Creates the attribute with the rule that combines a run's value with the value beneath it.</summary>
    public RunConfigAttribute(Combine combine = Combine.Replace) => Combine = combine;

    /// <summary>Gets the combine rule.</summary>
    public Combine Combine { get; }

    /// <summary>
    /// Gets or sets whether only code may set the member for a run. A run configuration that arrives as a document (over the web API, for
    /// example) and names it is refused, because whoever sends one must not decide it.
    /// </summary>
    public bool CodeOnly { get; set; }
}

/// <summary>
/// Marks a <c>sealed partial record</c> with ordinary <c>{ get; init; }</c> properties as a whole value that an <see cref="AgentConfigAttribute"/>
/// member may hold (for example a record of limits). A run that sets the member replaces the entire nested record; nothing inside it
/// is layered, reset or checked for run-settability. The generator writes the table the strict JSON reader and the schema walk, so
/// the nested record reads camel-case members strictly and reports unknown members with their full path. Equality is the record's own.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SettingsValueAttribute : Attribute
{
}

/// <summary>
/// Marks a <c>sealed record</c> an <see cref="AgentConfigAttribute"/> member may hold as a whole value that System.Text.Json reads and writes
/// (polymorphic or deeply nested records the strict member reader cannot walk, such as an automatic compaction policy). A run that sets the
/// member replaces the value as a unit; nothing inside it is layered or reset. The type must be registered in the agent configuration JSON
/// context.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SettingsJsonAttribute : Attribute
{
}

/// <summary>
/// Lets an <see cref="AgentConfigAttribute"/> record take part in layering beyond member-by-member combination. When a record that implements it is
/// the higher layer, <see cref="Settings.Layer{T}"/> asks it first: a non-null result is the layered value (for example "a run that names a
/// different provider starts the family fresh"), and the record may throw to refuse a layering that would move credentials. Null continues
/// with the member-by-member rules.
/// </summary>
public interface ISettingsLayering<TSelf> where TSelf : class, ISettings<TSelf>
{
    /// <summary>Returns the layered value that replaces member-by-member combination, or null to combine member by member.</summary>
    /// <param name="lower">The value beneath this one.</param>
    /// <param name="path">The path used in errors.</param>
    TSelf? LayerOver(TSelf lower, string path);
}
