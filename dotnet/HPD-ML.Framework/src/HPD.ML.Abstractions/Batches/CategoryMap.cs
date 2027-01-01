using System.Text;

namespace HPD.ML.Abstractions;

/// <summary>What the codes of a categorical column mean: code 0 is the first value. It never changes.</summary>
public sealed class CategoryMap
{
    private readonly string[] _values;
    private readonly byte[][] _utf8;
    private readonly Dictionary<string, int> _codes;

    public CategoryMap(params IEnumerable<string> values)
    {
        _values = [.. values];
        _codes = new(_values.Length, StringComparer.Ordinal);
        for (int i = 0; i < _values.Length; i++)
            if (!_codes.TryAdd(_values[i], i))
                throw new ArgumentException($"The category '{_values[i]}' is listed twice. Each value has one code.");
        _utf8 = [.. _values.Select(Encoding.UTF8.GetBytes)];
    }

    public int Count => _values.Length;
    public string this[int code] => _values[code];
    public ReadOnlySpan<byte> Utf8(int code) => _utf8[code];
    public bool TryGetCode(string value, out int code) => _codes.TryGetValue(value, out code);
    internal bool SameAs(CategoryMap? other) => ReferenceEquals(this, other) || other is not null && _values.AsSpan().SequenceEqual(other._values);
}
