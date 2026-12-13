using C = HPD.Graph.Abstractions.Expressions.OperatorCategory;
using T = HPD.Graph.Abstractions.Expressions.ExpressionTypes;
using Op = HPD.Graph.Abstractions.Expressions.ExpressionOperatorAttribute;
using Option = HPD.Graph.Abstractions.Expressions.ExpressionOptionAttribute;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// The built-in operators. Each is a constant holding its name, declared by an <see cref="ExpressionOperatorAttribute"/>
/// and any <see cref="ExpressionOptionAttribute"/>s, so that source generators can enumerate them from metadata.
/// <see cref="Descriptors"/> and <see cref="Descriptor"/> are generated from the same attributes.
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
        Values = ["ignoreCase", "multiline", "singleline", "explicitCapture", "ignorePatternWhitespace"], CommaList = true)]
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

    [Op(C.Text, 1, Op.Variadic, T.Text | T.List, Operands = [T.Text | T.List],
        Description = "Texts joined end to end, or lists joined into one; the operands are all texts or all lists.")]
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

    [Op(C.Arithmetic, 1, Op.Variadic, T.Number | T.DateTime | T.Date | T.Duration,
        Operands = [T.Number | T.DateTime | T.Date | T.Duration], Symbol = "+",
        Description = "The sum of numbers, exact; also a date or date-time plus durations, and durations added.")]
    public const string Add = "add";

    [Op(C.Arithmetic, 2, 2, T.Number | T.DateTime | T.Date | T.Duration,
        Operands = [T.Number | T.DateTime | T.Date | T.Duration], Symbol = "-",
        Description = "The difference of two numbers, exact; also a date or date-time minus a duration, the duration " +
                      "between two dates or date-times, and the difference of durations.")]
    public const string Sub = "sub";

    [Op(C.Arithmetic, 1, Op.Variadic, T.Number | T.Duration, Operands = [T.Number | T.Duration], Symbol = "*",
        Description = "The product of numbers, exact; also a duration times numbers.")]
    public const string Mul = "mul";

    [Op(C.Arithmetic, 2, 2, T.Number | T.Duration, Operands = [T.Number | T.Duration], Symbol = "/",
        Description = "The quotient: exact when it terminates, otherwise rounded half even to 34 significant digits; also " +
                      "a duration divided by a number, or by a duration. A zero divisor is division_by_zero.")]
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

    // ===== Powers, logarithms and trigonometry (approximate unless exact) =====

    [Op(C.Power, 2, 2, T.Number, Operands = [T.Number], Approximate = true,
        Description = "A number to a power: exact for a whole exponent within range, otherwise approximate. A negative base to a fractional power is invalid_argument; 0 to a negative power is division_by_zero.")]
    public const string Pow = "pow";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The square root: exact when it is exact, otherwise approximate. A negative number is invalid_argument.")]
    public const string Sqrt = "sqrt";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The cube root: exact when it is exact, otherwise approximate.")]
    public const string Cbrt = "cbrt";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "e to a power.")]
    public const string Exp = "exp";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The natural logarithm of a positive number.")]
    public const string Ln = "ln";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The base-10 logarithm of a positive number.")]
    public const string Log10 = "log10";

    [Op(C.Power, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The base-2 logarithm of a positive number.")]
    public const string Log2 = "log2";

    [Op(C.Power, 2, 2, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The logarithm of a positive number to a positive base other than 1.")]
    public const string Log = "log";

    [Op(C.Power, 2, 2, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The square root of the sum of two squares.")]
    public const string Hypot = "hypot";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The sine of an angle in radians.")]
    public const string Sin = "sin";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The cosine of an angle in radians.")]
    public const string Cos = "cos";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The tangent of an angle in radians.")]
    public const string Tan = "tan";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The arcsine, in radians, of a number from -1 to 1.")]
    public const string Asin = "asin";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The arccosine, in radians, of a number from -1 to 1.")]
    public const string Acos = "acos";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The arctangent, in radians.")]
    public const string Atan = "atan";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The hyperbolic sine.")]
    public const string Sinh = "sinh";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The hyperbolic cosine.")]
    public const string Cosh = "cosh";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The hyperbolic tangent.")]
    public const string Tanh = "tanh";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "Radians in degrees.")]
    public const string Degrees = "degrees";

    [Op(C.Trigonometry, 1, 1, T.Number, Operands = [T.Number], Approximate = true,
        Description = "Degrees in radians.")]
    public const string Radians = "radians";

    [Op(C.Trigonometry, 2, 2, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The angle, in radians, of the point (x, y), given y then x.")]
    public const string Atan2 = "atan2";

    [Op(C.Trigonometry, 0, 0, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The constant pi.")]
    public const string Pi = "pi";

    [Op(C.Trigonometry, 0, 0, T.Number, Operands = [T.Number], Approximate = true,
        Description = "The constant e.")]
    public const string E = "e";

    [Op(C.Bit, 2, Op.Variadic, T.Number, Operands = [T.Number],
        Description = "The bitwise and of whole numbers (two's complement).")]
    public const string BitAnd = "bitAnd";

    [Op(C.Bit, 2, Op.Variadic, T.Number, Operands = [T.Number],
        Description = "The bitwise or of whole numbers (two's complement).")]
    public const string BitOr = "bitOr";

    [Op(C.Bit, 2, Op.Variadic, T.Number, Operands = [T.Number],
        Description = "The bitwise exclusive or of whole numbers (two's complement).")]
    public const string BitXor = "bitXor";

    [Op(C.Bit, 1, 1, T.Number, Operands = [T.Number],
        Description = "The bitwise complement of a whole number: -n - 1.")]
    public const string BitNot = "bitNot";

    [Op(C.Bit, 2, 2, T.Number, Operands = [T.Number],
        Description = "A whole number shifted left by a number of bits: n × 2^bits.")]
    public const string ShiftLeft = "shiftLeft";

    [Op(C.Bit, 2, 2, T.Number, Operands = [T.Number],
        Description = "A whole number shifted right by a number of bits, rounding toward negative infinity.")]
    public const string ShiftRight = "shiftRight";

    [Op(C.Integer, 2, Op.Variadic, T.Number, Operands = [T.Number],
        Description = "The greatest common divisor of whole numbers (non-negative).")]
    public const string Gcd = "gcd";

    [Op(C.Integer, 2, Op.Variadic, T.Number, Operands = [T.Number],
        Description = "The least common multiple of whole numbers (non-negative).")]
    public const string Lcm = "lcm";

    [Op(C.Integer, 1, 1, T.Number, Operands = [T.Number],
        Description = "n! of a whole number from 0; beyond the range is number_out_of_range.")]
    public const string Factorial = "factorial";

    [Op(C.Integer, 1, 1, T.Boolean, Operands = [T.Number],
        Description = "Whether a whole number is even.")]
    public const string IsEven = "isEven";

    [Op(C.Integer, 1, 1, T.Boolean, Operands = [T.Number],
        Description = "Whether a whole number is odd.")]
    public const string IsOdd = "isOdd";

    // ===== Dates and durations (UTC unless a time zone is given) =====

    private const string Zone = "an IANA time zone such as Europe/Paris";
    private const string Units = "years, quarters, months, weeks, days, hours, minutes, seconds or milliseconds";

    [Op(C.Date, 0, 0, T.DateTime,
        Description = "The execution's start time, recorded in its journal: the same value on every evaluation and after a resume.")]
    public const string Now = "now";

    [Op(C.Date, 0, 1, T.Date, Operands = [T.Text], Description = "The date of now, in UTC or in " + Zone + ".")]
    public const string Today = "today";

    [Op(C.Date, 1, 1, T.Date, Operands = [T.Text | T.Date | T.DateTime],
        Description = "A date from ISO 8601 text (2026-12-13), or the date of a date-time (in its zone, or at its offset).")]
    public const string Date = "date";

    [Op(C.Date, 1, 1, T.DateTime, Operands = [T.Text | T.Date | T.DateTime],
        Description = "A date-time from ISO 8601 text (2026-12-13T09:00:00Z; UTC without an offset), or midnight UTC of a date.")]
    public const string DateTime = "dateTime";

    [Op(C.Date, 1, 1, T.Duration, Operands = [T.Text | T.Duration],
        Description = "A duration from ISO 8601 text: P7D, PT30M, P1Y2M, P1W.")]
    public const string Duration = "duration";

    [Op(C.Date, 2, 2, T.DateTime | T.Date, Operands = [T.DateTime | T.Date, T.Duration | T.Text],
        Description = "A date or date-time plus a duration (or ISO 8601 duration text): months clamp to the month end, " +
                      "days follow the wall clock of a zoned date-time.")]
    public const string DateAdd = "dateAdd";

    [Op(C.Date, 2, 2, T.DateTime | T.Date, Operands = [T.DateTime | T.Date, T.Duration | T.Text],
        Description = "A date or date-time minus a duration (or ISO 8601 duration text).")]
    public const string DateSub = "dateSub";

    [Op(C.Date, 3, 3, T.Number, Operands = [T.DateTime | T.Date, T.DateTime | T.Date, T.Text],
        Description = "Whole units from the first to the second (negative when the second is earlier), truncated: " + Units + ".")]
    public const string DateDiff = "dateDiff";

    [Op(C.Date, 2, 3, T.Number, Operands = [T.DateTime | T.Date, T.Text, T.Text],
        Description = "A part of a date or date-time: year, quarter, month, day, hour, minute, second, millisecond, " +
                      "weekday (1 Monday to 7 Sunday), dayOfYear or isoWeek; optionally in " + Zone + ".")]
    public const string DatePart = "datePart";

    [Op(C.Date, 2, 3, T.DateTime | T.Date, Operands = [T.DateTime | T.Date, T.Text, T.Text],
        Description = "The start of the day, week (Monday), month, quarter or year a date or date-time is in; optionally in " + Zone + ".")]
    public const string StartOf = "startOf";

    [Op(C.Date, 2, 3, T.DateTime | T.Date, Operands = [T.DateTime | T.Date, T.Text, T.Text],
        Description = "The last date, or last instant (to the 100-nanosecond tick), of the day, week, month, quarter or " +
                      "year a date or date-time is in; optionally in " + Zone + ".")]
    public const string EndOf = "endOf";

    [Op(C.Date, 1, 2, T.Number, Operands = [T.DateTime, T.Text],
        Description = "Seconds (default) or milliseconds since 1970-01-01T00:00:00Z, exact.")]
    public const string ToUnix = "toUnix";

    [Op(C.Date, 1, 2, T.DateTime, Operands = [T.Number, T.Text],
        Description = "The UTC date-time a number of seconds (default) or milliseconds after 1970-01-01T00:00:00Z.")]
    public const string FromUnix = "fromUnix";

    [Op(C.Date, 2, 2, T.DateTime, Operands = [T.DateTime, T.Text],
        Description = "The same instant in " + Zone + ", whose wall clock later calendar arithmetic follows.")]
    public const string InZone = "inZone";

    [Op(C.Conversion, 2, 2, T.DateTime | T.Date, Operands = [T.Text],
        Description = "A date-time or date from text in a .NET custom format (culture-invariant); a format without a time " +
                      "gives a date, and a date-time without an offset is UTC.")]
    public const string ParseDate = "parseDate";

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
                      "[match, result] pairs, written [[match, result], ...]; only the result chosen is evaluated.")]
    public const string Switch = "switch";

    // ===== Lists =====

    private const string FieldOrExpression = "a field name of the item, or an expression over ${item}";

    [Op(C.List, 0, Op.Variadic, T.List, Operands = [T.Any],
        Description = "A list of the values of its operands, which may be null. A JSON array in operand position is the same list.")]
    public const string List = "list";

    [Op(C.List, 2, 2, T.List, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "The items for which a condition over ${item} holds.")]
    public const string Filter = "filter";

    [Op(C.List, 2, 2, T.List, Operands = [T.List, T.Any], PerItem = [1],
        Description = "One value per item: an expression over ${item}.")]
    public const string Map = "map";

    [Op(C.List, 2, 2, T.List | T.Object, Operands = [T.List | T.Object, T.Any], PerItem = [1], Fields = [1],
        FieldLists = [1], FieldRenames = [1],
        Description = "Fields of each item (or of an object): a list of field names keeps those fields, nested ones " +
                      "nested, and leaves out those an item lacks; one field name gives that field's values; an object " +
                      "operator renames, each value " + FieldOrExpression + ".")]
    public const string Pick = "pick";

    [Op(C.List, 2, 2, T.List, Operands = [T.List, T.Any], PerItem = [1], Fields = [1], FieldLists = [1],
        Description = "The items in order of a key, or a list of keys: each " + FieldOrExpression +
                      ", or {\"desc\": key} for descending. Stable; keys of different types are type_mismatch.")]
    public const string Sort = "sort";

    [Op(C.List, 1, 1, T.Any, Operands = [T.Any], PerItem = [0], Fields = [0],
        Description = "Marks a sort key as descending; meaningful only as a key of sort.")]
    public const string Desc = "desc";

    [Op(C.List, 1, 2, T.List, Operands = [T.List, T.Any], PerItem = [1], Fields = [1],
        Description = "The items without repeats, the first kept; by the whole item, or by a key, " + FieldOrExpression + ".")]
    public const string Distinct = "distinct";

    [Op(C.List, 2, 2, T.List, Operands = [T.List, T.Number], Description = "The first n items.")]
    public const string Take = "take";

    [Op(C.List, 2, 2, T.List, Operands = [T.List, T.Number], Description = "The items after the first n.")]
    public const string Skip = "skip";

    [Op(C.List, 1, 1, T.Any, Operands = [T.List], Description = "The first item, or null for an empty list.")]
    public const string First = "first";

    [Op(C.List, 1, 1, T.Any, Operands = [T.List], Description = "The last item, or null for an empty list.")]
    public const string Last = "last";

    [Op(C.List, 2, 2, T.Any, Operands = [T.List, T.Number],
        Description = "The item at an index from 0 (negative counts from the end), or null beyond the list.")]
    public const string At = "at";

    [Op(C.List, 1, 2, T.List, Operands = [T.List, T.Number],
        Description = "Lists inside the list spliced into it, to a depth (default 1).")]
    public const string Flatten = "flatten";

    [Op(C.List, 2, 3, T.List, Operands = [T.List, T.Any, T.Any], PerItem = [1, 2], Fields = [1],
        Description = "The items grouped by a key, " + FieldOrExpression + ", in order of first appearance: a list of " +
                      "{key, items}, or of {key, value} when an aggregate over the group's items (as ${item}) is given.")]
    public const string Group = "group";

    [Op(C.List, 1, 1, T.List, Operands = [T.List], Description = "The items in reverse order.")]
    public const string Reverse = "reverse";

    [Op(C.List, 2, Op.Variadic, T.List, Operands = [T.List],
        Description = "Lists paired item by item: a list of lists, as long as the shortest.")]
    public const string Zip = "zip";

    [Op(C.List, 2, 3, T.List, Operands = [T.Number],
        Description = "Numbers from a start up to an end (not included), by a step (default 1; not 0).")]
    public const string Range = "range";

    [Op(C.List, 2, 2, T.Any, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "The first item for which a condition over ${item} holds, or null.")]
    public const string Find = "find";

    [Op(C.List, 2, 2, T.Number, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "The index of the first item for which a condition over ${item} holds, or -1.")]
    public const string FindIndex = "findIndex";

    [Op(C.List, 2, 2, T.Boolean, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "Whether a condition over ${item} holds for at least one item.")]
    public const string Some = "some";

    [Op(C.List, 2, 2, T.Boolean, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "Whether a condition over ${item} holds for every item (true for an empty list).")]
    public const string Every = "every";

    [Op(C.List, 2, 2, T.Boolean, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "Whether a condition over ${item} holds for no item.")]
    public const string None = "none";

    [Op(C.List, 1, 1, T.Number, Operands = [T.List | T.Text], Description = "The number of items of a list, or characters of text.")]
    public const string Length = "length";

    // ===== Aggregates =====
    // Each takes one list and an optional item expression, or numbers as operands.

    private const string Over = " Over one list, with an optional " + FieldOrExpression + ", or over its operands.";

    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any], PerItem = [1], Fields = [1],
        Description = "The sum, exact; 0 for an empty list." + Over)]
    public const string Sum = "sum";

    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any], PerItem = [1], Fields = [1],
        Description = "The product, exact; 1 for an empty list." + Over)]
    public const string Product = "product";

    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any], PerItem = [1], Fields = [1],
        Description = "The mean." + Over)]
    public const string Avg = "avg";

    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any], PerItem = [1], Fields = [1],
        Description = "The median: the middle value, or the mean of the two middle values." + Over)]
    public const string Median = "median";

    [Op(C.Aggregate, 1, Op.Variadic, T.Ordered, Operands = [T.List | T.Ordered, T.Any], PerItem = [1], Fields = [1],
        Description = "The least value of one type: numbers, text, date-times, dates or durations." + Over)]
    public const string Min = "min";

    [Op(C.Aggregate, 1, Op.Variadic, T.Ordered, Operands = [T.List | T.Ordered, T.Any], PerItem = [1], Fields = [1],
        Description = "The greatest value of one type: numbers, text, date-times, dates or durations." + Over)]
    public const string Max = "max";

    [Op(C.Aggregate, 1, 2, T.Number, Operands = [T.List, T.Boolean], PerItem = [1],
        Description = "The number of items, or of those for which a condition over ${item} holds.")]
    public const string Count = "count";

    // The item expression of an aggregate with options is not an object, so a last object is the options.
    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any & ~T.Object], PerItem = [1], Fields = [1],
        Description = "The variance, of the population or with the sample option of a sample." + Over)]
    [Option("sample", T.Boolean, "Divide by n - 1, for a sample, instead of n.")]
    public const string Variance = "variance";

    [Op(C.Aggregate, 1, Op.Variadic, T.Number, Operands = [T.List | T.Number, T.Any & ~T.Object], PerItem = [1], Fields = [1],
        Approximate = true,
        Description = "The standard deviation, of the population or with the sample option of a sample." + Over)]
    [Option("sample", T.Boolean, "Divide by n - 1, for a sample, instead of n.")]
    public const string Stddev = "stddev";

    [Op(C.Aggregate, 2, 3, T.Number, Operands = [T.List, T.Number, T.Any], PerItem = [2], Fields = [2],
        Description = "The p-th percentile (0 to 100), interpolated linearly between the closest ranks, over one list " +
                      "with an optional " + FieldOrExpression + ".")]
    public const string Percentile = "percentile";

    // ===== Objects =====

    [Op(C.Object, 2, 2, T.Any, Operands = [T.Object | T.List, T.Text], Fields = [1],
        Description = "The value at a path inside an object or list (items.0.id, items[0].id, meta[\"content-type\"]), or missing.")]
    public const string Get = "get";

    [Op(C.Object, 1, 1, T.List, Operands = [T.Object], Description = "The field names of an object.")]
    public const string Keys = "keys";

    [Op(C.Object, 1, 1, T.List, Operands = [T.Object], Description = "The field values of an object.")]
    public const string Values = "values";

    [Op(C.Object, 1, Op.Variadic, T.Object, Operands = [T.Object],
        Description = "Objects merged into one, shallowly; a later object's field replaces an earlier one's.")]
    public const string Merge = "merge";

    [Op(C.Object, 0, Op.Variadic, T.Object, Operands = [T.Text, T.Any],
        Description = "An object built from key and value pairs: object(key1, value1, key2, value2, ...).")]
    public const string Object = "object";
}
