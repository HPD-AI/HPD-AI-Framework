#nullable enable

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// One parameter: <c>;name=value</c>, or <c>;name</c> when <see cref="Value"/> is null (a flag such as <c>;lr</c> or
/// <c>;rport</c>).
/// </summary>
/// <param name="Name">The parameter name as written.</param>
/// <param name="Value">The value, or null for a flag. Header parameter values are kept as written (quoted strings keep their
/// quotes); URI parameter values are %-decoded.</param>
public readonly record struct SipParameter(string Name, string? Value);

/// <summary>
/// An immutable, ordered parameter list. Names compare ASCII case-insensitively; values are kept as written for header
/// parameters and %-decoded for URI parameters and URI headers.
/// </summary>
public sealed class SipParameters : IReadOnlyList<SipParameter>
{
    private readonly SipParameter[] items;

    /// <summary>Creates a parameter list from <paramref name="parameters"/>, in order.</summary>
    /// <exception cref="ArgumentException">A name is empty or not a token.</exception>
    public SipParameters(IEnumerable<SipParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        items = parameters.ToArray();
        foreach (SipParameter parameter in items)
        {
            if (string.IsNullOrEmpty(parameter.Name))
            {
                throw new ArgumentException("Parameter names must not be empty.", nameof(parameters));
            }
        }
    }

    private SipParameters(SipParameter[] items, bool _)
    {
        this.items = items;
    }

    /// <summary>Gets the empty list.</summary>
    public static SipParameters Empty { get; } = new([], false);

    /// <inheritdoc />
    public int Count => items.Length;

    /// <inheritdoc />
    public SipParameter this[int index] => items[index];

    /// <summary>
    /// Gets the value of the first parameter named <paramref name="name"/>, or null when it is absent or a flag; use
    /// <see cref="Contains"/> to tell the two apart.
    /// </summary>
    public string? this[string name] => TryGetValue(name, out string? value) ? value : null;

    /// <summary>Gets whether a parameter named <paramref name="name"/> is present (with or without a value).</summary>
    public bool Contains(string name) => IndexOf(name) >= 0;

    /// <summary>Gets the value of the first parameter named <paramref name="name"/>; the value is null for a flag.</summary>
    public bool TryGetValue(string name, out string? value)
    {
        int index = IndexOf(name);
        value = index >= 0 ? items[index].Value : null;
        return index >= 0;
    }

    /// <summary>Gets the value of <paramref name="name"/> with surrounding quotes removed and quoted-pairs resolved.</summary>
    public string? GetUnquoted(string name)
    {
        string? value = this[name];
        return value is not null && value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? SipTextScanner.Unquote(value)
            : value;
    }

    /// <summary>Returns a copy where <paramref name="name"/> has <paramref name="value"/>: replaced in place when present, appended otherwise.</summary>
    public SipParameters With(string name, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        int index = IndexOf(name);
        SipParameter[] copy;
        if (index >= 0)
        {
            copy = (SipParameter[])items.Clone();
            copy[index] = new SipParameter(copy[index].Name, value);
        }
        else
        {
            copy = new SipParameter[items.Length + 1];
            items.CopyTo(copy, 0);
            copy[^1] = new SipParameter(name, value);
        }

        return new SipParameters(copy, false);
    }

    /// <summary>Returns a copy without any parameter named <paramref name="name"/>.</summary>
    public SipParameters Without(string name)
    {
        if (IndexOf(name) < 0)
        {
            return this;
        }

        SipParameter[] copy = items.Where(p => !string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return copy.Length == 0 ? Empty : new SipParameters(copy, false);
    }

    /// <inheritdoc />
    public IEnumerator<SipParameter> GetEnumerator() => ((IEnumerable<SipParameter>)items).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    /// <summary>Returns the list in header form: <c>;name=value</c> for each parameter, values as stored.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder();
        AppendHeaderForm(builder);
        return builder.ToString();
    }

    internal static SipParameters FromList(List<SipParameter>? list) =>
        list is null || list.Count == 0 ? Empty : new SipParameters(list.ToArray(), false);

    internal void AppendHeaderForm(StringBuilder builder)
    {
        foreach (SipParameter parameter in items)
        {
            builder.Append(';').Append(parameter.Name);
            if (parameter.Value is not null)
            {
                builder.Append('=').Append(parameter.Value);
            }
        }
    }

    internal void AppendUriForm(StringBuilder builder, bool headers)
    {
        SipEscapeSet set = headers ? SipEscapeSet.Header : SipEscapeSet.Parameter;
        for (int i = 0; i < items.Length; i++)
        {
            SipParameter parameter = items[i];
            builder.Append(headers ? (i == 0 ? '?' : '&') : ';');
            builder.Append(SipEscaping.Encode(parameter.Name, set));
            if (parameter.Value is not null || headers)
            {
                builder.Append('=').Append(SipEscaping.Encode(parameter.Value ?? string.Empty, set));
            }
        }
    }

    private int IndexOf(string name)
    {
        for (int i = 0; i < items.Length; i++)
        {
            if (string.Equals(items[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>
/// Scans the generic parameter lists of header values: <c>*( SEMI generic-param )</c> (RFC 3261 section 25.1).
/// </summary>
internal static class SipParameterSyntax
{
    /// <summary>The per-value parameter limit used when parsing header values on demand.</summary>
    public const int DefaultMaxParameters = 100;

    /// <summary>
    /// Scans parameters from the cursor until the end of the text, collecting them into <paramref name="output"/> when it is
    /// not null. In strict mode a value is a token, an IPv6 reference, or a quoted string (with ':' allowed for Via's IPv6
    /// <c>received</c>, RFC 5118 section 4.5); otherwise any run of chars other than <c>; , " &lt; &gt;</c> and whitespace
    /// is accepted. Returns false on malformed syntax or when <paramref name="maxParameters"/> is exceeded.
    /// </summary>
    /// <param name="scanner">The cursor; it must be at the end or at optional LWS followed by <c>;</c>.</param>
    /// <param name="strict">Whether to apply the RFC grammar strictly.</param>
    /// <param name="maxParameters">The parameter limit.</param>
    /// <param name="output">Receives the parameters, or null to validate only.</param>
    /// <param name="tag">Receives the range of the first <c>tag</c> value, or <see cref="SipTextRange.None"/>.</param>
    /// <param name="tooMany">Set when the failure is the parameter limit.</param>
    public static bool TryScan(
        ref SipTextScanner scanner,
        bool strict,
        int maxParameters,
        List<SipParameter>? output,
        out SipTextRange tag,
        out bool tooMany)
    {
        tag = SipTextRange.None;
        tooMany = false;
        int count = 0;
        while (true)
        {
            scanner.SkipLws();
            if (scanner.AtEnd)
            {
                return true;
            }

            if (!scanner.TryConsume(';'))
            {
                return false;
            }

            scanner.SkipLws();
            if (!scanner.TryReadToken(out SipTextRange name))
            {
                return false;
            }

            if (++count > maxParameters)
            {
                tooMany = true;
                return false;
            }

            SipTextRange value = SipTextRange.None;
            if (scanner.TryConsumeSeparator('='))
            {
                if (!TryScanValue(ref scanner, strict, out value))
                {
                    return false;
                }
            }

            ReadOnlySpan<char> text = scanner.Text;
            if (!tag.IsPresent && value.IsPresent && SipTextScanner.EqualsIgnoreCase(name.Slice(text), "tag"))
            {
                tag = value;
            }

            output?.Add(new SipParameter(name.Slice(text).ToString(), value.IsPresent ? value.Slice(text).ToString() : null));
        }
    }

    /// <summary>Scans one parameter value (see <see cref="TryScan"/>).</summary>
    public static bool TryScanValue(ref SipTextScanner scanner, bool strict, out SipTextRange value)
    {
        int start = scanner.Position;
        value = default;
        if (scanner.Current == '"')
        {
            return scanner.TryReadQuotedString(out value);
        }

        if (scanner.Current == '[')
        {
            int close = scanner.Remaining.IndexOf(']');
            if (close < 0 || !SipHost.IsValidIPv6(scanner.Remaining[1..close]))
            {
                return false;
            }

            scanner.Position += close + 1;
            value = new SipTextRange(start, close + 1);
            return true;
        }

        ReadOnlySpan<char> text = scanner.Text;
        int position = start;
        while (position < text.Length)
        {
            char c = text[position];
            bool ok = strict
                ? SipTextScanner.IsTokenChar(c) || c == ':'
                : c is not (';' or ',' or '"' or '<' or '>' or ' ' or '\t') && c >= 0x21;
            if (!ok)
            {
                break;
            }

            position++;
        }

        if (position == start)
        {
            return false;
        }

        scanner.Position = position;
        value = new SipTextRange(start, position - start);
        return true;
    }
}
