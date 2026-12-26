namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A value that is too large to keep for every row, such as a photo. A row holds what is needed to read it, and reads
/// it whenever someone asks for the value itself.
/// </summary>
/// <remarks>
/// Steps that only pass a column on use <see cref="Of"/>, so that nothing is read. Someone who needs the value more
/// than once asks a row for a LateValue, keeps that, and reads it each time. Several threads may do so at once.
/// </remarks>
public abstract class LateValue
{
    /// <summary>The value, of the type that the schema declares.</summary>
    public abstract object Read();

    /// <summary>Throws if it surely cannot be read, for example because a file is missing. Much faster than reading.</summary>
    public virtual void Check() { }

    /// <summary>What a row holds in a column, to pass it on: the LateValue if it is one, and otherwise the value.</summary>
    public static object? Of(IRow row, string column)
        => row.TryGetValue<LateValue>(column, out var late) ? late : row.GetValue<object?>(column);
}
