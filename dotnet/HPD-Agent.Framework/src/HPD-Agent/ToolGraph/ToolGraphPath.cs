using System.Globalization;
using System.Text;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// One step of a path. <see cref="Name"/> is set for a field name; <see cref="Index"/> for a list
/// index. A numeric segment written <c>a.0</c> carries both, because a map may use <c>"0"</c> as a key.
/// </summary>
/// <param name="Name">The field name, or <see langword="null"/> for <c>[0]</c>.</param>
/// <param name="Index">The list index, or <see langword="null"/> for a name that is not numeric.</param>
/// <param name="Quoted">Whether the segment was written <c>["name"]</c>; quoted segments are never indexes.</param>
internal readonly record struct ToolGraphPathSegment(string? Name, int? Index, bool Quoted);

/// <summary>
/// A parsed 048 path: <c>found.items.0.id</c>, <c>found.items[0].id</c> or <c>found.meta["content-type"]</c>.
/// </summary>
/// <remarks>
/// The first segment of a scoped path is an opaque <see cref="Scope"/> name (a step id, an <c>as</c> name or
/// <c>item</c>); the rest is the result path. A relative path (a path into one result) has no scope.
/// </remarks>
internal sealed class ToolGraphPath
{
    private ToolGraphPath(string text, string scope, IReadOnlyList<ToolGraphPathSegment> segments)
    {
        Text = text;
        Scope = scope;
        Segments = segments;
    }

    /// <summary>The path as written.</summary>
    public string Text { get; }

    /// <summary>The step id or <c>as</c> name the path starts at; empty for a relative path.</summary>
    public string Scope { get; }

    /// <summary>The result path after the scope.</summary>
    public IReadOnlyList<ToolGraphPathSegment> Segments { get; }

    /// <summary>Parses a path that starts at a scope name.</summary>
    public static bool TryParse(string text, out ToolGraphPath? path, out ToolGraphIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(text);
        path = null;
        if (!TryParseSegments(text, out var all, out issue))
            return false;
        if (all.Count == 0)
        {
            issue = Invalid($"'{text}' is not a valid path: it must start with a step id.");
            return false;
        }
        if (all[0].Name is null)
        {
            issue = Invalid($"'{text}' is not a valid path: it must start with a step id, not a list index.");
            return false;
        }
        path = new ToolGraphPath(text, all[0].Name!, all.Skip(1).ToList());
        return true;
    }

    /// <summary>Parses a path into one result; the empty path is the whole result.</summary>
    public static bool TryParseRelative(string text, out ToolGraphPath? path, out ToolGraphIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(text);
        path = null;
        if (!TryParseSegments(text, out var all, out issue))
            return false;
        path = new ToolGraphPath(text, string.Empty, all);
        return true;
    }

    /// <summary>Appends a segment to a path text the way it is written: <c>.name</c>, <c>[0]</c> or <c>["x-y"]</c>.</summary>
    internal static void Append(StringBuilder builder, ToolGraphPathSegment segment)
    {
        if (segment.Quoted)
        {
            builder.Append("[\"").Append(segment.Name!.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)).Append("\"]");
        }
        else if (segment.Index is { } index)
        {
            builder.Append('[').Append(index.ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        else
        {
            if (builder.Length != 0)
                builder.Append('.');
            builder.Append(segment.Name);
        }
    }

    private static ToolGraphIssue Invalid(string message) => new(ToolGraphIssue.InvalidPath, message);

    private static bool TryParseSegments(string text, out List<ToolGraphPathSegment> segments, out ToolGraphIssue? issue)
    {
        segments = [];
        issue = null;
        var position = 0;
        while (position < text.Length)
        {
            var first = segments.Count == 0;
            var current = text[position];
            if (current == '[')
            {
                if (!TryParseBracket(text, ref position, out var bracketed, out var error))
                {
                    issue = Invalid($"'{text}' is not a valid path: {error}");
                    return false;
                }
                segments.Add(bracketed);
                continue;
            }

            if (current == '.')
            {
                if (first)
                {
                    issue = Invalid($"'{text}' is not a valid path: it has an empty segment.");
                    return false;
                }
                position++;
            }
            else if (!first)
            {
                issue = Invalid($"'{text}' is not a valid path: expected '.' or '[' at position {position}.");
                return false;
            }

            var start = position;
            while (position < text.Length && text[position] is not ('.' or '['))
            {
                if (text[position] is ']' or '"' or '{' or '}')
                {
                    issue = Invalid($"'{text}' is not a valid path: '{text[position]}' is not allowed in a name; write such names as [\"name\"].");
                    return false;
                }
                position++;
            }
            if (position == start)
            {
                issue = Invalid($"'{text}' is not a valid path: it has an empty segment.");
                return false;
            }
            var name = text.Substring(start, position - start);
            segments.Add(int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
                ? new ToolGraphPathSegment(name, numeric, false)
                : new ToolGraphPathSegment(name, null, false));
        }

        return true;
    }

    private static bool TryParseBracket(string text, ref int position, out ToolGraphPathSegment segment, out string? error)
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
                    break;
                else
                    name.Append(c);
            }
            if (position >= text.Length || text[position] != ']' || name.Length == 0)
            {
                error = name.Length == 0 ? "a quoted name is empty." : "a quoted name must be followed by ].";
                return false;
            }
            position++;
            segment = new ToolGraphPathSegment(name.ToString(), null, true);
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
        segment = new ToolGraphPathSegment(null, index, false);
        return true;
    }
}
