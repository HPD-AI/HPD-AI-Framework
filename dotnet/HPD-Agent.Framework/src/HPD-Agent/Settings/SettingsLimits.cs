using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>The <see cref="Combine.Limit"/> rules the generator names: each returns the lesser of the lower and the higher layer's value.</summary>
public static class SettingsLimits
{
    /// <summary>A permission stays on only when both layers leave it on.</summary>
    public static bool? Boolean(bool? lower, bool? higher, string path) => lower is null ? higher : higher is null ? lower : lower & higher;

    /// <summary>The stricter of two values of an enum declared from loosest to strictest.</summary>
    public static E? Enum<E>(E? lower, E? higher, string path) where E : struct, Enum =>
        lower is null ? higher : higher is null || Comparer<E>.Default.Compare(lower.Value, higher.Value) > 0 ? lower : higher;

    /// <summary>The services both layers name.</summary>
    public static AgentServiceNames? Services(AgentServiceNames? lower, AgentServiceNames? higher, string path) =>
        lower is null ? higher : higher is null ? lower : lower.LimitTo(higher);

    /// <summary>For each folder, the lesser access.</summary>
    public static AgentFileAccess? Files(AgentFileAccess? lower, AgentFileAccess? higher, string path) =>
        lower is null ? higher : higher is null ? lower : lower.LimitTo(higher);

    /// <summary>A higher layer can take the desktop away; choosing one is the definition's to do.</summary>
    public static AgentDesktopChoice? Desktop(AgentDesktopChoice? lower, AgentDesktopChoice? higher, string path)
    {
        if (higher is null || higher == lower) return lower;
        if (higher.Value.Name is not null)
            throw Settings.Error("override_narrow_violation", path, $"{path} can only be false for a run; the agent's definition chooses which one it uses.");
        return higher;
    }
}
