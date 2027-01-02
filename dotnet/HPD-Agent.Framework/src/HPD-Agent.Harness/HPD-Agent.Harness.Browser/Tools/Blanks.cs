using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Takes the secrets that were put into pages out of everything that is told, as pages show them again. Also in the forms they are often turned into. Not out of pictures.</summary>
internal sealed class Blanks
{
    /// <summary>Of a shorter one only whole words are taken out: "12" is in every price.</summary>
    private const int Short = 6;

    private readonly Lock _gate = new();
    private readonly List<(string Name, int Length, Regex Form)> _forms = [];
    private readonly HashSet<(string, string)> _known = [];

    public bool Any { get { lock (_gate) return _forms.Count > 0; } }

    public void Add(string name, string value)
    {
        lock (_gate)
        {
            if (!_known.Add((name, value))) return;
            _forms.Add((name, value.Length, new(Pattern(value), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
            if (value.Length >= Short)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                foreach (var whole in new[] { Convert.ToBase64String(bytes).TrimEnd('='), Convert.ToHexString(bytes), new string([.. value.Reverse()]) }.Distinct(StringComparer.Ordinal))
                    _forms.Add((name, whole.Length, new(Regex.Escape(whole) + "=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
            }
            // The longest first: one can be a part of another.
            _forms.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        }
    }

    /// <summary>Each of its letters in every way that addresses, pages and scripts write one, mixed as they like. Of a long one also its beginning, where a text was cut.</summary>
    private static string Pattern(string value)
    {
        List<string> letters = [];
        foreach (var rune in value.EnumerateRunes())
        {
            var text = rune.ToString();
            var ways = new List<string> { Regex.Escape(text), string.Concat(Encoding.UTF8.GetBytes(text).Select(static b => $"%{b:X2}")), $"&\\#0*{rune.Value};", $"&\\#x0*{rune.Value:X};", string.Concat(text.Select(static c => $"\\\\u{(int)c:X4}")), $"\\\\u\\{{0*{rune.Value:X}\\}}" };
            if (rune.Value < 256) ways.Add($"\\\\x{rune.Value:X2}");
            if (rune.Value == ' ') ways.AddRange(["\\+", "\\s+", "&nbsp;"]);
            // A name on a page is told with the other quotes.
            if (rune.Value == '"') ways.AddRange(["'", "&quot;", "\\\\\""]);
            if (rune.Value is '\n' or '\r') ways.AddRange(["\\s+", "\\\\[nr]"]);
            if (rune.Value == '\\') ways.Add("\\\\\\\\");
            if (rune.Value is '&' or '<' or '>' or '\'') ways.Add(rune.Value switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", _ => "&apos;" });
            letters.Add($"(?:{string.Join('|', ways)})");
        }

        var whole = string.Concat(letters);
        if (value.Length < Short) return $@"(?<![\p{{L}}\p{{N}}]){whole}(?![\p{{L}}\p{{N}}])";
        var begins = Math.Min(Short, letters.Count);
        var cut = "";
        foreach (var letter in letters.Skip(begins).Take(200).Reverse()) cut = $"(?:{letter}{cut})?";
        return $"{whole}|{string.Concat(letters.Take(begins))}{cut}(?=…)";
    }

    public string Of(string text)
    {
        lock (_gate)
            foreach (var (name, _, form) in _forms) text = form.Replace(text, $"(secret {name.Replace("$", "$$", StringComparison.Ordinal)})");
        return text;
    }

    /// <summary>All the words in an answer. What of it is no JSON has to be put back by who asks.</summary>
    public T Of<T>(T answer, JsonTypeInfo<T> type)
    {
        if (!Any) return answer;
        var node = JsonSerializer.SerializeToNode(answer, type);
        return Walk(node) is { } clean ? clean.Deserialize(type)! : answer;
    }

    private JsonNode? Walk(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToArray())
                {
                    var named = Of(key);
                    if (Walk(value) is var clean && (!ReferenceEquals(clean, value) || named != key)) 
                    {
                        if (named == key) { o[key] = clean; continue; }
                        o.Remove(key);
                        o[named] = clean;
                    }
                }
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) if (Walk(a[i]) is var clean && !ReferenceEquals(clean, a[i])) a[i] = clean;
                return a;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is var text && Of(text) is var changed && changed != text: return JsonValue.Create(changed);
            // A code can be a number in what a script gives.
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number && v.ToJsonString() is var digits && digits.Length >= Short && Of(digits) is var changed && changed != digits: return JsonValue.Create(changed);
            default: return node;
        }
    }
}
