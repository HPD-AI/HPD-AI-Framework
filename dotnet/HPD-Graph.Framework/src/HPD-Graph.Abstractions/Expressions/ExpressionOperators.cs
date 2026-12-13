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

    // ===== Arithmetic =====

    private const string Modes = "halfAwayFromZero, halfEven, halfUp, halfDown, up, down, ceiling or floor";

    [Op(C.Arithmetic, 1, Op.Variadic, T.Number, Operands = [T.Number], Symbol = "+",
        Description = "The sum of numbers, exact.")]
    public const string Add = "add";

    [Op(C.Arithmetic, 2, 2, T.Number, Operands = [T.Number], Symbol = "-",
        Description = "The difference of two numbers, exact.")]
    public const string Sub = "sub";

    [Op(C.Arithmetic, 1, Op.Variadic, T.Number, Operands = [T.Number], Symbol = "*",
        Description = "The product of numbers, exact.")]
    public const string Mul = "mul";

    [Op(C.Arithmetic, 2, 2, T.Number, Operands = [T.Number], Symbol = "/",
        Description = "The quotient: exact when it terminates, otherwise rounded half even to 34 significant digits. A zero divisor is division_by_zero.")]
    public const string Div = "div";

    [Op(C.Arithmetic, 2, 2, T.Number, Operands = [T.Number],
        Description = "The floored integer quotient: the largest integer at most the quotient.")]
    public const string IntDiv = "intDiv";

    [Op(C.Arithmetic, 2, 2, T.Number, Operands = [T.Number],
        Description = "The floored modulo, with the sign of the divisor: mod(-7, 3) = 2.")]
    public const string Mod = "mod";

    [Op(C.Arithmetic, 2, 2, T.Number, Operands = [T.Number],
        Description = "The truncated remainder, with the sign of the dividend: rem(-7, 3) = -1.")]
    public const string Rem = "rem";

    [Op(C.Arithmetic, 1, 1, T.Number, Operands = [T.Number], Description = "The number negated.")]
    public const string Neg = "neg";

    [Op(C.Arithmetic, 1, 1, T.Number, Operands = [T.Number], Description = "The absolute value.")]
    public const string Abs = "abs";

    [Op(C.Arithmetic, 1, 1, T.Number, Operands = [T.Number], Description = "-1, 0 or 1, by the number's sign.")]
    public const string Sign = "sign";

    // ===== Rounding =====

    [Op(C.Rounding, 1, 3, T.Number, Operands = [T.Number, T.Number, T.Text],
        Description = "A number rounded to a number of decimal places (default 0; negative rounds to tens, hundreds, ...), " +
                      "by a mode: " + Modes + " (default halfAwayFromZero).")]
    public const string Round = "round";

    [Op(C.Rounding, 1, 2, T.Number, Operands = [T.Number],
        Description = "A number rounded toward negative infinity, to a number of decimal places (default 0).")]
    public const string Floor = "floor";

    [Op(C.Rounding, 1, 2, T.Number, Operands = [T.Number],
        Description = "A number rounded toward positive infinity, to a number of decimal places (default 0).")]
    public const string Ceil = "ceil";

    [Op(C.Rounding, 1, 2, T.Number, Operands = [T.Number],
        Description = "A number rounded toward zero, to a number of decimal places (default 0).")]
    public const string Truncate = "truncate";

    [Op(C.Rounding, 3, 3, T.Number, Operands = [T.Number],
        Description = "A number limited to a minimum and a maximum. A minimum above the maximum is invalid_argument.")]
    public const string Clamp = "clamp";

    // ===== Conversion =====

    [Op(C.Conversion, 1, 1, T.Number, Operands = [T.Number | T.Text],
        Description = "A number, or text that is a JSON number (no hex, no Infinity, no leading +), as a number.")]
    public const string ToNumber = "toNumber";

    [Op(C.Conversion, 1, 2, T.Number, Operands = [T.Number | T.Text, T.Text],
        Description = "A whole number from a number or number text. A fraction is invalid_argument unless a rounding mode is given: " + Modes + ".")]
    public const string ToInteger = "toInteger";

    [Op(C.Conversion, 1, 1, T.Text, Operands = [T.Any],
        Description = "A value as canonical text: numbers without exponent noise, ISO 8601 for dates and durations, " +
                      "true/false, empty text for null, and compact JSON for lists and objects.")]
    public const string ToText = "toText";

    [Op(C.Conversion, 1, 1, T.Boolean, Operands = [T.Boolean | T.Text],
        Description = "A boolean, or the text \"true\" or \"false\", as a boolean.")]
    public const string ToBoolean = "toBoolean";

    [Op(C.Conversion, 1, 2, T.Text, Operands = [T.Number],
        Description = "A number as text with a fixed number of decimal places (rounded half away from zero), culture-invariant.")]
    [Option("grouping", T.Boolean, "Separate thousands with commas.")]
    public const string FormatNumber = "formatNumber";

    // ===== Conditional values =====

    [Op(C.Conditional, 3, 3, T.Any, Operands = [T.Boolean, T.Any, T.Any],
        Description = "The second operand when the condition holds, otherwise the third. Only the one chosen is evaluated.")]
    public const string If = "if";

    [Op(C.Conditional, 1, Op.Variadic, T.Any, Operands = [T.Any], AcceptsMissing = true,
        Description = "The first operand that is neither missing nor null, or null. Operands after it are not evaluated.")]
    public const string Coalesce = "coalesce";

    [Op(C.Conditional, 3, 3, T.Any, Operands = [T.Value, T.List, T.Any],
        Description = "The result of the first case whose match equals the value, or the default. Cases are a list of " +
                      "[match, result] pairs, written {\"list\": [{\"list\": [match, result]}, ...]}; only the result chosen is evaluated.")]
    public const string Switch = "switch";

    // ===== Lists =====

    [Op(C.List, 0, Op.Variadic, T.List, Operands = [T.Any],
        Description = "A list of the values of its operands, which may be null.")]
    public const string List = "list";
}
