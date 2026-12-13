using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// The built-in HPD Graph operators a plan may use (048 6.4b follow-up). The default is every built-in operator except the
/// math extras (powers, trigonometry, bit and integer operations), which are opt-in because a plan seldom needs them and each
/// one costs schema size. Host functions are not part of the set: they are always available. The schema composer, the
/// checker and the repair all take the same set, so an operator the model is not shown is also one the checker refuses.
/// <c>default</c> is <see cref="Default"/>.
/// </summary>
/// <param name="IncludeMathExtras">Whether the <see cref="MathExtras"/> operators are enabled.</param>
internal readonly record struct ToolGraphOperatorSet(bool IncludeMathExtras)
{
    /// <summary>The operators of the opt-in math group. <c>isEven</c> and <c>isOdd</c> are conditions and stay in the default.</summary>
    public static IReadOnlyList<string> MathExtras { get; } =
    [
        // Power
        "pow", "sqrt", "cbrt", "exp", "ln", "log10", "log2", "log", "hypot",
        // Trigonometry
        "sin", "cos", "tan", "asin", "acos", "atan", "sinh", "cosh", "tanh", "atan2", "degrees", "radians", "pi", "e",
        // Bit
        "bitAnd", "bitOr", "bitXor", "bitNot", "shiftLeft", "shiftRight",
        // Integer
        "gcd", "lcm", "factorial",
    ];

    private static readonly HashSet<string> MathExtraNames = new(MathExtras, StringComparer.Ordinal);

    /// <summary>Every built-in operator except the math extras.</summary>
    public static ToolGraphOperatorSet Default => default;

    /// <summary>Every built-in operator.</summary>
    public static ToolGraphOperatorSet WithMathExtras => new(true);

    /// <summary>Whether <paramref name="name"/> is a built-in operator that is enabled.</summary>
    public bool Contains(string name) => ExpressionOperators.Descriptor(name) is not null && !IsDisabled(name);

    /// <summary>Whether <paramref name="name"/> is a built-in operator that exists but is not enabled.</summary>
    public bool IsDisabled(string name) => !IncludeMathExtras && MathExtraNames.Contains(name);

    /// <summary>The enabled built-in operators, in the order of <see cref="ExpressionOperators.Descriptors"/>.</summary>
    public IEnumerable<OperatorDescriptor> Descriptors()
    {
        var set = this;
        return ExpressionOperators.Descriptors.Where(descriptor => !set.IsDisabled(descriptor.Name));
    }
}
