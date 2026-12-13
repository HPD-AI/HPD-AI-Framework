using System.Globalization;
using System.Text;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// One step of a path. <see cref="Name"/> is set for a field name; <see cref="Index"/> for a list index. A numeric
/// segment written <c>a.0</c> carries both, because a map may use <c>"0"</c> as a key; <c>[0]</c> is an index only and
/// <c>["0"]</c> a name only.
/// </summary>
/// <param name="Name">The field name, or null for <c>[0]</c>.</param>
/// <param name="Index">The list index, or null for a name that is not numeric.</param>
/// <param name="Quoted">Whether the segment was written <c>["name"]</c>; a quoted segment is never an index.</param>
public readonly record struct PathSegment(string? Name, int? Index, bool Quoted);

/// <summary>
/// A path into data: names separated by dots, list indexes as <c>.0</c> or <c>[0]</c>, and names with other characters
/// in brackets with quotes, <c>meta["content-type"]</c>, where <c>\"</c> and <c>\\</c> escape. A dotted name holds any
/// character but <c>. [ ] " { }</c>. This is the one grammar of <c>${...}</c> references, shared by graph configs and
/// ToolGraph plans; a graph reads its first segment as <c>$nodes</c>, <c>$input</c>, <c>item</c> or a source output.
/// </summary>
public sealed class ExpressionPath
{
    private ExpressionPath(string text, IReadOnlyList<PathSegment> segments)
    {
        Text = text;
        Segments = segments;
    }

    /// <summary>The path as written.</summary>
    public string Text { get; }

    public IReadOnlyList<PathSegment> Segments { get; }

    /// <summary>Parses a path that starts with a name.</summary>
    public static bool TryParse(string text, out ExpressionPath? path, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        path = null;
        if (!TryParseSegments(text, out var segments, out error))
            return false;
        if (segments.Count == 0)
        {
            error = $"'{text}' is not a valid path: it must start with a name.";
            return false;
        }
        if (segments[0].Name is null)
        {
            error = $"'{text}' is not a valid path: it must start with a name, not a list index.";
            return false;
        }
        path = new ExpressionPath(text, segments);
        return true;
    }

    /// <summary>Parses a path relative to a value, such as a field name of an item; it may start with an index, and the empty path is the value itself.</summary>
    public static bool TryParseRelative(string text, out ExpressionPath? path, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        path = null;
        if (!TryParseSegments(text, out var segments, out error))
            return false;
        path = new ExpressionPath(text, segments);
        return true;
    }

    /// <summary>Parses a path, or throws <see cref="ExpressionException"/> with <c>invalid_path</c>.</summary>
    public static ExpressionPath Parse(string text, bool relative = false) =>
        (relative ? TryParseRelative(text, out var path, out var error) : TryParse(text, out path, out error))
            ? path!
            : throw new ExpressionException(ExpressionErrorCode.InvalidPath, error!);

    /// <summary>The path after an unquoted first segment, as written, without its leading dot; for <c>item.x</c> and <c>item[0]</c>.</summary>
    internal static string Rest(string text, ExpressionPath path)
    {
        var rest = text[path.Segments[0].Name!.Length..];
        return rest.StartsWith('.') ? rest[1..] : rest;
    }

    /// <summary>
    /// The position of the <c>}</c> that ends a reference begun before <paramref name="position"/>, skipping braces
    /// inside a bracketed quoted name (<c>a["}"]</c>); -1 when there is none.
    /// </summary>
    public static int FindReferenceEnd(string text, int position)
    {
        ArgumentNullException.ThrowIfNull(text);
        var quoted = false;
        for (; position < text.Length; position++)
        {
            var c = text[position];
            if (quoted)
            {
                if (c == '\\')
                    position++;
                else if (c == '"')
                    quoted = false;
            }
            else if (c == '"' && position > 0 && text[position - 1] == '[')
            {
                quoted = true;
            }
            else if (c == '}')
            {
                return position;
            }
        }
        return -1;
    }

    private static bool TryParseSegments(string text, out List<PathSegment> segments, out string? error)
    {
        segments = [];
        error = null;
        var position = 0;
        while (position < text.Length)
        {
            var first = segments.Count == 0;
            var current = text[position];
            if (current == '[')
            {
                if (!TryParseBracket(text, ref position, out var bracketed, out var problem))
                {
                    error = $"'{text}' is not a valid path: {problem}";
                    return false;
                }
                segments.Add(bracketed);
                continue;
            }

            if (current == '.')
            {
                if (first)
                {
                    error = $"'{text}' is not a valid path: it has an empty segment.";
                    return false;
                }
                position++;
            }
            else if (!first)
            {
                error = $"'{text}' is not a valid path: expected '.' or '[' at position {position}.";
                return false;
            }

            var start = position;
            while (position < text.Length && text[position] is not ('.' or '['))
            {
                if (text[position] is ']' or '"' or '{' or '}')
                {
                    error = $"'{text}' is not a valid path: '{text[position]}' is not allowed in a name; write such names as [\"name\"].";
                    return false;
                }
                position++;
            }
            if (position == start)
            {
                error = $"'{text}' is not a valid path: it has an empty segment.";
                return false;
            }
            var name = text[start..position];
            segments.Add(int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
                ? new PathSegment(name, numeric, false)
                : new PathSegment(name, null, false));
        }
        return true;
    }

    private static bool TryParseBracket(string text, ref int position, out PathSegment segment, out string? error)
    {
        segment = default;
        error = null;
        position++; // [
        if (position < text.Length && text[position] == '"')
        {
            position++;
            var name = new StringBuilder();
            while (true)
            {
                if (position >= text.Length)
                {
                    error = "a quoted name is not closed.";
                    return false;
                }
                var c = text[position++];
                if (c == '\\')
                {
                    if (position >= text.Length || text[position] is not ('"' or '\\'))
                    {
                        error = "in a quoted name only \\\" and \\\\ can follow a backslash.";
                        return false;
                    }
                    name.Append(text[position++]);
                }
                else if (c == '"')
                {
                    break;
                }
                else
                {
                    name.Append(c);
                }
            }
            if (position >= text.Length || text[position] != ']' || name.Length == 0)
            {
                error = name.Length == 0 ? "a quoted name is empty." : "a quoted name must be followed by ].";
                return false;
            }
            position++;
            segment = new PathSegment(name.ToString(), null, true);
            return true;
        }

        var close = text.IndexOf(']', position);
        if (close < 0 || close == position ||
            !int.TryParse(text.AsSpan(position, close - position), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            error = "list indexes are written as [0] and names with other characters as [\"name\"].";
            return false;
        }
        position = close + 1;
        segment = new PathSegment(null, index, false);
        return true;
    }
}
