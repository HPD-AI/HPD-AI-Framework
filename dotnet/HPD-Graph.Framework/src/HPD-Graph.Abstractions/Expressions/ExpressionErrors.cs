namespace HPD.Graph.Abstractions.Expressions;

/// <summary>Why an expression failed. Each has a fixed wire name (<see cref="ExpressionErrors.Code"/>).</summary>
public enum ExpressionErrorCode
{
    /// <summary><c>type_mismatch</c>: an operand has the wrong type.</summary>
    TypeMismatch,

    /// <summary><c>missing_value</c>: an operand is null or its path does not exist.</summary>
    MissingValue,

    /// <summary><c>division_by_zero</c>: a division or remainder with a zero divisor.</summary>
    DivisionByZero,

    /// <summary><c>invalid_argument</c>: outside an operator's domain.</summary>
    InvalidArgument,

    /// <summary><c>number_out_of_range</c>: a magnitude above the largest finite double.</summary>
    NumberOutOfRange,

    /// <summary><c>limit_exceeded</c>: depth, node count, list length or evaluation time over its limit.</summary>
    LimitExceeded,

    /// <summary><c>unknown_operator</c>: no built-in operator or registered function has the name. Load time only.</summary>
    UnknownOperator,

    /// <summary><c>arity</c>: the wrong number of arguments, or a malformed options object. Load time only.</summary>
    Arity,

    /// <summary><c>invalid_reference</c>: a <c>${</c> without its closing <c>}</c>, or an empty <c>${}</c>. Load time only.</summary>
    InvalidReference,

    /// <summary><c>invalid_path</c>: a path that breaks the path grammar (<see cref="ExpressionPath"/>).</summary>
    InvalidPath
}

/// <summary>The wire names of <see cref="ExpressionErrorCode"/>.</summary>
public static class ExpressionErrors
{
    public const string TypeMismatch = "type_mismatch";
    public const string MissingValue = "missing_value";
    public const string DivisionByZero = "division_by_zero";
    public const string InvalidArgument = "invalid_argument";
    public const string NumberOutOfRange = "number_out_of_range";
    public const string LimitExceeded = "limit_exceeded";
    public const string UnknownOperator = "unknown_operator";
    public const string Arity = "arity";
    public const string InvalidReference = "invalid_reference";
    public const string InvalidPath = "invalid_path";

    public static string Code(ExpressionErrorCode code) => code switch
    {
        ExpressionErrorCode.TypeMismatch => TypeMismatch,
        ExpressionErrorCode.MissingValue => MissingValue,
        ExpressionErrorCode.DivisionByZero => DivisionByZero,
        ExpressionErrorCode.InvalidArgument => InvalidArgument,
        ExpressionErrorCode.NumberOutOfRange => NumberOutOfRange,
        ExpressionErrorCode.LimitExceeded => LimitExceeded,
        ExpressionErrorCode.UnknownOperator => UnknownOperator,
        ExpressionErrorCode.Arity => Arity,
        ExpressionErrorCode.InvalidReference => InvalidReference,
        ExpressionErrorCode.InvalidPath => InvalidPath,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };
}

/// <summary>An expression that produced no value.</summary>
public sealed class ExpressionException : Exception
{
    public ExpressionException(
        ExpressionErrorCode code,
        string message,
        string? @operator = null,
        string? limit = null,
        Exception? innerException = null)
        : base($"{ExpressionErrors.Code(code)}: {message}", innerException)
    {
        Code = code;
        Detail = message;
        Operator = @operator;
        Limit = limit;
    }

    /// <summary>The message without its code.</summary>
    public string Detail { get; }

    public ExpressionErrorCode Code { get; }

    /// <summary>The wire name of <see cref="Code"/>.</summary>
    public string CodeName => ExpressionErrors.Code(Code);

    /// <summary>The operator that failed, when one did.</summary>
    public string? Operator { get; }

    /// <summary>The limit that was exceeded, for <see cref="ExpressionErrorCode.LimitExceeded"/>.</summary>
    public string? Limit { get; }
}

/// <summary>Bounds on one expression. Exceeding one is <c>limit_exceeded</c>, naming it.</summary>
public sealed record ExpressionLimits
{
    public const string DepthName = "depth";
    public const string NodesName = "nodes";
    public const string SignificantDigitsName = "significantDigits";
    public const string ListLengthName = "listLength";
    public const string EvaluationTimeName = "evaluationTime";

    public static ExpressionLimits Default { get; } = new();

    /// <summary>How deeply expressions nest.</summary>
    public int Depth { get; init; } = 32;

    /// <summary>Operator nodes in one expression.</summary>
    public int Nodes { get; init; } = 256;

    /// <summary>Significant digits of a number an operator computes.</summary>
    public int SignificantDigits { get; init; } = 1000;

    /// <summary>Items in one list.</summary>
    public int ListLength { get; init; } = 100_000;

    /// <summary>Time to evaluate one expression.</summary>
    public TimeSpan EvaluationTime { get; init; } = TimeSpan.FromMilliseconds(100);
}
