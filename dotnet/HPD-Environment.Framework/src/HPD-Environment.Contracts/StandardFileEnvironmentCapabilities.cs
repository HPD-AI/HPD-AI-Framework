namespace HPD.Environment.Contracts;

/// <summary>
/// Stable capability identifiers reported by providers that expose portable
/// file operations.
/// </summary>
public static class StandardFileEnvironmentCapabilities
{
    /// <summary>Common prefix for portable workspace capability identifiers.</summary>
    public const string Prefix = "hpd.environment.files.";

    /// <summary>Read access through logical paths.</summary>
    public static CapabilityId Read { get; } =
        new("hpd.environment.files.read");

    /// <summary>Text and binary mutation support.</summary>
    public static CapabilityId Write { get; } =
        new("hpd.environment.files.write");

    /// <summary>File and directory deletion support.</summary>
    public static CapabilityId Delete { get; } =
        new("hpd.environment.files.delete");

    /// <summary>Bounded directory enumeration.</summary>
    public static CapabilityId List { get; } =
        new("hpd.environment.files.list");

    /// <summary>Root-scoped text search.</summary>
    public static CapabilityId Search { get; } =
        new("hpd.environment.files.search");

    /// <summary>Bounded binary content reads.</summary>
    public static CapabilityId Binary { get; } =
        new("hpd.environment.files.binary");

    /// <summary>Create-only and expected-version mutation checks.</summary>
    public static CapabilityId ConditionalWrite { get; } =
        new("hpd.environment.files.conditional-write");

    /// <summary>Mapping between logical and execution paths.</summary>
    public static CapabilityId PathMapping { get; } =
        new("hpd.environment.files.path-mapping");

    /// <summary>Provider-reported path case sensitivity.</summary>
    public static CapabilityId CaseSensitivity { get; } =
        new("hpd.environment.files.case-sensitivity");

    /// <summary>Provider-enforced symbolic-link handling.</summary>
    public static CapabilityId SymlinkControl { get; } =
        new("hpd.environment.files.symlink-control");

    /// <summary>Gets the capabilities required for one request.</summary>
    public static IReadOnlyList<CapabilityId> RequiredFor(
        AccessMode access,
        bool includeSearch = true)
    {
        List<CapabilityId> required =
        [
            Read,
            List,
            Binary,
            PathMapping,
            CaseSensitivity,
            SymlinkControl,
        ];
        if (access is not AccessMode.ReadOnly)
        {
            required.Add(Write);
            required.Add(Delete);
            required.Add(ConditionalWrite);
        }
        if (includeSearch)
        {
            required.Add(Search);
        }
        return required;
    }
}
