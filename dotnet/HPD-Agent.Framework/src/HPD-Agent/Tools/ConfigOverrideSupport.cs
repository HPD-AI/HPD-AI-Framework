using System.Collections.Immutable;
using System.ComponentModel;

namespace HPD.Agent;

/// <summary>Runtime helpers called by generated <c>XxxOverrides</c> types.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ConfigOverrideSupport
{
    /// <summary>Splits an RFC 6901 pointer into its segments; the root pointer and malformed pointers are refused.</summary>
    public static string[] Pointer(string? pointer, string path)
    {
        if (string.IsNullOrEmpty(pointer))
            throw Error("override_reset_invalid", path + ".resets", $"{path}.resets: the root pointer is not a valid reset; name a member.");
        if (pointer[0] != '/')
            throw Error("override_reset_invalid", path + ".resets", $"{path}.resets: '{pointer}' is not an RFC 6901 pointer.");
        var parts = pointer[1..].Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(part, "~(?![01])"))
                throw Error("override_reset_invalid", path + ".resets", $"{path}.resets: '{pointer}' is not a valid non-root RFC 6901 pointer.");
            parts[i] = part.Replace("~1", "/").Replace("~0", "~");
        }
        return parts;
    }

    public static bool HasReset(ImmutableArray<string> resets, string pointer) => !resets.IsDefaultOrEmpty && resets.Contains(pointer);

    /// <summary>Returns the pointers of <paramref name="lower"/> followed by those of <paramref name="higher"/> it does not repeat.</summary>
    public static ImmutableArray<string> MergeResets(ImmutableArray<string> lower, ImmutableArray<string> higher)
    {
        var result = ImmutableArray.CreateBuilder<string>();
        foreach (var pointer in lower.IsDefault ? [] : lower) if (!result.Contains(pointer)) result.Add(pointer);
        foreach (var pointer in higher.IsDefault ? [] : higher) if (!result.Contains(pointer)) result.Add(pointer);
        return result.ToImmutable();
    }

    public static ImmutableArray<T> Items<T>(ImmutableArray<T> value) => value.IsDefault ? ImmutableArray<T>.Empty : value;

    public static ImmutableArray<T> AppendArray<T>(ImmutableArray<T> lower, ImmutableArray<T> higher) => Items(lower).AddRange(Items(higher));

    /// <summary>Joins two strings with a newline; a missing or empty side contributes nothing.</summary>
    public static string? AppendString(string? lower, string? higher) =>
        string.IsNullOrEmpty(lower) ? higher : string.IsNullOrEmpty(higher) ? lower : lower + "\n" + higher;

    /// <summary>Returns <paramref name="higher"/> when it keeps every item of <paramref name="lower"/>.</summary>
    public static ImmutableArray<T> Narrow<T>(ImmutableArray<T> lower, ImmutableArray<T> higher, string path, string lowerLayer, string higherLayer)
    {
        higher = Items(higher);
        foreach (var item in Items(lower))
            if (!higher.Contains(item))
                throw Error("override_narrow_violation", path, $"{path} would drop \"{item}\" set by {lowerLayer}; {higherLayer} must keep it.");
        return higher;
    }

    /// <summary>Returns <paramref name="higher"/> when every item is in <paramref name="lower"/>.</summary>
    public static ImmutableArray<T> Subset<T>(ImmutableArray<T> lower, ImmutableArray<T> higher, string path, string lowerLayer, string higherLayer)
    {
        lower = Items(lower);
        foreach (var item in Items(higher))
            if (!lower.Contains(item))
                throw Error("override_subset_violation", path, $"{path} would add \"{item}\", which {lowerLayer} does not allow; {higherLayer} cannot add it.");
        return Items(higher);
    }

    public static AgentRunConfigurationException Error(string code, string path, string message) => new(code, path, message);
}
