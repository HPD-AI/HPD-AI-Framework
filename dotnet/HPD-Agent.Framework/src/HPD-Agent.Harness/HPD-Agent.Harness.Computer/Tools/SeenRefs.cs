using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The highest window and element numbers a conversation already shows. New refs are numbered past them, so a ref the
/// model can still read is either the element it was given for or refused, never another one: after the app restarted, in
/// a copied conversation, after a crash, and for a ref another agent passed on.
/// </summary>
internal static class SeenRefs
{
    /// <summary>Longer numbers are not refs: text on a screen must not be able to use the numbers up.</summary>
    private const int MostDigits = 7;

    public static (long Windows, long Elements) In(IEnumerable<ChatMessage> messages)
    {
        long windows = 0, elements = 0;
        foreach (var message in messages)
            foreach (var content in message.Contents) Content(content);
        return (windows, elements);

        void Content(object? value)
        {
            switch (value)
            {
                case string s: Scan(s, ref windows, ref elements); break;
                case TextContent t: Scan(t.Text, ref windows, ref elements); break;
                case FunctionResultContent r: Content(r.Result); break;
                case FunctionCallContent { Arguments: { } arguments }:
                    foreach (var a in arguments.Values) Content(a);
                    break;
                case JsonElement j: Json(j); break;
                case AIContent: break; // images and other data hold no refs
                case IEnumerable<AIContent> many:
                    foreach (var c in many) Content(c);
                    break;
                case null: break;
                default: Scan(value.ToString() ?? "", ref windows, ref elements); break;
            }
        }

        void Json(JsonElement j)
        {
            switch (j.ValueKind)
            {
                case JsonValueKind.String: Scan(j.GetString()!, ref windows, ref elements); break;
                case JsonValueKind.Array: foreach (var item in j.EnumerateArray()) Json(item); break;
                case JsonValueKind.Object: foreach (var p in j.EnumerateObject()) Json(p.Value); break;
            }
        }
    }

    internal static void Scan(ReadOnlySpan<char> text, ref long windows, ref long elements)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] is not ('e' or 'w') || !char.IsAsciiDigit(text[i + 1]) || !Starts(text, i)) continue;
            var end = i + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            var digits = text[(i + 1)..end];
            if (digits.Length <= MostDigits && (end == text.Length || !char.IsLetter(text[end]) && text[end] != '_'))
            {
                var n = long.Parse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
                if (text[i] == 'e') elements = Math.Max(elements, n);
                else windows = Math.Max(windows, n);
            }
            i = end - 1;
        }
    }

    /// <summary>Whether a word starts here; JSON kept as text has its line breaks and quotes escaped (<c>\ne12</c>, <c>\u0022e12</c>).</summary>
    private static bool Starts(ReadOnlySpan<char> text, int i) =>
        i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_')
        || (i >= 2 && text[i - 2] == '\\' && text[i - 1] is ('n' or 'r' or 't'))
        || (i >= 6 && text[i - 6] == '\\' && text[i - 5] == 'u');
}

/// <summary>The last ref numbers given, saved with the session (<see cref="ComputerDesktops.BeforeIterationAsync"/>).</summary>
[HPD.Agent.MiddlewareState(Persistent = true, Scope = HPD.Agent.StateScope.Session)]
public sealed record ComputerRefState
{
    public long Windows { get; init; }
    public long Elements { get; init; }
}
