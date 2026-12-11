namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>A mode's <c>--name value</c> options.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string> _values;

    private Options(Dictionary<string, string> values) => _values = values;

    /// <summary>Reads <paramref name="args"/>; any option not in <paramref name="allowed"/> is an error.</summary>
    public static Options Parse(string[] args, params string[] allowed)
    {
        var known = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            values[name] = args[++i];
        }

        return new Options(values);
    }

    public string? Get(string name) => _values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public string Get(string name, string fallback) => Get(name) ?? fallback;
}

internal sealed class OptionException(string message) : ArgumentException(message);
