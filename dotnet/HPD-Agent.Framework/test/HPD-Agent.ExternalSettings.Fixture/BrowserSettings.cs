using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Agent;

namespace HPD.Agent.ExternalSettings.Fixture;

/// <summary>Settings of a browser capability, declared in a library outside core.</summary>
[AgentConfig(Section = "browser", AgentSection = true)]
[JsonConverter(typeof(SettingsJsonConverter<BrowserSettings>))]
public sealed partial record BrowserSettings
{
    /// <summary>Gets whether the browser runs without a window.</summary>
    [RunConfig(Combine.Replace)] public partial bool Headless { get; init; }

    /// <summary>Gets the most seconds a page may take to load; unset means no limit.</summary>
    [RunConfig(Combine.Replace)] public partial int? PageTimeoutSeconds { get; init; }

    /// <summary>Gets hosts the browser may never open. A run can only add to this list.</summary>
    [RunConfig(Combine.Narrow)] public partial ImmutableArray<string> BlockedHosts { get; init; }

    /// <summary>Gets the schemes a page may use. A run can only keep or drop schemes it already allows.</summary>
    [RunConfig(Combine.Subset)] public partial ImmutableArray<string> AllowedSchemes { get; init; }

    /// <summary>Gets the viewport width. Fixed by the agent definition; a run cannot change it.</summary>
    public partial int ViewportWidth { get; init; } = 1280;

    /// <summary>Gets a code-supplied factory for the driver; it has no wire form and only the definition sets it.</summary>
    [ProcessLocal] public partial object? DriverFactory { get; init; }

    /// <summary>Gets a code-supplied hook run when a page loads; a run may set it, and it has no wire form.</summary>
    [RunConfig(Combine.Replace), ProcessLocal] public partial object? PageHook { get; init; }
}

/// <summary>A section no run may change: it has no <see cref="RunConfigAttribute"/> member.</summary>
[AgentConfig(Section = "storage", AgentSection = true)]
public sealed partial record StorageSettings
{
    /// <summary>Gets the folder downloads are written to.</summary>
    public partial string Folder { get; init; } = "downloads";
}
