using HPD.Agent.ToolHarness.Coding.Debugging;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Attributes;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HpdDebugAdapterAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterLanguagesAttribute(params string[] languages) : Attribute
{
    public IReadOnlyList<string> Languages { get; } = languages;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterFileExtensionsAttribute(params string[] extensions) : Attribute
{
    public IReadOnlyList<string> Extensions { get; } = extensions;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterRootMarkersAttribute(params string[] markers) : Attribute
{
    public IReadOnlyList<string> Markers { get; } = markers;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterTargetKindsAttribute(DebugTargetKind targetKinds) : Attribute
{
    public DebugTargetKind TargetKinds { get; } = targetKinds;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterProgramKindsAttribute(DebugAdapterProgramKind programKinds) : Attribute
{
    public DebugAdapterProgramKind ProgramKinds { get; } = programKinds;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterFactoryAttribute(Type factoryType) : Attribute
{
    public Type FactoryType { get; } = factoryType;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class DebugAdapterCommandHintAttribute(string command) : Attribute
{
    public string Command { get; } = command;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterArgumentHintsAttribute(params string[] arguments) : Attribute
{
    public IReadOnlyList<string> Arguments { get; } = arguments;
}

/// <summary>
/// The debugger listens on a port. Without this it speaks over its input and output. It is refused where other programs of the machine could connect.
/// </summary>
/// <param name="relay">What connects to it, where it runs.</param>
/// <param name="arguments">The arguments, after the others, that make it listen only for this machine and on a free port.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterPortAttribute(DebugPortRelay relay, params string[] arguments) : Attribute
{
    public DebugPortRelay Relay { get; } = relay;
    public IReadOnlyList<string> Arguments { get; } = arguments;
}

/// <summary>What the debugger needs from the place it runs in.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterNeedsAttribute(DebugAdapterNeeds needs) : Attribute
{
    public DebugAdapterNeeds Needs { get; } = needs;
}

/// <summary>The arguments that show the debugger is there and starts; <c>--version</c> without this.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterProbeAttribute(params string[] arguments) : Attribute
{
    public IReadOnlyList<string> Arguments { get; } = arguments;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterPriorityAttribute(int priority) : Attribute
{
    public int Priority { get; } = priority;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterExperimentalAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DebugAdapterDisabledByDefaultAttribute : Attribute;
