using System.Text;

namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>C# naming for generated code, following the conventions of protoc's C# generator.</summary>
public static class CSharpNames
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    public static bool IsIdentifier(string text) =>
        text.Length > 0 &&
        (char.IsAsciiLetter(text[0]) || text[0] == '_') &&
        text.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>A field or oneof name in PascalCase: <c>mid_to_track_id</c> becomes <c>MidToTrackId</c>.</summary>
    public static string ToPascalCase(string protoName)
    {
        var builder = new StringBuilder(protoName.Length);
        bool capitalizeNext = true;
        foreach (char c in protoName)
        {
            if (char.IsAsciiLetterLower(c))
            {
                builder.Append(capitalizeNext ? char.ToUpperInvariant(c) : c);
                capitalizeNext = false;
            }
            else if (char.IsAsciiLetterUpper(c))
            {
                builder.Append(c);
                capitalizeNext = false;
            }
            else if (char.IsAsciiDigit(c))
            {
                builder.Append(c);
                capitalizeNext = true;
            }
            else
            {
                capitalizeNext = true;
            }
        }

        string result = builder.ToString();
        return result.Length > 0 && char.IsAsciiDigit(result[0]) ? "_" + result : result;
    }

    /// <summary>
    /// An enum value name: the enum's name is removed as a prefix when present (ignoring case and
    /// underscores), then the SHOUTY_CASE rest becomes PascalCase: <c>SIPTransport.SIP_TRANSPORT_TCP</c> is <c>Tcp</c>.
    /// </summary>
    public static string ToEnumValueName(string enumName, string valueName)
    {
        string stripped = RemovePrefix(enumName, valueName);
        var builder = new StringBuilder(stripped.Length);
        char previous = '_';
        foreach (char current in stripped)
        {
            if (!char.IsAsciiLetterOrDigit(current))
            {
                previous = current;
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(previous) || char.IsAsciiDigit(previous))
            {
                builder.Append(char.ToUpperInvariant(current));
            }
            else if (char.IsAsciiLetterLower(previous))
            {
                builder.Append(current);
            }
            else
            {
                builder.Append(char.ToLowerInvariant(current));
            }

            previous = current;
        }

        string result = builder.ToString();
        return result.Length > 0 && char.IsAsciiDigit(result[0]) ? "_" + result : result;
    }

    /// <summary>The proto3 JSON name: <c>mid_to_track_id</c> becomes <c>midToTrackId</c>.</summary>
    public static string ToJsonName(string protoName)
    {
        var builder = new StringBuilder(protoName.Length);
        bool capitalizeNext = false;
        foreach (char c in protoName)
        {
            if (c == '_')
            {
                capitalizeNext = true;
            }
            else if (capitalizeNext)
            {
                builder.Append(char.ToUpperInvariant(c));
                capitalizeNext = false;
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Escapes a C# keyword with <c>@</c>.</summary>
    public static string Escape(string identifier) => Keywords.Contains(identifier) ? "@" + identifier : identifier;

    private static string RemovePrefix(string prefix, string value)
    {
        string normalized = prefix.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        int prefixIndex = 0;
        int valueIndex = 0;
        while (prefixIndex < normalized.Length && valueIndex < value.Length)
        {
            if (value[valueIndex] == '_')
            {
                valueIndex++;
                continue;
            }

            if (char.ToLowerInvariant(value[valueIndex]) != normalized[prefixIndex])
            {
                return value;
            }

            prefixIndex++;
            valueIndex++;
        }

        if (prefixIndex < normalized.Length)
        {
            return value;
        }

        while (valueIndex < value.Length && value[valueIndex] == '_')
        {
            valueIndex++;
        }

        return valueIndex == value.Length ? value : value[valueIndex..];
    }
}
