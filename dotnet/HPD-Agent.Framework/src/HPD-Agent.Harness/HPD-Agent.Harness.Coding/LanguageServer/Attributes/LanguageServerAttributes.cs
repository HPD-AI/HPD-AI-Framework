namespace HPDOS.ToolHarnesses.Middleware;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HpdLanguageServerAttribute(string id) : Attribute
{
    public string Id => id;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerExtensionsAttribute(params string[] extensions) : Attribute
{
    public IReadOnlyList<string> Extensions => extensions;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerLanguageIdsAttribute(params string[] extensionLanguageIdPairs) : Attribute
{
    public IReadOnlyList<string> ExtensionLanguageIdPairs => extensionLanguageIdPairs;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerRootMarkersAttribute(params string[] markers) : Attribute
{
    public IReadOnlyList<string> Markers => markers;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerExcludeRootMarkersAttribute(params string[] markers) : Attribute
{
    public IReadOnlyList<string> Markers => markers;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerExecutableAttribute(string executable) : Attribute
{
    public string Executable => executable;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerArgumentsAttribute(params string[] arguments) : Attribute
{
    public IReadOnlyList<string> Arguments => arguments;
}

/// <summary>What the server is told when it asks for its settings: a JSON object by section. A section the developer configured is used instead.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerSettingsAttribute(string json) : Attribute
{
    public string Json => json;
}

/// <summary>What the harness has to know about how the server works.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerTraitsAttribute(LanguageServerTraits traits) : Attribute
{
    public LanguageServerTraits Traits => traits;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerExperimentalAttribute : Attribute
{
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LanguageServerDisabledByDefaultAttribute : Attribute
{
}
