namespace HPD.ML.Core;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// The answer for one row: all output columns, asked by name with the type that each holds, as in
/// <c>answer.Get&lt;float&gt;("Score")</c>. It is ordinary .NET memory: keep it as long as you like, and there is nothing
/// to dispose.
/// </summary>
/// <remarks>
/// Types are exact. A column of numbers, yes or no, dates or times is asked as its .NET type (float, bool, DateTime,
/// DateOnly, TimeOnly, decimal, Guid and so on), text and categories as string, bytes as byte[], and a vector or list as
/// an array, such as float[], which is a copy of its own; float?[] where some values in it are missing. A large value,
/// such as a photo, is read each time it is asked for, and asked as what it reads as.
/// </remarks>
public sealed class Prediction
{
    private readonly Table _row;

    internal Prediction(Table row) => _row = row;

    public DataSchema Schema => _row.Schema;

    /// <summary>The value of a column.</summary>
    /// <exception cref="KeyNotFoundException">There is no such column.</exception>
    /// <exception cref="InvalidOperationException">The column holds another type, or the value is missing.</exception>
    public T Get<T>(string column)
    {
        var data = Data(column);
        return RowValues.TryRead(data, 0, column, out T? value) ? value! : throw Missing(data, column);
    }

    /// <inheritdoc cref="Get{T}(string)"/>
    public T Get<T>(ColumnName<T> column) => Get<T>(column.Name);

    /// <summary>The category's value.</summary>
    /// <inheritdoc cref="Get{T}(string)" path="/exception"/>
    public string Get(ColumnName<Category> column) => Get<string>(column.Name);

    /// <summary>False if the value is missing, or a vector or list has missing values that T cannot hold.</summary>
    /// <exception cref="KeyNotFoundException">There is no such column.</exception>
    /// <exception cref="InvalidOperationException">The column holds another type.</exception>
    public bool TryGet<T>(string column, [MaybeNullWhen(false)] out T value) => RowValues.TryRead(Data(column), 0, column, out value);

    /// <inheritdoc cref="TryGet{T}(string, out T)"/>
    public bool TryGet<T>(ColumnName<T> column, [MaybeNullWhen(false)] out T value) => TryGet<T>(column.Name, out value);

    /// <inheritdoc cref="TryGet{T}(string, out T)"/>
    [OverloadResolutionPriority(1)]    // out var would fit an out Category as well
    public bool TryGet(ColumnName<Category> column, [MaybeNullWhen(false)] out string value) => TryGet<string>(column.Name, out value);

    public bool IsMissing(string column) => Data(column).IsMissing(0);

    public bool IsMissing<T>(ColumnName<T> column) => IsMissing(column.Name);

    /// <summary>The row as data: a table of one row, to apply, save or read as any other.</summary>
    public Table ToTable() => _row;

    private ColumnData Data(string column) => _row.Batches[0][column];

    private static InvalidOperationException Missing(ColumnData data, string column) => new(data.IsMissing(0)
        ? $"The answer has no value in column '{column}'. Ask with IsMissing or TryGet first."
        : RowValues.Gaps(data, column));
}
