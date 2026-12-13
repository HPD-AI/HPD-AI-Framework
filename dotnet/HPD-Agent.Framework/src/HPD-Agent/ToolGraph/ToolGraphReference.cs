using System.Text;

namespace HPD.Agent.ToolGraph;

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
        issue = null;
        var parts = new List<ToolGraphTemplatePart>();
        var literal = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            if (string.CompareOrdinal(text, position, "$${", 0, 3) == 0)
            {
                literal.Append("${");
                position += 3;
                continue;
            }
            if (string.CompareOrdinal(text, position, "${", 0, 2) != 0)
            {
                literal.Append(text[position++]);
                continue;
            }

            var end = FindEnd(text, position + 2);
            if (end < 0)
            {
                issue = new ToolGraphIssue(ToolGraphIssue.InvalidReference,
                    $"'{text}' has a '${{' without a closing '}}'. Write '$${{' for a literal '${{'.");
                return false;
            }
            var inner = text.Substring(position + 2, end - position - 2);
            if (inner.Trim().Length == 0)
            {
                issue = new ToolGraphIssue(ToolGraphIssue.InvalidReference,
                    $"'{text}' has an empty reference '${{}}'. Name a step, for example '${{found.total}}'.");
                return false;
            }
            if (!ToolGraphPath.TryParse(inner, out var path, out var pathIssue))
            {
                issue = pathIssue;
                return false;
            }
            if (literal.Length != 0)
            {
                parts.Add(new(literal.ToString(), null));
                literal.Clear();
            }
            parts.Add(new(null, path));
            position = end + 1;
        }

        if (parts.Count == 0)
        {
            value = new Literal(literal.ToString());
            return true;
        }
        if (literal.Length != 0)
            parts.Add(new(literal.ToString(), null));
        value = parts is [{ Reference: { } only }] ? new WholeReference(only) : new Template(parts);
        return true;
    }

    // The closing brace, skipping braces inside a bracketed quoted name: a["}"].
    private static int FindEnd(string text, int position)
    {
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
            else if (c == '"' && text[position - 1] == '[')
                quoted = true;
            else if (c == '}')
                return position;
        }
        return -1;
    }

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
