using C = HPD.Graph.Abstractions.Expressions.OperatorCategory;
using T = HPD.Graph.Abstractions.Expressions.ExpressionTypes;
using Op = HPD.Graph.Abstractions.Expressions.ExpressionOperatorAttribute;
using Option = HPD.Graph.Abstractions.Expressions.ExpressionOptionAttribute;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// The built-in operators. Each is a constant holding its name, declared by an <see cref="ExpressionOperatorAttribute"/>
/// and any <see cref="ExpressionOptionAttribute"/>s, so that source generators can enumerate them from metadata.
/// <see cref="Descriptors"/> and <see cref="Find"/> are generated from the same attributes.
/// </summary>
/// <remarks>
/// An operand that is null, or a path that does not exist, is <c>missing_value</c>, unless the operand's type includes
/// <see cref="ExpressionTypes.Null"/> (null is accepted) or the operator accepts missing values (both are).
/// </remarks>
public static partial class ExpressionOperators
{
    private const string IgnoreCase = "ignoreCase";
    private const string IgnoreCaseDescription = "Compare text ignoring case (ordinal).";

    // ===== Comparison =====

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Value], Symbol = "==",
        Description = "Whether two values are equal; lists and objects compare deeply. Values of different types are type_mismatch.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public new const string Equals = "equals";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Value], Symbol = "!=",
        Description = "Whether two values differ; the negation of equals.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string NotEquals = "notEquals";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Ordered], Symbol = ">",
        Description = "Whether the first value is greater than the second. Both are numbers, text, date-times, dates or durations of one type.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Gt = "gt";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Ordered], Symbol = ">=",
        Description = "Whether the first value is greater than or equal to the second.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Gte = "gte";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Ordered], Symbol = "<",
        Description = "Whether the first value is less than the second.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Lt = "lt";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Ordered], Symbol = "<=",
        Description = "Whether the first value is less than or equal to the second.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Lte = "lte";

    [Op(C.Comparison, 3, 3, T.Boolean, Operands = [T.Ordered],
        Description = "Whether a value lies between a low and a high value, both included.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Between = "between";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Any], AcceptsMissing = true,
        Description = "Whether the value exists and is not null.")]
    public const string Exists = "exists";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Any], AcceptsMissing = true,
        Description = "Whether the value is missing or null.")]
    public const string NotExists = "notExists";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Any], AcceptsMissing = true,
        Description = "Whether the value is null or missing.")]
    public const string IsNull = "isNull";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Text | T.List | T.Object],
        Description = "Whether text is blank, or a list or object has nothing in it.")]
    public const string IsEmpty = "isEmpty";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Text | T.List | T.Object],
        Description = "Whether text has a character that is not white space, or a list or object has something in it.")]
    public const string IsNotEmpty = "isNotEmpty";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Boolean], Description = "Whether a boolean is true.")]
    public const string IsTrue = "isTrue";

    [Op(C.Comparison, 1, 1, T.Boolean, Operands = [T.Boolean], Description = "Whether a boolean is false.")]
    public const string IsFalse = "isFalse";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Value, T.List],
        Description = "Whether a value equals one of the items of a list.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string In = "in";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Value, T.List],
        Description = "Whether a value equals none of the items of a list.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string NotIn = "notIn";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text | T.List, T.Value],
        Description = "Whether text contains other text, or a list has an item equal to a value.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string Contains = "contains";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text | T.List, T.List],
        Description = "Whether text or a list contains at least one of the items of a list.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string ContainsAny = "containsAny";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text | T.List, T.List],
        Description = "Whether text or a list contains every item of a list.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string ContainsAll = "containsAll";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text], Description = "Whether text starts with other text.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string StartsWith = "startsWith";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text], Description = "Whether text ends with other text.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string EndsWith = "endsWith";

    [Op(C.Comparison, 2, 2, T.Boolean, Operands = [T.Text],
        Description = "Whether text matches a .NET regular expression. A pattern that does not parse is invalid_argument.")]
    [Option("options", T.Text, "Regular expression options, comma separated.",
        Values = ["ignoreCase", "multiline", "singleline", "explicitCapture", "ignorePatternWhitespace"])]
    public const string Matches = "matches";

    // ===== Logic =====

    [Op(C.Logic, 1, Op.Variadic, T.Boolean, Operands = [T.Boolean], Symbol = "and",
        Description = "Whether every condition holds. Stops at the first that does not.")]
    public const string All = "all";

    [Op(C.Logic, 1, Op.Variadic, T.Boolean, Operands = [T.Boolean], Symbol = "or",
        Description = "Whether at least one condition holds. Stops at the first that does.")]
    public const string Any = "any";

    [Op(C.Logic, 1, 1, T.Boolean, Operands = [T.Boolean], Symbol = "not", Description = "The negation of a condition.")]
    public const string Not = "not";

    // ===== Text =====

    [Op(C.Text, 1, Op.Variadic, T.Text, Operands = [T.Text], Description = "The texts joined end to end.")]
    public const string Concat = "concat";

    [Op(C.Text, 1, 1, T.Text, Operands = [T.Text], Description = "Text in lower case (invariant).")]
    public const string Lower = "lower";

    [Op(C.Text, 1, 1, T.Text, Operands = [T.Text], Description = "Text in upper case (invariant).")]
    public const string Upper = "upper";

    [Op(C.Text, 1, 1, T.Text, Operands = [T.Text], Description = "Text without leading and trailing white space.")]
    public const string Trim = "trim";

    [Op(C.Text, 2, 3, T.Text, Operands = [T.Text, T.Number, T.Number],
        Description = "Part of text: from a start index, of a length or to the end. Indexes count UTF-16 code units from 0.")]
    public const string Substring = "substring";

    [Op(C.Text, 2, 2, T.List, Operands = [T.Text, T.Text],
        Description = "Text split at each occurrence of a separator.")]
    public const string Split = "split";

    [Op(C.Text, 2, 2, T.Text, Operands = [T.List, T.Text],
        Description = "A list of texts joined with a separator.")]
    public const string Join = "join";

    [Op(C.Text, 3, 3, T.Text, Operands = [T.Text],
        Description = "Text with every occurrence of a text replaced by another.")]
    public const string Replace = "replace";

    [Op(C.Text, 2, 3, T.Text, Operands = [T.Text, T.Number, T.Text],
        Description = "Text padded at the start to a length, with spaces or the given text.")]
    public const string PadStart = "padStart";

    [Op(C.Text, 2, 3, T.Text, Operands = [T.Text, T.Number, T.Text],
        Description = "Text padded at the end to a length, with spaces or the given text.")]
    public const string PadEnd = "padEnd";

    [Op(C.Text, 2, 2, T.Number, Operands = [T.Text],
        Description = "The index of the first occurrence of a text in another, or -1.")]
    [Option(IgnoreCase, T.Boolean, IgnoreCaseDescription)]
    public const string IndexOf = "indexOf";

    // ===== Lists =====

    [Op(C.List, 0, Op.Variadic, T.List, Operands = [T.Any],
        Description = "A list of the values of its operands, which may be null.")]
    public const string List = "list";
}
