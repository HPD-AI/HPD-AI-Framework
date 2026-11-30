using System.Text;

namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>An indenting text writer that always ends lines with LF.</summary>
public sealed class CodeWriter
{
    private readonly StringBuilder _builder = new();
    private int _indent;

    public CodeWriter Line(string text = "")
    {
        if (text.Length > 0)
        {
            _builder.Append(' ', _indent * 4).Append(text);
        }

        _builder.Append('\n');
        return this;
    }

    public CodeWriter Open(string text)
    {
        Line(text);
        Line("{");
        _indent++;
        return this;
    }

    public CodeWriter Close(string suffix = "")
    {
        _indent--;
        Line("}" + suffix);
        return this;
    }

    public CodeWriter Indent()
    {
        _indent++;
        return this;
    }

    public CodeWriter Outdent()
    {
        _indent--;
        return this;
    }

    /// <summary>
    /// Writes an XML doc summary: the proto comment (XML-escaped) followed by <paramref name="xmlExtra"/>
    /// (already XML). Nothing when both are empty.
    /// </summary>
    public CodeWriter Summary(string? comment, string? xmlExtra = null)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(comment))
        {
            lines.AddRange(comment.Split('\n').Select(static line => EscapeXml(line.TrimEnd())));
        }

        if (xmlExtra is not null)
        {
            lines.Add(xmlExtra);
        }

        while (lines.Count > 0 && lines[0].Length == 0)
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        if (lines.Count == 0)
        {
            return this;
        }

        Line("/// <summary>");
        foreach (string line in lines)
        {
            Line(line.Length == 0 ? "///" : "/// " + line);
        }

        Line("/// </summary>");
        return this;
    }

    /// <summary>Writes an XML doc summary from text that is already XML.</summary>
    public CodeWriter XmlSummary(string xml) => Summary(null, xml);

    public override string ToString() => _builder.ToString();

    /// <summary>Escapes text for an XML doc comment.</summary>
    public static string EscapeXml(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}
