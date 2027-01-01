using System.Runtime.CompilerServices;

namespace HPD.ML.Abstractions;

/// <summary>What an expression node does to its <see cref="Expr.Operands"/>.</summary>
public enum ExprOp
{
    Column, Literal, Add, Subtract, Multiply, Divide, Negate, Convert,
    Less, LessOrEqual, Greater, GreaterOrEqual, Is, IsNot, IsMissing, And, Or, Not
}

/// <summary>
/// A computation over the columns of a batch, as plain objects: a source can look at it, and it needs no reflection.
/// A missing operand gives a missing result, except for <c>IsMissing</c>, and for and and or, where the other side
/// may settle the answer. NaN compares as in .NET.
/// </summary>
public abstract partial class Expr
{
    private protected Expr(ExprOp op, Expr[] operands) => (Op, Operands) = (op, operands);

    public ExprOp Op { get; }
    public IReadOnlyList<Expr> Operands { get; }

    /// <summary>The names of the columns it reads.</summary>
    public IEnumerable<string> ColumnNames
        => this is IColumnName named ? [named.Name] : Operands.SelectMany(o => o.ColumnNames).Distinct();

    /// <summary>Checks the names and types against a schema and gives the type of the result.</summary>
    /// <exception cref="KeyNotFoundException">A column is not there.</exception>
    /// <exception cref="InvalidOperationException">A column is of another type than the expression takes it to be.</exception>
    public abstract DataType Bind(DataSchema schema);

    /// <summary>The result over a batch, which the caller owns and disposes.</summary>
    public ColumnData Evaluate(ColumnBatch batch, BatchPool? pool = null)
    {
        Bind(batch.Schema);
        return Run(batch, pool ?? BatchPool.Shared);
    }

    internal abstract ColumnData Run(ColumnBatch batch, BatchPool pool);
}

internal interface IColumnName
{
    string Name { get; }
}

/// <summary>An expression whose result is a <typeparamref name="T"/>.</summary>
public abstract class Expr<T> : Expr
{
    private protected Expr(ExprOp op, params Expr[] operands) : base(op, operands) { }

    // Not "==": two expressions are compared row by row, and the objects stay comparable as objects.
    /// <summary>Equal. False for NaN and missing for a missing value.</summary>
    [OverloadResolutionPriority(1)]     // a ColumnName<string> is also a string
    public Expr<bool> Is(Expr<T> other) => new Equality<T>(ExprOp.Is, this, other);
    public Expr<bool> Is(T value) => Is(new Literal<T>(value));

    /// <summary>Not equal. True for NaN and missing for a missing value.</summary>
    [OverloadResolutionPriority(1)]
    public Expr<bool> IsNot(Expr<T> other) => new Equality<T>(ExprOp.IsNot, this, other);
    public Expr<bool> IsNot(T value) => IsNot(new Literal<T>(value));

    /// <summary>Whether there is no value. NaN is a value.</summary>
    public Expr<bool> IsMissing => new Missing(this);

    /// <summary>The number as another type; an error for a value that does not fit it.</summary>
    public Expr<TTo> As<TTo>() where TTo : unmanaged, System.Numerics.INumber<TTo> => new Conversion<T, TTo>(this);
}

/// <summary>
/// The name of a column that holds <typeparamref name="T"/>: a number, bool, string, DateTime, DateOnly, TimeOnly,
/// decimal, Guid, byte[] for bytes, T[] for a vector, <see cref="Category"/> or <see cref="Sparse{T}"/>.
/// </summary>
public sealed class ColumnName<T> : Expr<T>, IColumnName
{
    public ColumnName(string name) : base(ExprOp.Column)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
    }

    public string Name { get; }

    public static implicit operator ColumnName<T>(string name) => new(name);
    public static implicit operator string(ColumnName<T> name) => name.Name;

    public override DataType Bind(DataSchema schema)
    {
        var type = schema[Name].Type;
        if (!Holds(type))
            throw new InvalidOperationException(
                $"Column '{Name}' holds {type}, but the expression takes it to be {typeof(T).Name}. Name it with the type it holds.");
        return type;
    }

    private static bool Holds(DataType type)
        => typeof(T) == typeof(string) ? type.Kind is DataKind.Text or DataKind.Categorical
        : typeof(T) == typeof(byte[]) ? type.Kind == DataKind.Bytes
        : typeof(T) == typeof(Category) ? type.Kind == DataKind.Categorical
        : ColumnData.KindOf<T>() is { } kind ? type.Kind == kind
        : typeof(T).IsArray ? type.Kind == DataKind.Vector && type.Element!.Storage == typeof(T).GetElementType()
        : typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(Sparse<>)
            ? type.Kind == DataKind.Sparse && typeof(T).GenericTypeArguments[0] == type.Element!.Storage
        : type.Storage == typeof(T) && type.Kind is >= DataKind.Bool and <= DataKind.Float64;

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool) => batch[Name].Retain();

    public override string ToString() => Name;
}

/// <summary>
/// The name of a column whose type is not said. It selects columns, and is a name wherever text is; to filter or
/// compute with it, name it with its type.
/// </summary>
public sealed class ColumnName : Expr, IColumnName
{
    public ColumnName(string name) : base(ExprOp.Column, [])
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
    }

    public string Name { get; }

    public static implicit operator ColumnName(string name) => new(name);
    public static implicit operator string(ColumnName name) => name.Name;

    public override DataType Bind(DataSchema schema) => schema[Name].Type;

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool) => batch[Name].Retain();

    public override string ToString() => Name;
}

/// <summary>A value written into an expression.</summary>
public sealed class Literal<T> : Expr<T>
{
    public Literal(T value) : base(ExprOp.Literal)
    {
        if (value is null)
            throw new ArgumentNullException(nameof(value), "A literal cannot be missing. Use IsMissing to ask for missing values.");
        Value = value;
    }

    public T Value { get; }

    public override DataType Bind(DataSchema schema) => Values.TypeOf(Value);
    internal override ColumnData Run(ColumnBatch batch, BatchPool pool) => Values.Repeat(Value, batch.Rows, pool);

    public override string ToString() => Value?.ToString() ?? "";
}
