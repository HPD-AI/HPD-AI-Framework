using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace HPD.Agent.ToolHarness.Browser.Vocabulary;

/// <summary>A raw command of a protocol.</summary>
/// <param name="Owned">The harness uses it itself, or the page would stop: always refused.</param>
/// <param name="Scope">BiDi: what must be filled in or checked so that it stays in the conversation's own tabs (<c>contexts</c>,
/// <c>user_context</c>, <c>given</c>). Null on CDP, where the session says it, and for what must name a context anyway.</param>
internal sealed record RawCommand(string Method, AccessClass Access, bool Experimental, bool Deprecated, bool Owned, string? Scope, JsonElement Params, JsonElement? Limits);

/// <summary>Something wrong with a command, and the nearest names there are.</summary>
internal sealed record CommandProblem(Refusal Refusal, string Message, string[] Nearest);

/// <summary>
/// Every command of a protocol with its parameters, and the check of one before it is sent. Chrome ignores a misspelled parameter and
/// reports success, so nothing else would tell. The generated tables hold the same schema language for both protocols (see
/// CommandTables in eng/HPD-Agent.Browser.CodeGen). A domain is read when it is first asked for.
/// </summary>
internal sealed class CommandCatalog
{
    public static CommandCatalog Cdp { get; } = new(BrowserProtocol.Cdp, CdpCommands.Domains, CdpCommands.Domain, static () => CdpCommands.Types);
    public static CommandCatalog Bidi { get; } = new(BrowserProtocol.Bidi, BidiCommands.Domains, BidiCommands.Domain, static () => BidiCommands.Types);

    public static CommandCatalog For(BrowserProtocol protocol) => protocol == BrowserProtocol.Cdp ? Cdp : Bidi;

    private delegate ReadOnlySpan<byte> Table();
    private delegate ReadOnlySpan<byte> DomainTable(string domain);

    private readonly ConcurrentDictionary<string, Dictionary<string, RawCommand>> _read = new(StringComparer.Ordinal);
    private readonly DomainTable _domain;
    private readonly Lazy<JsonElement> _types;

    private CommandCatalog(BrowserProtocol protocol, string[] domains, DomainTable domain, Table types)
    {
        (Protocol, Domains, _domain) = (protocol, domains, domain);
        _types = new(() => Parse(types()));
    }

    public BrowserProtocol Protocol { get; }
    public IReadOnlyList<string> Domains { get; }

    public IEnumerable<RawCommand> In(string domain) => Domain(domain).Values;

    public RawCommand? Find(string method)
    {
        var dot = method.LastIndexOf('.');
        return dot > 0 && Domain(method[..dot]).TryGetValue(method[(dot + 1)..], out var found) ? found : null;
    }

    /// <summary>What is wrong with a command; empty when it may be sent, as far as the protocol and <paramref name="allowed"/> say.
    /// Whether it stays in the conversation's tabs (<see cref="RawCommand.Scope"/>) is for the caller, who knows them.</summary>
    public IReadOnlyList<CommandProblem> Check(string method, JsonElement parameters, Func<AccessClass, bool> allowed)
    {
        if (Find(method) is not { } command)
        {
            var other = For(Protocol == BrowserProtocol.Cdp ? BrowserProtocol.Bidi : BrowserProtocol.Cdp);
            if (other.Find(method) is not null)
                return [new(Refusal.WrongProtocol, $"{method} is a command of {Name(other.Protocol)}. This browser speaks {Name(Protocol)}.", [])];
            var dot = method.LastIndexOf('.');
            var domain = dot > 0 && Domain(method[..dot]).Count > 0 ? method[..dot] : null;
            var near = domain is null ? Nearest(dot > 0 ? method[..dot] : method, Domains) : Nearest(method, In(domain).Select(c => c.Method));
            return [new(Refusal.UnknownCommand, domain is null ? $"{Name(Protocol)} has no command {method}." : $"{domain} has no command {method[(dot + 1)..]}.", near)];
        }
        if (command.Owned) return [new(Refusal.PolicyDenied, $"The harness uses {method} itself.", [])];
        if (!allowed(command.Access)) return [new(Refusal.PolicyDenied, $"{method} needs access to {command.Access.Token()}, which is not allowed.", [])];
        if (parameters.ValueKind != JsonValueKind.Object) return [new(Refusal.UnknownParameter, $"{method}: its parameters are an object.", [])];
        if (command.Limits is { } limits)
            foreach (var limit in limits.EnumerateObject())
                if (parameters.TryGetProperty(limit.Name, out var given) && given.ValueKind is not (JsonValueKind.False or JsonValueKind.Null) && !allowed(Access(limit.Value.GetString()!)))
                    return [new(Refusal.PolicyDenied, $"{method} with {limit.Name} needs access to {limit.Value.GetString()}, which is not allowed.", [])];
        return CheckForm(command, parameters);
    }

    /// <summary>Whether the parameters are those of the command, whoever sends it.</summary>
    public IReadOnlyList<CommandProblem> CheckForm(RawCommand command, JsonElement parameters)
    {
        var problems = new List<CommandProblem>();
        Match(command.Params, parameters, command.Method, problems);
        return problems;
    }

    private static string Name(BrowserProtocol protocol) => protocol == BrowserProtocol.Cdp ? "CDP" : "WebDriver BiDi";

    private Dictionary<string, RawCommand> Domain(string domain) => _read.TryGetValue(domain, out var read) ? read : Read(domain);

    private Dictionary<string, RawCommand> Read(string domain)
    {
        var table = _domain(domain);
        if (table.IsEmpty) return [];                 // not kept: the name came from a model
        var commands = new Dictionary<string, RawCommand>(StringComparer.Ordinal);
        foreach (var c in Parse(table).EnumerateObject())
        {
            bool Flag(string name) => c.Value.TryGetProperty(name, out _);
            commands.Add(c.Name, new($"{domain}.{c.Name}", Access(c.Value.GetProperty("access").GetString()!), Flag("experimental"), Flag("deprecated"), Flag("owned"),
                c.Value.TryGetProperty("scope", out var scope) ? scope.GetString() : null, c.Value.GetProperty("params"),
                c.Value.TryGetProperty("limits", out var limits) ? limits : null));
        }
        return _read.GetOrAdd(domain, commands);
    }

    private static JsonElement Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        return JsonElement.ParseValue(ref reader);
    }

    private static AccessClass Access(string token) => Enum.GetValues<AccessClass>().First(c => c.Token() == token);

    // ------------------------------------------------------------------ a value against its schema

    private void Match(JsonElement schema, JsonElement value, string at, List<CommandProblem> problems)
    {
        void Wrong(string what, params string[] nearest) => problems.Add(new(Refusal.UnknownParameter, $"{at} {what}", nearest));

        if (schema.ValueKind == JsonValueKind.String)
        {
            var fits = schema.GetString() switch
            {
                "any" => true,
                "string" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "null" => value.ValueKind == JsonValueKind.Null,
                "number" => value.ValueKind == JsonValueKind.Number,
                "integer" => IsWhole(value),
                var other => throw new InvalidOperationException($"The command tables have a type '{other}'."),
            };
            if (!fits) Wrong($"is not {(schema.GetString() == "integer" ? "a whole number" : $"a {schema.GetString()}")}.");
        }
        else if (schema.TryGetProperty("ref", out var name)) Match(_types.Value.GetProperty(name.GetString()!), value, at, problems);
        else if (schema.TryGetProperty("enum", out var texts))
        {
            if (value.ValueKind != JsonValueKind.String || !texts.EnumerateArray().Any(t => t.ValueEquals(value.GetString())))
                Wrong($"is one of {string.Join(", ", texts.EnumerateArray().Select(t => t.GetString()))}.");
        }
        else if (schema.TryGetProperty("const", out var constant))
        {
            if (!JsonElement.DeepEquals(constant, value)) Wrong($"is {constant.GetRawText()}.");
        }
        else if (schema.TryGetProperty("range", out var range))
        {
            if (value.ValueKind != JsonValueKind.Number || (schema.TryGetProperty("whole", out _) && !IsWhole(value))
                || (range[0].ValueKind == JsonValueKind.Number && value.GetDouble() < range[0].GetDouble()) || (range[1].ValueKind == JsonValueKind.Number && value.GetDouble() > range[1].GetDouble()))
                Wrong($"is a {(schema.TryGetProperty("whole", out _) ? "whole " : "")}number{(range[1].ValueKind == JsonValueKind.Number ? string.Create(CultureInfo.InvariantCulture, $" from {range[0].GetRawText()} to {range[1].GetRawText()}") : $", {range[0].GetRawText()} or more")}.");
        }
        else if (schema.TryGetProperty("list", out var of))
        {
            if (value.ValueKind != JsonValueKind.Array) { Wrong("is a list."); return; }
            if (schema.TryGetProperty("filled", out _) && value.GetArrayLength() == 0) Wrong("is a list with at least one item.");
            var i = 0;
            foreach (var item in value.EnumerateArray()) Match(of, item, $"{at}[{i++}]", problems);
        }
        else if (schema.TryGetProperty("tuple", out var each))
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != each.GetArrayLength()) { Wrong($"is a list of {each.GetArrayLength()}."); return; }
            for (var i = 0; i < each.GetArrayLength(); i++) Match(each[i], value[i], $"{at}[{i}]", problems);
        }
        else if (schema.TryGetProperty("fields", out var fields))
        {
            if (value.ValueKind != JsonValueKind.Object) { Wrong("is an object."); return; }
            foreach (var f in fields.EnumerateObject())
            {
                var optional = f.Name.EndsWith('?');
                var field = optional ? f.Name[..^1] : f.Name;
                if (value.TryGetProperty(field, out var given)) Match(f.Value, given, $"{at}.{field}", problems);
                else if (!optional) Wrong($"needs {field}.");
            }
            if (schema.TryGetProperty("open", out _)) return;
            foreach (var p in value.EnumerateObject())
                if (!fields.TryGetProperty(p.Name, out _) && !fields.TryGetProperty(p.Name + "?", out _))
                {
                    var known = fields.EnumerateObject().Select(f => f.Name.TrimEnd('?')).ToArray();
                    Wrong(known.Length == 0 ? $"takes nothing, and was given {p.Name}." : $"has no {p.Name}. It has {string.Join(", ", known)}.", Nearest(p.Name, known));
                }
        }
        else
        {
            // One of several: the one with the least wrong says what is.
            List<CommandProblem>? least = null;
            foreach (var option in schema.GetProperty("any").EnumerateArray())
            {
                var wrong = new List<CommandProblem>();
                Match(option, value, at, wrong);
                if (wrong.Count == 0) return;
                if (least is null || Weight(wrong) < Weight(least)) least = wrong;
            }
            problems.AddRange(least!);
        }

        // What is wrong further in came closer than what does not fit at all.
        static int Weight(List<CommandProblem> wrong) => wrong.Count * 1000 - wrong.Max(w => w.Message.TakeWhile(c => c != ' ').Count());
        static bool IsWhole(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _);
    }

    internal static string[] Nearest(string word, IEnumerable<string> names) =>
        [.. names.Select(n => (Name: n, Distance: Distance(word.ToLowerInvariant(), n.ToLowerInvariant())))
            .Where(n => n.Distance <= Math.Max(2, word.Length / 3)).OrderBy(n => n.Distance).ThenBy(n => n.Name, StringComparer.Ordinal).Take(3).Select(n => n.Name)];

    private static int Distance(string a, string b)
    {
        if (a.Length > 100) return int.MaxValue;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
                (corner, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[^1];
    }
}
