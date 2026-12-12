namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>A mode's <c>--name value</c> options.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, List<string>> _values;

    private Options(Dictionary<string, List<string>> values) => _values = values;

    /// <summary>Reads <paramref name="args"/>; any option not in <paramref name="allowed"/> is an error.</summary>
    public static Options Parse(string[] args, params string[] allowed)
    {
        var known = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
                throw new OptionException($"Unexpected argument: {arg}");
            var name = arg[2..];
            if (!known.Contains(name))
                throw new OptionException($"Unknown option: --{name}");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new OptionException($"Option --{name} needs a value.");
            if (!values.TryGetValue(name, out var list))
                values[name] = list = [];
            list.Add(args[++i]);
        }

        return new Options(values);
    }

    /// <summary>The last value given for <paramref name="name"/>.</summary>
    public string? Get(string name)
        => _values.TryGetValue(name, out var values) && values[^1] is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>Every value given for <paramref name="name"/>, in order; for an option that can repeat.</summary>
    public IReadOnlyList<string> GetAll(string name) => _values.TryGetValue(name, out var values) ? values : [];

    public string Get(string name, string fallback) => Get(name) ?? fallback;
}

internal sealed class OptionException(string message) : ArgumentException(message);
