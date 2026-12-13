using System.Text;

namespace HPD.Agent.ToolGraph;

/// <summary>How a path walk ended.</summary>
internal enum ToolGraphPathState
{
    /// <summary>The path names a value; its shape is the cursor (which may itself be unknown).</summary>
    Valid,

    /// <summary>The walk reached a shape that is not declared with segments left, so the rest cannot be checked.</summary>
    Unknown,

    /// <summary>The path does not fit the shape.</summary>
    Invalid
}

/// <summary>The outcome of checking a path from a cursor.</summary>
/// <param name="State">How the walk ended.</param>
/// <param name="Cursor">The shape at the path when <see cref="ToolGraphPathState.Valid"/>.</param>
/// <param name="Issue">The problem when not valid. For <see cref="ToolGraphPathState.Unknown"/> in <see cref="ToolGraphPathChecker.Check(SchemaCursor, ToolGraphPath)"/> it is <c>unknown_shape</c>.</param>
internal readonly record struct ToolGraphPathCheck(ToolGraphPathState State, SchemaCursor? Cursor, ToolGraphIssue? Issue)
{
    public bool IsValid => State == ToolGraphPathState.Valid;
}

internal static class ToolGraphPathChecker
{
    /// <summary>
    /// Checks a result path from a cursor, the plan rule: whole values of an unknown shape are fine, a path with segments
    /// into one is <c>unknown_shape</c>.
    /// </summary>
    /// <param name="start">The shape of the scope the path starts at (<see cref="SchemaCursor.Unknown"/> for a tool without a shape).</param>
    /// <param name="path">A scoped path; its scope names the value <paramref name="start"/> describes.</param>
    public static ToolGraphPathCheck Check(SchemaCursor start, ToolGraphPath path) =>
        Check(start, path.Segments, path.Text, path.Scope);

    /// <summary>The plan rule for a walk that starts mid-path (after a list index of an <c>each</c> result, say).</summary>
    /// <param name="start">The shape the segments start at.</param>
    /// <param name="segments">The segments to walk.</param>
    /// <param name="text">The path as written, for messages.</param>
    /// <param name="prefix">The text of the path already walked.</param>
    public static ToolGraphPathCheck Check(SchemaCursor start, IReadOnlyList<ToolGraphPathSegment> segments, string text, string prefix)
    {
        var walk = Walk(start, segments, text, prefix);
        if (walk.State != ToolGraphPathState.Unknown)
            return walk;
        var known = walk.Issue!.Message;
        return new(ToolGraphPathState.Invalid, null, new(ToolGraphIssue.UnknownShape,
            $"'{text}' reads inside '{known}', whose shape is not declared; only the whole value can be used. " +
            "Show that step and write the rest of the plan next turn."));
    }

    /// <summary>
    /// Walks segments from a cursor. An unknown shape met with segments left is reported as
    /// <see cref="ToolGraphPathState.Unknown"/> (its issue message holds the path walked so far), not as an error.
    /// </summary>
    /// <param name="start">Where the walk starts.</param>
    /// <param name="segments">The segments to walk.</param>
    /// <param name="text">The path as written, for messages.</param>
    /// <param name="prefix">The text of the path already walked (the scope), empty for a path into a result.</param>
    public static ToolGraphPathCheck Walk(SchemaCursor start, IReadOnlyList<ToolGraphPathSegment> segments, string text, string prefix)
    {
        var current = start;
        var walked = new StringBuilder(prefix);
        foreach (var segment in segments)
        {
            if (current.IsUnknown)
                return new(ToolGraphPathState.Unknown, current, new(ToolGraphIssue.UnknownShape, walked.ToString()));

            var next = current.Step(segment);
            var here = walked.Length == 0 ? "the result" : "'" + walked + "'";
            ToolGraphPath.Append(walked, segment);
            if (next is null)
                return new(ToolGraphPathState.Invalid, null, new(ToolGraphIssue.InvalidPath, Explain(current, segment, text, here)));
            current = next;
        }

        return new(ToolGraphPathState.Valid, current, null);
    }

    private static string Explain(SchemaCursor current, ToolGraphPathSegment segment, string text, string here)
    {
        var message = $"'{text}' is not in this tool's output: ";
        if (segment.Name is { } missing && current.IsObject)
        {
            message += $"{here} has no field '{missing}'.";
            var fields = current.PropertyNames;
            if (fields.Count != 0)
                message += " Its fields are " + string.Join(", ", fields.Select(static field => "'" + field + "'")) + ".";
            return message;
        }
        if (segment.Name is not null && current.IsArray)
            return message + $"{here} is a list; select an item with an index such as [0].";
        if (segment.Index is not null && !current.IsArray)
            return message + $"{here} is not a list.";
        return message + $"{here} has no fields.";
    }
}
