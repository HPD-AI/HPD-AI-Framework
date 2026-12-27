namespace HPD.Graph.Abstractions.Serialization;

/// <summary>
/// Deep clones node outputs. A clone has the values and types of the original: a step gets the same whether it is
/// handed the original or a copy.
/// </summary>
public static class OutputCloner
{
    /// <summary>
    /// Deep clones node outputs. Handles primitives, collections, dictionaries, and JsonElement values.
    /// </summary>
    /// <param name="outputs">Original outputs dictionary</param>
    /// <returns>Deep cloned dictionary with independent references</returns>
    public static Dictionary<string, object> DeepClone(Dictionary<string, object> outputs)
    {
        if (outputs == null || outputs.Count == 0)
            return new Dictionary<string, object>();

        var result = new Dictionary<string, object>(outputs.Count);
        foreach (var (key, value) in outputs)
        {
            result[key] = TypedValue.Copy(value, $"output '{key}'")!;
        }

        return result;
    }

    /// <summary>
    /// Deep clones with the same Native AOT-safe value restrictions as <see cref="DeepClone"/>.
    /// </summary>
    public static Dictionary<string, object> DeepCloneWithCircularRefs(
        Dictionary<string, object> outputs)
    {
        if (outputs == null || outputs.Count == 0)
            return new Dictionary<string, object>();

        return DeepClone(outputs);
    }

    /// <summary>
    /// Validates that outputs are serializable.
    /// Throws InvalidOperationException for non-serializable types.
    /// </summary>
    public static void ValidateSerializable(Dictionary<string, object> outputs)
    {
        if (outputs == null) return;

        foreach (var (key, value) in outputs)
        {
            if (value == null) continue;

            var type = value.GetType();

            // Check for known non-serializable types
            if (type == typeof(Stream) ||
                type.IsSubclassOf(typeof(Stream)) ||
                typeof(System.Data.Common.DbConnection).IsAssignableFrom(type) ||
                typeof(Delegate).IsAssignableFrom(type) ||
                type == typeof(CancellationToken) ||
                type == typeof(Task) ||
                type.IsSubclassOf(typeof(Task)))
            {
                throw new InvalidOperationException(
                    $"Output key '{key}' contains non-serializable type {type.Name}. " +
                    "Streams, database connections, delegates, cancellation tokens, and tasks cannot be cloned. " +
                    "Return value types or DTOs instead.");
            }

            // Recursively validate collections
            if (value is IEnumerable<object> enumerable && value is not string)
            {
                foreach (var item in enumerable)
                {
                    if (item != null)
                    {
                        ValidateValue(item, key);
                    }
                }
            }
        }
    }

    private static void ValidateValue(object value, string parentKey)
    {
        var type = value.GetType();

        if (type == typeof(Stream) ||
            type.IsSubclassOf(typeof(Stream)) ||
            typeof(System.Data.Common.DbConnection).IsAssignableFrom(type) ||
            typeof(Delegate).IsAssignableFrom(type) ||
            type == typeof(CancellationToken) ||
            type == typeof(Task) ||
            type.IsSubclassOf(typeof(Task)))
        {
            throw new InvalidOperationException(
                $"Output '{parentKey}' contains nested non-serializable type {type.Name}.");
        }
    }
}
