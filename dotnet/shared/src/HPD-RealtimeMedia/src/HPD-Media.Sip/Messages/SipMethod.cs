#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace HPD.Media.Sip;

/// <summary>
/// A SIP request method (RFC 3261 section 7.1). Methods are case-sensitive tokens; the methods this stack knows are
/// static instances that share one string, and extension methods keep their token as written.
/// </summary>
public readonly struct SipMethod : IEquatable<SipMethod>
{
    private readonly string? name;

    private SipMethod(string name, bool isKnown)
    {
        this.name = name;
        IsKnown = isKnown;
    }

    /// <summary>Gets INVITE (RFC 3261).</summary>
    public static SipMethod Invite { get; } = new("INVITE", true);

    /// <summary>Gets ACK (RFC 3261).</summary>
    public static SipMethod Ack { get; } = new("ACK", true);

    /// <summary>Gets BYE (RFC 3261).</summary>
    public static SipMethod Bye { get; } = new("BYE", true);

    /// <summary>Gets CANCEL (RFC 3261).</summary>
    public static SipMethod Cancel { get; } = new("CANCEL", true);

    /// <summary>Gets OPTIONS (RFC 3261).</summary>
    public static SipMethod Options { get; } = new("OPTIONS", true);

    /// <summary>Gets REGISTER (RFC 3261).</summary>
    public static SipMethod Register { get; } = new("REGISTER", true);

    /// <summary>Gets PRACK (RFC 3262).</summary>
    public static SipMethod Prack { get; } = new("PRACK", true);

    /// <summary>Gets UPDATE (RFC 3311).</summary>
    public static SipMethod Update { get; } = new("UPDATE", true);

    /// <summary>Gets INFO (RFC 6086).</summary>
    public static SipMethod Info { get; } = new("INFO", true);

    /// <summary>Gets REFER (RFC 3515).</summary>
    public static SipMethod Refer { get; } = new("REFER", true);

    /// <summary>Gets NOTIFY (RFC 6665).</summary>
    public static SipMethod Notify { get; } = new("NOTIFY", true);

    /// <summary>Gets SUBSCRIBE (RFC 6665).</summary>
    public static SipMethod Subscribe { get; } = new("SUBSCRIBE", true);

    /// <summary>Gets MESSAGE (RFC 3428).</summary>
    public static SipMethod Message { get; } = new("MESSAGE", true);

    /// <summary>Gets PUBLISH (RFC 3903).</summary>
    public static SipMethod Publish { get; } = new("PUBLISH", true);

    /// <summary>Gets the method token; empty for the default value.</summary>
    public string Name => name ?? string.Empty;

    /// <summary>Gets whether this is one of the static methods above (as opposed to an extension method).</summary>
    public bool IsKnown { get; }

    /// <summary>Gets whether this is the default value, which names no method.</summary>
    public bool IsDefault => name is null;

    /// <summary>
    /// Parses a method token (RFC 3261 section 25.1). Matching is case-sensitive: <c>invite</c> is an extension method,
    /// not INVITE. Known methods allocate nothing.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> token, out SipMethod method)
    {
        if (TryGetKnown(token, out method))
        {
            return true;
        }

        if (!SipTextScanner.IsToken(token))
        {
            method = default;
            return false;
        }

        method = new SipMethod(token.ToString(), false);
        return true;
    }

    /// <summary>Parses a method token or throws <see cref="FormatException"/>.</summary>
    public static SipMethod Parse(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return TryParse(token, out SipMethod method) ? method : throw new FormatException($"'{token}' is not a SIP method token.");
    }

    /// <summary>Returns the known method spelled exactly as <paramref name="token"/>.</summary>
    internal static bool TryGetKnown(ReadOnlySpan<char> token, out SipMethod method)
    {
        method = token.Length switch
        {
            3 when token.SequenceEqual("ACK") => Ack,
            3 when token.SequenceEqual("BYE") => Bye,
            4 when token.SequenceEqual("INFO") => Info,
            5 when token.SequenceEqual("PRACK") => Prack,
            5 when token.SequenceEqual("REFER") => Refer,
            6 when token.SequenceEqual("INVITE") => Invite,
            6 when token.SequenceEqual("CANCEL") => Cancel,
            6 when token.SequenceEqual("UPDATE") => Update,
            6 when token.SequenceEqual("NOTIFY") => Notify,
            7 when token.SequenceEqual("OPTIONS") => Options,
            7 when token.SequenceEqual("MESSAGE") => Message,
            7 when token.SequenceEqual("PUBLISH") => Publish,
            8 when token.SequenceEqual("REGISTER") => Register,
            9 when token.SequenceEqual("SUBSCRIBE") => Subscribe,
            _ => default
        };
        return !method.IsDefault;
    }

    /// <summary>Gets whether this method equals the method spelled by <paramref name="token"/> (case-sensitive).</summary>
    public bool Equals(ReadOnlySpan<char> token) => Name.AsSpan().SequenceEqual(token);

    /// <inheritdoc />
    public bool Equals(SipMethod other) => string.Equals(name, other.name, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is SipMethod other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => name is null ? 0 : StringComparer.Ordinal.GetHashCode(name);

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>Compares two methods (case-sensitive).</summary>
    public static bool operator ==(SipMethod left, SipMethod right) => left.Equals(right);

    /// <summary>Compares two methods (case-sensitive).</summary>
    public static bool operator !=(SipMethod left, SipMethod right) => !left.Equals(right);
}
