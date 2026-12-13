using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

// The one place ToolGraph reads paths and ${...} references. It sits on HPD-Graph's expression reader (ExpressionPath,
// ExpressionJson, ExpressionReference.Collect) so a plan and a graph config share one grammar.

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
        if (!ExpressionPath.TryParse(text, out var parsed, out var error))
        {
            issue = new ToolGraphIssue(ToolGraphIssue.InvalidPath, error!);
            return false;
        }
        path = FromExpression(parsed!);
        issue = null;
        return true;
    }

    /// <summary>Parses a path into one result; the empty path is the whole result.</summary>
    public static bool TryParseRelative(string text, out ToolGraphPath? path, out ToolGraphIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(text);
        path = null;
        if (!ExpressionPath.TryParseRelative(text, out var parsed, out var error))
        {
            issue = new ToolGraphIssue(ToolGraphIssue.InvalidPath, error!);
            return false;
        }
        path = new ToolGraphPath(text, string.Empty, Convert(parsed!, skip: 0));
        issue = null;
        return true;
    }

    /// <summary>Appends a segment to a path text the way it is written: <c>.name</c>, <c>[0]</c> or <c>["x-y"]</c>.</summary>
    /// <remarks>Graph has no writer for one segment, so this is the facade's own code.</remarks>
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

    internal static ToolGraphPath FromExpression(ExpressionPath path) =>
        new(path.Text, path.Segments[0].Name!, Convert(path, skip: 1));

    /// <summary>The path a collected reference reads: a plain path as written, or <c>item</c> with the path after it.</summary>
    internal static ToolGraphPath FromReference(ExpressionReference reference) => reference.Reference switch
    {
        ItemExpression item => new(
            ExpressionJson.ItemName + (item.Path is null ? "" : (item.Path.StartsWith('[') ? "" : ".") + item.Path),
            ExpressionJson.ItemName, [.. reference.Path.Select(static s => new ToolGraphPathSegment(s.Name, s.Index, s.Quoted))]),
        PathExpression path => FromExpression(path.Parsed),
        _ => throw new ArgumentException("Not a reference.", nameof(reference))
    };

    private static List<ToolGraphPathSegment> Convert(ExpressionPath path, int skip) =>
        [.. path.Segments.Skip(skip).Select(static s => new ToolGraphPathSegment(s.Name, s.Index, s.Quoted))];
}

/// <summary>A string value of a plan, read for references (048 §4.2).</summary>
internal abstract record ToolGraphString
{
    /// <summary>Every reference path in the string, in order.</summary>
    public abstract IEnumerable<ToolGraphPath> Paths { get; }

    /// <summary>Parses a string value. A string is a literal unless it contains <c>${path}</c>.</summary>
    /// <remarks>
    /// A string that is exactly one <c>${path}</c> is a <see cref="WholeReference"/> (the value with its type); a string
    /// with references among other text is a <see cref="Template"/> (text insertion); <c>$${</c> writes a literal
    /// <c>${</c>. A bare string that looks like a path is a <see cref="Literal"/>.
    /// </remarks>
    public static bool TryParse(string text, out ToolGraphString? value, out ToolGraphIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(text);
        value = null;
        Expression expression;
        try
        {
            expression = ExpressionJson.Read(JsonValue.Create(text));
        }
        catch (JsonException error) when (error.InnerException is ExpressionException inner)
        {
            issue = new ToolGraphIssue(ExpressionErrors.Code(inner.Code), inner.Detail);
            return false;
        }

        issue = null;
        value = expression switch
        {
            LiteralExpression literal => new Literal(literal.Value.GetString()!),
            TextExpression template => new Template([.. template.Parts.Select(Part)]),
            _ => new WholeReference(ToolGraphPath.FromReference(ExpressionReference.Collect(expression)[0]))
        };
        return true;
    }

    private static ToolGraphTemplatePart Part(Expression part) =>
        part is LiteralExpression literal
            ? new ToolGraphTemplatePart(literal.Value.GetString(), null)
            : new ToolGraphTemplatePart(null, ToolGraphPath.FromReference(ExpressionReference.Collect(part)[0]));

    /// <summary>Text with no references; used as it is.</summary>
    public sealed record Literal(string Text) : ToolGraphString
    {
        public override IEnumerable<ToolGraphPath> Paths => [];
    }

    /// <summary>Exactly one reference: the referenced value, with its type.</summary>
    public sealed record WholeReference(ToolGraphPath Path) : ToolGraphString
    {
        public override IEnumerable<ToolGraphPath> Paths => [Path];
    }

    /// <summary>Text with references among other text: each reference is inserted as text.</summary>
    public sealed record Template(IReadOnlyList<ToolGraphTemplatePart> Parts) : ToolGraphString
    {
        public override IEnumerable<ToolGraphPath> Paths => Parts.Where(static part => part.Reference is not null).Select(static part => part.Reference!);
    }
}

/// <summary>A piece of a <see cref="ToolGraphString.Template"/>: literal text or a reference.</summary>
internal readonly record struct ToolGraphTemplatePart(string? Text, ToolGraphPath? Reference);
