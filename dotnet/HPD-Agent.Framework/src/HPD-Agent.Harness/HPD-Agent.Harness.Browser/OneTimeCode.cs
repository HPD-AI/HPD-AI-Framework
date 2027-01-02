using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>The codes of an authenticator app (RFC 6238), from the key that a site shows when it is set up: its letters, or the whole <c>otpauth://</c> address of the picture.</summary>
internal sealed class OneTimeCode
{
    private readonly byte[] _key;
    private readonly int _digits = 6, _period = 30;
    private readonly string _hash = "SHA1";

    /// <exception cref="FormatException">It is no such key.</exception>
    public OneTimeCode(string key)
    {
        if (key.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(key, UriKind.Absolute, out var uri) || uri.Host != "totp") throw new FormatException("Not an address of codes by the clock.");
            var said = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(static p => p.Split('=', 2)).Where(static p => p.Length == 2)
                .GroupBy(static p => p[0].ToLowerInvariant()).ToDictionary(static g => g.Key, static g => Uri.UnescapeDataString(g.First()[1]));
            key = said.GetValueOrDefault("secret") ?? throw new FormatException("It has no secret.");
            if (said.TryGetValue("digits", out var digits) && !(int.TryParse(digits, CultureInfo.InvariantCulture, out _digits) && _digits is >= 6 and <= 8)) throw new FormatException("It has an odd number of digits.");
            if (said.TryGetValue("period", out var period) && !(int.TryParse(period, CultureInfo.InvariantCulture, out _period) && _period is > 0 and <= 300)) throw new FormatException("It has an odd period.");
            _hash = said.GetValueOrDefault("algorithm")?.ToUpperInvariant() ?? _hash;
        }
        _key = Base32(key);
        if (_key.Length == 0) throw new FormatException("It is empty.");
    }

    public TimeSpan Left(DateTimeOffset now) => TimeSpan.FromMilliseconds(_period * 1000L - now.ToUnixTimeMilliseconds() % (_period * 1000L));

    [SuppressMessage("Security", "CA5350", Justification = "The standard has it so, and it is no weakness there.")]
    public string At(DateTimeOffset now)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, now.ToUnixTimeSeconds() / _period);
        var hash = _hash switch { "SHA1" => HMACSHA1.HashData(_key, counter), "SHA256" => HMACSHA256.HashData(_key, counter), "SHA512" => HMACSHA512.HashData(_key, counter), _ => throw new FormatException("It has an odd algorithm.") };
        var code = BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(hash[^1] & 15)) & 0x7FFFFFFF;
        return (code % (uint)Math.Pow(10, _digits)).ToString(CultureInfo.InvariantCulture).PadLeft(_digits, '0');
    }

    private static byte[] Base32(string letters)
    {
        List<byte> bytes = [];
        var (bits, count) = (0, 0);
        foreach (var c in letters)
        {
            if (c is ' ' or '-' or '=') continue;
            var value = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
            if (value < 0) throw new FormatException("It has other letters than such a key.");
            (bits, count) = (bits << 5 | value, count + 5);
            if (count >= 8) { count -= 8; bytes.Add((byte)(bits >> count)); bits &= (1 << count) - 1; }
        }
        return [.. bytes];
    }
}
