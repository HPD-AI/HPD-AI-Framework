using System.Collections.Immutable;

namespace HPD.Agent;

internal static class ImmutableArrayExtensions
{
    /// <summary>Returns the index of the first item that satisfies <paramref name="match"/>, or -1.</summary>
    internal static int FindIndex<T>(this ImmutableArray<T> array, Func<T, bool> match)
    {
        for (var index = 0; index < array.Length; index++)
            if (match(array[index]))
                return index;
        return -1;
    }
}
