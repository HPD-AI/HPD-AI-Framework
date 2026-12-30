namespace HPD.ML.Core;

using System.Collections.Frozen;
using System.Collections.Immutable;

/// <summary>
/// A step's own copy of what it was given. What a step derives from a schema is kept, so what it was made with must not
/// change under it.
/// </summary>
internal static class Owned
{
    public static Dictionary<TKey, TValue> Copy<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> given)
        where TKey : notnull
        => new(given, given switch // how it compares its keys comes along
        {
            Dictionary<TKey, TValue> map => map.Comparer,
            FrozenDictionary<TKey, TValue> map => map.Comparer,
            ImmutableDictionary<TKey, TValue> map => map.KeyComparer,
            _ => null
        });
}
