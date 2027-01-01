namespace Rates;

/// <summary>Remembers what was worked out before.</summary>
public sealed class Memo<TKey, TValue> where TKey : notnull
{
    private readonly Dictionary<TKey, TValue> _known = [];

    public TValue Get(TKey key, Func<TValue> compute)
    {
        if (!_known.TryGetValue(key, out var value))
            _known[key] = value = compute();
        return value;
    }
}
