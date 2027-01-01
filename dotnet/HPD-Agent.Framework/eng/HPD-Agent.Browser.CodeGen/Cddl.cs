using System.Globalization;
using System.Text.RegularExpressions;

namespace HPD.Agent.Browser.CodeGen;

/// <summary>A CDDL type: as much of RFC 8610 as the WebDriver BiDi specifications use.</summary>
internal abstract record CddlType
{
    internal sealed record Or(IReadOnlyList<CddlType> Options) : CddlType;
    internal sealed record Text(string Value) : CddlType;
    internal sealed record Number(double Value, string Raw) : CddlType;
    internal sealed record Range(CddlType Low, CddlType High) : CddlType;
    internal sealed record AtLeast(CddlType Of, CddlType Low) : CddlType;
    internal sealed record Ref(string Name) : CddlType;
    /// <summary><c>{ }</c>, <c>[ ]</c> or <c>( )</c>: one list of entries for each choice.</summary>
    internal sealed record Group(char Open, IReadOnlyList<IReadOnlyList<Entry>> Choices) : CddlType;
    /// <summary>A member. <c>Key</c> null: a type or group by itself. <c>"*"</c>: any key.</summary>
    internal sealed record Entry(char Occurs, string? Key, CddlType Type);
}

internal sealed partial class CddlRules
{
    public const string AnyKey = "*";
    private readonly List<string> _tokens = [];
    private int _at;
    public Dictionary<string, CddlType> Rules { get; } = new(StringComparer.Ordinal);

    [GeneratedRegex("""\G\s*(?:;[^\n]*(?:\n|$)\s*)*("(?:[^"\\]|\\.)*"|//=|/=|//|=>|\.\.\.|\.\.|\.(?:default|ge|gt|le|lt)\b|-?\d+\.\d+|-?\d+|[A-Za-z_@$][\w@$-]*(?:\.[A-Za-z_][\w-]*)*|[={}()\[\]/,:?*+~])""")]
    private static partial Regex Token();

    /// <summary>Adds a file's rules. A rule that is there already is kept: a module repeats what it borrows from BiDi.</summary>
    public void Add(string text, string file)
    {
        _tokens.Clear(); _at = 0;
        for (var i = 0; i < text.Length;)
        {
            var m = Token().Match(text, i);
            if (!m.Success)
            {
                if (text[i..].Split('\n').All(l => l.Trim() is "" or [';', ..])) break;
                throw new InvalidOperationException($"{file}: CDDL not understood at '{text.Substring(i, Math.Min(60, text.Length - i))}'.");
            }
            _tokens.Add(m.Groups[1].Value);
            i = m.Index + m.Length;
        }
        var before = new HashSet<string>(Rules.Keys, StringComparer.Ordinal);
        while (_at < _tokens.Count)
        {
            var name = Next();
            var how = Next();
            if (how is not ("=" or "/=" or "//=")) throw new InvalidOperationException($"{file}: '{name}' is followed by '{how}'.");
            var type = Choice();
            if (how != "=" && Rules.TryGetValue(name, out var old)) Rules[name] = new CddlType.Or([old, type]);
            else if (!before.Contains(name)) Rules[name] = type;
        }
    }

    private string? Peek(int n = 0) => _at + n < _tokens.Count ? _tokens[_at + n] : null;
    private string Next() => _tokens[_at++];

    private CddlType Choice()
    {
        var options = new List<CddlType> { Controlled() };
        while (Peek() == "/") { Next(); options.Add(Controlled()); }
        return options.Count == 1 ? options[0] : new CddlType.Or(options);
    }

    private CddlType Controlled()
    {
        var type = One();
        while (Peek() is ['.', ..])
        {
            var op = Next();
            var with = One();
            type = op switch
            {
                ".." or "..." => new CddlType.Range(type, with),
                ".ge" or ".gt" => new CddlType.AtLeast(type, with),
                ".default" => type,
                _ => throw new InvalidOperationException($"CDDL control '{op}' is not supported."),
            };
        }
        return type;
    }

    private CddlType One()
    {
        var t = Next();
        if (t == "~") return One();
        if (t is "{" or "[" or "(")
        {
            var end = t switch { "{" => "}", "[" => "]", _ => ")" };
            var choices = new List<IReadOnlyList<CddlType.Entry>>();
            var entries = new List<CddlType.Entry>();
            while (Peek() != end)
            {
                if (Peek() == ",") { Next(); continue; }
                if (Peek() == "//") { Next(); choices.Add(entries); entries = []; continue; }
                var occurs = Peek() is "?" or "*" or "+" ? Next()[0] : ' ';
                if (Peek(1) == ":")
                {
                    var key = Next().Trim('"');
                    Next();
                    entries.Add(new(occurs, key, Choice()));
                }
                else
                {
                    var type = Choice();
                    if (Peek() == "=>") { Next(); entries.Add(new(occurs, AnyKey, Choice())); }
                    else entries.Add(new(occurs, null, type));
                }
            }
            Next();
            choices.Add(entries);
            return new CddlType.Group(t[0], choices);
        }
        if (t[0] == '"') return new CddlType.Text(Regex.Unescape(t[1..^1]));
        if (char.IsAsciiDigit(t[^1]) && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return new CddlType.Number(number, t);
        return new CddlType.Ref(t);
    }

    /// <summary>The sets of members an object of this type can have, groups written out.</summary>
    public IEnumerable<Dictionary<string, (bool Optional, CddlType Type)>> Members(CddlType type) => type switch
    {
        CddlType.Or or => or.Options.SelectMany(Members),
        CddlType.Ref r when Rules.TryGetValue(r.Name, out var rule) => Members(rule),
        CddlType.Ref r => throw new InvalidOperationException($"CDDL type '{r.Name}' is not in the pinned files."),
        CddlType.Group g => g.Choices.SelectMany(Members),
        _ => throw new InvalidOperationException($"CDDL type {type} is not an object."),
    };

    private IEnumerable<Dictionary<string, (bool, CddlType)>> Members(IReadOnlyList<CddlType.Entry> entries)
    {
        IEnumerable<Dictionary<string, (bool, CddlType)>> sets = [new(StringComparer.Ordinal)];
        foreach (var e in entries)
        {
            var optional = e.Occurs is '?' or '*';
            List<Dictionary<string, (bool Optional, CddlType Type)>> more = e.Key is { } key
                ? [new(StringComparer.Ordinal) { [key] = (optional, e.Type) }]
                : Members(e.Type).Select(m => m.ToDictionary(p => p.Key, p => (p.Value.Optional || optional, p.Value.Type), StringComparer.Ordinal)).ToList();
            sets = sets.SelectMany(a => more.Select(b =>
            {
                var both = new Dictionary<string, (bool, CddlType)>(a, StringComparer.Ordinal);
                foreach (var (k, v) in b) both[k] = v;
                return both;
            })).ToList();
        }
        return sets;
    }

    /// <summary>Every command and event: the definitions with a <c>method</c>, and the type of their <c>params</c>.</summary>
    public IEnumerable<(string Method, CddlType Params)> Methods()
    {
        foreach (var type in Rules.Values)
            if (type is CddlType.Group g)
                foreach (var entries in g.Choices)
                    if (entries.FirstOrDefault(e => e.Key == "method")?.Type is CddlType.Text method)
                        yield return (method.Value, entries.FirstOrDefault(e => e.Key == "params")?.Type ?? new CddlType.Group('{', [[]]));
    }
}
