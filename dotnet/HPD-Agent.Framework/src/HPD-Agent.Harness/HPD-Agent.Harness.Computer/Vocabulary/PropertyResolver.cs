using System.Collections.Concurrent;
using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// Reads a canonical property through the generated per-OS sources: the first source whose gate
/// holds and that answers a non-empty value wins. An unreadable source makes the result Unknown
/// unless a later one answers; a gate that cannot be read is skipped the same way. A property the
/// OS does not expose is Absent, and a <c>secure: never_read</c> property is never read for a
/// secure element. Backends supply only "read this one source".
/// </summary>
internal static class PropertyResolver
{
    private static readonly ConcurrentDictionary<(AccessibilityPlatform, Property), PropertySource[]> ByProperty = new();

    /// <summary>The generated sources of one property, picked from the table once.</summary>
    internal static PropertySource[] Sources(AccessibilityPlatform platform, Property property) =>
        ByProperty.GetOrAdd((platform, property), static k => [.. NativePropertySources.For(k.Item1, k.Item2)]);

    public static async ValueTask<Evidence<string>> ResolveAsync(
        AccessibilityPlatform platform,
        Property property,
        INativeFacts facts,
        bool secure,
        Func<PropertySource, ValueTask<Evidence<string>>> read)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(read);
        if (secure && PropertyInfo.NeverReadWhenSecure(property)) return Evidence<string>.Absent("secure: never read");
        var sources = Sources(platform, property);
        if (sources.Length == 0) return Evidence<string>.Absent($"{PropertyInfo.Token(property)} is not exposed on {platform}");

        string? unknown = null;
        var sawEmpty = false;
        foreach (var source in sources)
        {
            if (source.NotNativeRoles is { } except && facts.NativeRole is { } native && except.Contains(native, StringComparer.Ordinal)) continue;
            if (source.Gate is { } gate)
            {
                var open = Condition.Evaluate(gate, facts);
                if (open.IsUnknown) { unknown ??= $"gate {gate.Name} unreadable"; continue; }
                if (!open.IsTrue()) continue;
            }
            var e = await read(source).ConfigureAwait(false);
            if (e.IsKnown)
            {
                if (!string.IsNullOrEmpty(e.Value)) return e;
                sawEmpty = true;
            }
            else if (e.IsUnknown) unknown ??= e.Reason ?? "unreadable";
        }
        if (unknown is not null) return Evidence<string>.Unknown(unknown);
        return sawEmpty ? Evidence<string>.Known("") : Evidence<string>.Absent("no source answered");
    }

    /// <summary>The same resolution over a synchronous reader (values a backend already holds).</summary>
    public static Evidence<string> Resolve(AccessibilityPlatform platform, Property property, INativeFacts facts, bool secure, Func<PropertySource, Evidence<string>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return ResolveAsync(platform, property, facts, secure, s => ValueTask.FromResult(read(s))).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Reads several properties; each independently (one Unknown does not spoil the others).</summary>
    public static async ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ResolveAllAsync(
        AccessibilityPlatform platform,
        IEnumerable<Property> properties,
        INativeFacts facts,
        bool secure,
        Func<PropertySource, ValueTask<Evidence<string>>> read)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var result = new Dictionary<Property, Evidence<string>>();
        foreach (var p in properties.Distinct())
            result[p] = await ResolveAsync(platform, p, facts, secure, read).ConfigureAwait(false);
        return result;
    }
}

/// <summary>The invariant text forms of property types (spec <c>properties.*.type</c>).</summary>
internal static class PropertyFormat
{
    /// <summary>Whether an app wrote that number: memory nobody wrote reads as one too small to be meant.</summary>
    public static bool IsNumber(double value) => double.IsFinite(value) && !double.IsSubnormal(value);

    public static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string Integer(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Rect(Rect r) => string.Join(',', Number(r.X), Number(r.Y), Number(r.Width), Number(r.Height));

    public static string Range(double min, double max) => $"{Number(min)}..{Number(max)}";
}
