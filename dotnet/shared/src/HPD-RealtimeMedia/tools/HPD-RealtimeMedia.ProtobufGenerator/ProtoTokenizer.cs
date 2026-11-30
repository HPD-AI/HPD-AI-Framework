using System.Globalization;
using System.Text;

namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>The kinds of token in a <c>.proto</c> file.</summary>
public enum ProtoTokenKind
{
    Identifier,
    Integer,
    Float,
    String,
    Symbol,
    End,
}

/// <summary>
/// One token. <see cref="LeadingComment"/> is the comment block directly above the token (no blank
/// line in between); <see cref="TrailingComment"/> is a <c>//</c> comment after the token on its line.
/// </summary>
public sealed record ProtoToken(ProtoTokenKind Kind, string Text, int Line, int Column)
{
    public string? LeadingComment { get; set; }

    public string? TrailingComment { get; set; }

    public override string ToString() => Kind == ProtoTokenKind.End ? "end of file" : $"'{Text}'";
}

/// <summary>Splits <c>.proto</c> source into tokens and attaches comments to them.</summary>
public static class ProtoTokenizer
{
    public static List<ProtoToken> Tokenize(string source, string path)
    {
        var tokens = new List<ProtoToken>();
        var pendingComment = new List<string>();
        int pendingCommentEndLine = -1;
        int line = 1;
        int lineStart = 0;
        int i = 0;

        while (i < source.Length)
        {
            char c = source[i];
            if (c == '\n')
            {
                line++;
                i++;
                lineStart = i;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            int column = i - lineStart + 1;
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                int end = source.IndexOf('\n', i);
                if (end < 0)
                {
                    end = source.Length;
                }

                string text = source[(i + 2)..end].TrimEnd('\r');
                ProtoToken? previous = tokens.Count > 0 ? tokens[^1] : null;
                if (previous is not null && previous.Line == line && pendingComment.Count == 0)
                {
                    previous.TrailingComment = AppendLine(previous.TrailingComment, StripOneSpace(text));
                }
                else
                {
                    if (pendingComment.Count > 0 && pendingCommentEndLine < line - 1)
                    {
                        pendingComment.Clear();
                    }

                    pendingComment.Add(StripOneSpace(text));
                    pendingCommentEndLine = line;
                }

                i = end;
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw Error(path, line, column, "unterminated block comment");
                }

                string body = source[(i + 2)..end];
                int startLine = line;
                foreach (char ch in body)
                {
                    if (ch == '\n')
                    {
                        line++;
                    }
                }

                int lastNewline = source.LastIndexOf('\n', end);
                if (lastNewline >= i)
                {
                    lineStart = lastNewline + 1;
                }

                if (pendingComment.Count > 0 && pendingCommentEndLine < startLine - 1)
                {
                    pendingComment.Clear();
                }

                foreach (string bodyLine in body.Split('\n'))
                {
                    string trimmed = bodyLine.Trim().TrimStart('*').Trim();
                    pendingComment.Add(trimmed);
                }

                pendingCommentEndLine = line;
                i = end + 2;
                continue;
            }

            string? leading = null;
            if (pendingComment.Count > 0)
            {
                if (pendingCommentEndLine >= line - 1)
                {
                    leading = string.Join('\n', pendingComment).Trim('\n');
                    if (leading.Length == 0)
                    {
                        leading = null;
                    }
                }

                pendingComment.Clear();
            }

            ProtoToken token;
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    i++;
                }

                token = new ProtoToken(ProtoTokenKind.Identifier, source[start..i], line, column);
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < source.Length && char.IsAsciiDigit(source[i + 1])))
            {
                int start = i;
                bool isFloat = false;
                if (c == '0' && i + 1 < source.Length && (source[i + 1] is 'x' or 'X'))
                {
                    i += 2;
                    while (i < source.Length && char.IsAsciiHexDigit(source[i]))
                    {
                        i++;
                    }
                }
                else
                {
                    while (i < source.Length)
                    {
                        char d = source[i];
                        if (char.IsAsciiDigit(d))
                        {
                            i++;
                        }
                        else if (d == '.')
                        {
                            isFloat = true;
                            i++;
                        }
                        else if (d is 'e' or 'E')
                        {
                            isFloat = true;
                            i++;
                            if (i < source.Length && source[i] is '+' or '-')
                            {
                                i++;
                            }
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                if (i < source.Length && (char.IsAsciiLetter(source[i]) || source[i] == '_'))
                {
                    throw Error(path, line, column, $"invalid number '{source[start..(i + 1)]}'");
                }

                token = new ProtoToken(isFloat ? ProtoTokenKind.Float : ProtoTokenKind.Integer, source[start..i], line, column);
            }
            else if (c is '"' or '\'')
            {
                var builder = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= source.Length || source[i] == '\n')
                    {
                        throw Error(path, line, column, "unterminated string");
                    }

                    char s = source[i];
                    if (s == c)
                    {
                        i++;
                        break;
                    }

                    if (s == '\\')
                    {
                        i = ReadEscape(source, i + 1, builder, path, line, column);
                        continue;
                    }

                    builder.Append(s);
                    i++;
                }

                token = new ProtoToken(ProtoTokenKind.String, builder.ToString(), line, column);
            }
            else if ("{}[]()<>;=,.-+:".Contains(c))
            {
                token = new ProtoToken(ProtoTokenKind.Symbol, c.ToString(), line, column);
                i++;
            }
            else
            {
                throw Error(path, line, column, $"unexpected character '{c}'");
            }

            token.LeadingComment = leading;
            tokens.Add(token);
        }

        tokens.Add(new ProtoToken(ProtoTokenKind.End, "", line, 1));
        return tokens;
    }

    private static int ReadEscape(string source, int i, StringBuilder builder, string path, int line, int column)
    {
        if (i >= source.Length)
        {
            throw Error(path, line, column, "unterminated escape");
        }

        char e = source[i];
        switch (e)
        {
            case 'a': builder.Append('\a'); return i + 1;
            case 'b': builder.Append('\b'); return i + 1;
            case 'f': builder.Append('\f'); return i + 1;
            case 'n': builder.Append('\n'); return i + 1;
            case 'r': builder.Append('\r'); return i + 1;
            case 't': builder.Append('\t'); return i + 1;
            case 'v': builder.Append('\v'); return i + 1;
            case '\\': builder.Append('\\'); return i + 1;
            case '\'': builder.Append('\''); return i + 1;
            case '"': builder.Append('"'); return i + 1;
            case '?': builder.Append('?'); return i + 1;
            case 'x' or 'X':
            {
                int start = i + 1;
                int end = start;
                while (end < source.Length && end < start + 2 && char.IsAsciiHexDigit(source[end]))
                {
                    end++;
                }

                if (end == start)
                {
                    throw Error(path, line, column, "invalid hex escape");
                }

                builder.Append((char)int.Parse(source.AsSpan(start, end - start), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                return end;
            }

            case 'u' or 'U':
            {
                int digits = e == 'u' ? 4 : 8;
                if (i + digits >= source.Length ||
                    !int.TryParse(source.AsSpan(i + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value) ||
                    value is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
                {
                    throw Error(path, line, column, "invalid unicode escape");
                }

                builder.Append(char.ConvertFromUtf32(value));
                return i + 1 + digits;
            }

            default:
                if (e is >= '0' and <= '7')
                {
                    int end = i;
                    while (end < source.Length && end < i + 3 && source[end] is >= '0' and <= '7')
                    {
                        end++;
                    }

                    builder.Append((char)Convert.ToInt32(source[i..end], 8));
                    return end;
                }

                throw Error(path, line, column, $"invalid escape '\\{e}'");
        }
    }

    private static string StripOneSpace(string text) => text.StartsWith(' ') ? text[1..] : text;

    private static string AppendLine(string? existing, string text) => existing is null ? text : existing + "\n" + text;

    internal static ProtoParseException Error(string path, int line, int column, string message) =>
        new($"{path}({line},{column}): {message}");
}
