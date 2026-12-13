using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Expressions;
using static HPD.Graph.Core.Expressions.ExpressionValues;
using Ops = HPD.Graph.Abstractions.Expressions.ExpressionOperators;

namespace HPD.Graph.Core.Expressions;

/// <summary>The implementations of the built-in operators, by name.</summary>
internal static partial class BuiltInOperators
{
    internal static readonly IReadOnlyDictionary<string, Func<OperatorCall, object?>> Implementations =
        new Dictionary<string, Func<OperatorCall, object?>>(StringComparer.Ordinal)
        {
            // Comparison
            [Ops.Equals] = call => AreEqualChecked(call),
            [Ops.NotEquals] = call => !AreEqualChecked(call),
            [Ops.Gt] = call => Order(call) > 0,
            [Ops.Gte] = call => Order(call) >= 0,
            [Ops.Lt] = call => Order(call) < 0,
            [Ops.Lte] = call => Order(call) <= 0,
            [Ops.Between] = Between,
            [Ops.Exists] = call => Exists(call.Value(0)),
            [Ops.NotExists] = call => !Exists(call.Value(0)),
            [Ops.IsNull] = call => call.Value(0) is Missing || KindOf(call.Value(0)) == Kind.Null,
            [Ops.IsEmpty] = call => IsEmpty(call.Value(0)),
            [Ops.IsNotEmpty] = call => !IsEmpty(call.Value(0)),
            [Ops.IsTrue] = call => call.Boolean(0),
            [Ops.IsFalse] = call => !call.Boolean(0),
            [Ops.In] = call => IsIn(call),
            [Ops.NotIn] = call => !IsIn(call),
            [Ops.Contains] = call => Contains(call, call.Value(1)),
            [Ops.ContainsAny] = call => call.List(1).Any(item => Contains(call, item)),
            [Ops.ContainsAll] = call => call.List(1).All(item => Contains(call, item)),
            [Ops.StartsWith] = call => call.Text(0).StartsWith(call.Text(1), call.Comparison),
            [Ops.EndsWith] = call => call.Text(0).EndsWith(call.Text(1), call.Comparison),
            [Ops.Matches] = Matches,

            // Logic
            [Ops.All] = call => Enumerable.Range(0, call.Count).All(call.Boolean),
            [Ops.Any] = call => Enumerable.Range(0, call.Count).Any(call.Boolean),
            [Ops.Not] = call => !call.Boolean(0),

            // Text
            [Ops.Concat] = call => call.Kind(0) == Kind.List ? ConcatLists(call) : Concat(call),
            [Ops.Lower] = call => call.Text(0).ToLowerInvariant(),
            [Ops.Upper] = call => call.Text(0).ToUpperInvariant(),
            [Ops.Trim] = call => call.Text(0).Trim(),
            [Ops.Substring] = Substring,
            [Ops.Split] = Split,
            [Ops.Join] = Join,
            [Ops.Replace] = Replace,
            [Ops.PadStart] = call => Pad(call, atStart: true),
            [Ops.PadEnd] = call => Pad(call, atStart: false),
            [Ops.IndexOf] = call => (ExactNumber)call.Text(0).IndexOf(call.Text(1), call.Comparison),

            // Arithmetic
            [Ops.Add] = Add,
            [Ops.Sub] = Sub,
            [Ops.Mul] = Mul,
            [Ops.Div] = Div,
            [Ops.IntDiv] = call => call.Result(call.Number(0).FloorDivide(call.Number(1))),
            [Ops.Mod] = call => call.Result(call.Number(0).Modulo(call.Number(1))),
            [Ops.Rem] = call => call.Result(call.Number(0).Remainder(call.Number(1))),
            [Ops.Neg] = call => call.Number(0).Negate(),
            [Ops.Abs] = call => call.Number(0).Abs(),
            [Ops.Sign] = call => (ExactNumber)call.Number(0).Sign,

            // Rounding
            [Ops.Round] = call => call.Result(call.Number(0).Round(
                call.Count > 1 ? call.Places(1) : 0,
                call.Count > 2 ? call.Rounding(2) : NumberRounding.HalfAwayFromZero)),
            [Ops.Floor] = call => call.Result(call.Number(0).Round(call.Count > 1 ? call.Places(1) : 0, NumberRounding.Floor)),
            [Ops.Ceil] = call => call.Result(call.Number(0).Round(call.Count > 1 ? call.Places(1) : 0, NumberRounding.Ceiling)),
            [Ops.Truncate] = call => call.Result(call.Number(0).Round(call.Count > 1 ? call.Places(1) : 0, NumberRounding.Down)),
            [Ops.Clamp] = Clamp,

            // Powers and logarithms
            [Ops.Pow] = Pow,
            [Ops.Sqrt] = call => Root(call, 2),
            [Ops.Cbrt] = call => Root(call, 3),
            [Ops.Exp] = call => Approximate(call, Math.Exp(call.Number(0).ToDouble())),
            [Ops.Ln] = call => Approximate(call, Math.Log(Positive(call, 0))),
            [Ops.Log10] = call => Approximate(call, Math.Log10(Positive(call, 0))),
            [Ops.Log2] = call => Approximate(call, Math.Log2(Positive(call, 0))),
            [Ops.Log] = call =>
            {
                var value = Positive(call, 0);
                var logBase = Positive(call, 1);
                return logBase == 1
                    ? throw call.Error(ExpressionErrorCode.InvalidArgument, "A logarithm's base is not 1.")
                    : Approximate(call, Math.Log(value) / Math.Log(logBase));
            },
            [Ops.Hypot] = call => Approximate(call, Hypot(call.Number(0).ToDouble(), call.Number(1).ToDouble())),

            // Trigonometry
            [Ops.Sin] = call => Approximate(call, Math.Sin(call.Number(0).ToDouble())),
            [Ops.Cos] = call => Approximate(call, Math.Cos(call.Number(0).ToDouble())),
            [Ops.Tan] = call => Approximate(call, Math.Tan(call.Number(0).ToDouble())),
            [Ops.Asin] = call => Approximate(call, Math.Asin(UnitInterval(call))),
            [Ops.Acos] = call => Approximate(call, Math.Acos(UnitInterval(call))),
            [Ops.Atan] = call => Approximate(call, Math.Atan(call.Number(0).ToDouble())),
            [Ops.Atan2] = call => Approximate(call, Math.Atan2(call.Number(0).ToDouble(), call.Number(1).ToDouble())),
            [Ops.Sinh] = call => Approximate(call, Math.Sinh(call.Number(0).ToDouble())),
            [Ops.Cosh] = call => Approximate(call, Math.Cosh(call.Number(0).ToDouble())),
            [Ops.Tanh] = call => Approximate(call, Math.Tanh(call.Number(0).ToDouble())),
            [Ops.Degrees] = call => Approximate(call, call.Number(0).ToDouble() * (180 / Math.PI)),
            [Ops.Radians] = call => Approximate(call, call.Number(0).ToDouble() * (Math.PI / 180)),
            [Ops.Pi] = call => Approximate(call, Math.PI),
            [Ops.E] = call => Approximate(call, Math.E),

            // Bit operations and integer functions
            [Ops.BitAnd] = call => Whole(call).Aggregate((left, right) => left & right),
            [Ops.BitOr] = call => call.Result(Whole(call).Aggregate((left, right) => left | right)),
            [Ops.BitXor] = call => call.Result(Whole(call).Aggregate((left, right) => left ^ right)),
            [Ops.BitNot] = call => (ExactNumber)(~WholeNumber(call, 0)),
            [Ops.ShiftLeft] = ShiftLeft,
            [Ops.ShiftRight] = call => (ExactNumber)(WholeNumber(call, 0) >> Bits(call)),
            [Ops.Gcd] = call => (ExactNumber)Whole(call).Aggregate(BigInteger.GreatestCommonDivisor),
            [Ops.Lcm] = call => call.Result(Whole(call).Aggregate((left, right) => left.IsZero || right.IsZero
                ? BigInteger.Zero
                : BigInteger.Abs(left / BigInteger.GreatestCommonDivisor(left, right) * right))),
            [Ops.Factorial] = Factorial,
            [Ops.IsEven] = call => WholeNumber(call, 0).IsEven,
            [Ops.IsOdd] = call => !WholeNumber(call, 0).IsEven,

            // Dates and durations
            [Ops.Now] = call => NowOf(call),
            [Ops.Today] = Today,
            [Ops.Date] = ToDate,
            [Ops.DateTime] = ToDateTime,
            [Ops.Duration] = call => DurationOf(call, 0),
            [Ops.DateAdd] = call => DateShift(call, subtract: false),
            [Ops.DateSub] = call => DateShift(call, subtract: true),
            [Ops.DateDiff] = DateDiff,
            [Ops.DatePart] = DatePart,
            [Ops.StartOf] = call => Boundary(call, end: false),
            [Ops.EndOf] = call => Boundary(call, end: true),
            [Ops.ToUnix] = ToUnix,
            [Ops.FromUnix] = FromUnix,
            [Ops.InZone] = call => DateValues.InZone(call.Value(0)!, DateValues.Zone(call.Text(1), call)),
            [Ops.ParseDate] = ParseDate,

            // Conversion
            [Ops.ToNumber] = call => ToNumber(call, 0),
            [Ops.ToInteger] = ToInteger,
            [Ops.ToText] = call => ToText(call),
            [Ops.ToBoolean] = ToBoolean,
            [Ops.FormatNumber] = FormatNumber,

            // Conditional values
            [Ops.If] = call => call.Boolean(0) ? call.Value(1) : call.Value(2),
            [Ops.Coalesce] = Coalesce,
            [Ops.Switch] = Switch,

            // Lists
            [Ops.List] = call =>
            {
                call.CheckLength(call.Count);
                return Enumerable.Range(0, call.Count).Select(call.Value).ToList();
            },
            [Ops.Filter] = call => call.ResultList(call.List(0).Where(item => call.HoldsFor(1, item)).ToList()),
            [Ops.Map] = call => call.ResultList(call.List(0).Select(item => Present(call, call.EvaluateFor(call.Operands[1], item))).ToList()),
            [Ops.Pick] = Pick,
            [Ops.Sort] = Sort,
            [Ops.Desc] = call => throw call.Error(ExpressionErrorCode.InvalidArgument, "'desc' marks a key of sort, and means nothing elsewhere."),
            [Ops.Distinct] = Distinct,
            [Ops.Take] = call => call.List(0).Take(call.Integer(1)).ToList(),
            [Ops.Skip] = call => call.List(0).Skip(call.Integer(1)).ToList(),
            [Ops.First] = call => call.List(0) is [var first, ..] ? first : null,
            [Ops.Last] = call => call.List(0) is [.., var last] ? last : null,
            [Ops.At] = At,
            [Ops.Flatten] = call => call.ResultList(Flatten(call.List(0), call.Count > 1 ? call.Integer(1) : 1)),
            [Ops.Group] = Group,
            [Ops.Reverse] = call => call.List(0).Reverse().ToList(),
            [Ops.Zip] = Zip,
            [Ops.Range] = Range,
            [Ops.Find] = call => call.List(0).FirstOrDefault(item => call.HoldsFor(1, item)),
            [Ops.FindIndex] = call =>
            {
                var items = call.List(0);
                for (var index = 0; index < items.Count; index++)
                {
                    if (call.HoldsFor(1, items[index]))
                        return (ExactNumber)index;
                }
                return (ExactNumber)(-1);
            },
            [Ops.Some] = call => call.List(0).Any(item => call.HoldsFor(1, item)),
            [Ops.Every] = call => call.List(0).All(item => call.HoldsFor(1, item)),
            [Ops.None] = call => !call.List(0).Any(item => call.HoldsFor(1, item)),
            [Ops.Length] = call => (ExactNumber)(call.Kind(0) == Kind.List ? call.List(0).Count : call.Text(0).Length),

            // Aggregates
            [Ops.Sum] = call => Numbers(call).Aggregate(ExactNumber.Zero, (sum, next) => call.Result(sum + next)),
            [Ops.Product] = call => Numbers(call).Aggregate(ExactNumber.One, (product, next) => call.Result(product * next)),
            [Ops.Avg] = call => Mean(call, NonEmpty(call, Numbers(call))),
            [Ops.Median] = Median,
            [Ops.Min] = call => Extreme(call, sign: -1),
            [Ops.Max] = call => Extreme(call, sign: 1),
            [Ops.Count] = call => (ExactNumber)(call.Count > 1 ? call.List(0).Count(item => call.HoldsFor(1, item)) : call.List(0).Count),
            [Ops.Variance] = call => Variance(call),
            [Ops.Stddev] = call => call.Result(ExactNumber.From(Math.Sqrt(Variance(call).ToDouble()))),
            [Ops.Percentile] = Percentile,

            // Objects
            [Ops.Get] = call => ExpressionValues.TryReadFrom(call.Value(0), call.Text(1), out var found) ? found : Missing.Value,
            [Ops.Keys] = call => call.ResultList(Members(call.Value(0))!.Select(pair => (object?)pair.Key).ToList()),
            [Ops.Values] = call => call.ResultList(Members(call.Value(0))!.Select(pair => pair.Value).ToList()),
            [Ops.Merge] = Merge,
            [Ops.Object] = BuildObject
        };

    private static bool AreEqualChecked(OperatorCall call)
    {
        call.SameKind(0, 1);
        return AreEqual(call.Value(0), call.Value(1), call.IgnoreCase);
    }

    private static int Order(OperatorCall call)
    {
        call.SameKind(0, 1);
        return Compare(call.Value(0), call.Value(1), call.IgnoreCase)!.Value;
    }

    private static object Between(OperatorCall call)
    {
        call.SameKind(0, 1, 2);
        return Compare(call.Value(1), call.Value(0), call.IgnoreCase) <= 0 &&
               Compare(call.Value(0), call.Value(2), call.IgnoreCase) <= 0;
    }

    private static bool Exists(object? value) => value is not Missing && KindOf(value) != Kind.Null;

    private static bool IsIn(OperatorCall call)
    {
        var value = call.Value(0);
        return call.List(1).Any(item => AreEqual(value, item, call.IgnoreCase));
    }

    // Text contains text; a list contains an item equal to the value.
    private static bool Contains(OperatorCall call, object? value)
    {
        if (call.Kind(0) == Kind.List)
            return call.List(0).Any(item => AreEqual(item, value, call.IgnoreCase));
        var kind = KindOf(value);
        return kind == Kind.Text
            ? call.Text(0).Contains(Text(value)!, call.Comparison)
            : throw call.Error(kind == Kind.Null ? ExpressionErrorCode.MissingValue : ExpressionErrorCode.TypeMismatch,
                $"'{call.Name}' looks for text in text, not {Describe(kind)}.");
    }

    private static object Matches(OperatorCall call)
    {
        var options = RegexOptions.None;
        foreach (var name in (call.TextOption("options") ?? "").Split(',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            options |= name switch
            {
                "ignoreCase" => RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                "multiline" => RegexOptions.Multiline,
                "singleline" => RegexOptions.Singleline,
                "explicitCapture" => RegexOptions.ExplicitCapture,
                "ignorePatternWhitespace" => RegexOptions.IgnorePatternWhitespace,
                _ => throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{name}' is not a regular expression option.")
            };
        }

        var text = call.Text(0);
        var pattern = call.Text(1);
        try
        {
            return Regex.IsMatch(text, pattern, options, call.TimeLeft());
        }
        catch (RegexParseException exception)
        {
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{pattern}' is not a regular expression: {exception.Message}");
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ExpressionException(ExpressionErrorCode.LimitExceeded,
                $"Matching '{pattern}' took longer than the expression's evaluation time.", call.Name,
                ExpressionLimits.EvaluationTimeName);
        }
    }

    private static object Concat(OperatorCall call)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < call.Count; index++)
        {
            builder.Append(call.Text(index));
            call.CheckLength(builder.Length);
        }
        return builder.ToString();
    }

    private static object Substring(OperatorCall call)
    {
        var text = call.Text(0);
        var start = call.Integer(1);
        if (start > text.Length)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"The start {start} is beyond text of length {text.Length}.");
        if (call.Count < 3)
            return text[start..];
        var length = call.Integer(2);
        return start + (long)length <= text.Length
            ? text.Substring(start, length)
            : throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"{length} characters from {start} are beyond text of length {text.Length}.");
    }

    private static object Split(OperatorCall call)
    {
        var separator = call.Text(1);
        if (separator.Length == 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "The separator is empty.");
        var parts = call.Text(0).Split(separator);
        call.CheckLength(parts.Length);
        return parts.Select(part => (object?)part).ToList();
    }

    private static object Join(OperatorCall call)
    {
        var items = call.List(0);
        var texts = new List<string>(items.Count);
        foreach (var item in items)
        {
            var kind = KindOf(item);
            texts.Add(kind == Kind.Text
                ? Text(item)!
                : throw call.Error(kind == Kind.Null ? ExpressionErrorCode.MissingValue : ExpressionErrorCode.TypeMismatch,
                    $"'{call.Name}' joins texts; an item is {Describe(kind)}."));
        }
        var joined = string.Join(call.Text(1), texts);
        call.CheckLength(joined.Length);
        return joined;
    }

    private static object Replace(OperatorCall call)
    {
        var old = call.Text(1);
        if (old.Length == 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "The text to replace is empty.");
        var replaced = call.Text(0).Replace(old, call.Text(2), StringComparison.Ordinal);
        call.CheckLength(replaced.Length);
        return replaced;
    }

    private static object Pad(OperatorCall call, bool atStart)
    {
        var text = call.Text(0);
        var length = call.Integer(1);
        call.CheckLength(length);
        var pad = call.Count > 2 ? call.Text(2) : " ";
        if (pad.Length == 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "The padding is empty.");
        if (text.Length >= length)
            return text;
        var builder = new StringBuilder(length);
        while (builder.Length < length - text.Length)
            builder.Append(pad);
        builder.Length = length - text.Length;
        return atStart ? builder.Append(text).ToString() : text + builder;
    }

    private static object Fold(OperatorCall call, Func<ExactNumber, ExactNumber, ExactNumber> combine)
    {
        var result = call.Number(0);
        for (var index = 1; index < call.Count; index++)
            result = call.Result(combine(result, call.Number(index)));
        return call.Result(result);
    }

    private static object Clamp(OperatorCall call)
    {
        var (value, minimum, maximum) = (call.Number(0), call.Number(1), call.Number(2));
        if (minimum > maximum)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"The minimum {minimum} is above the maximum {maximum}.");
        return value < minimum ? minimum : value > maximum ? maximum : value;
    }

    private static ExactNumber ToNumber(OperatorCall call, int index)
    {
        if (call.Kind(index) == Kind.Number)
            return call.Number(index);
        var text = call.Text(index);
        return ExactNumber.TryParse(text, out var number)
            ? call.Result(number)
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{text}\" is not a JSON number.");
    }

    private static object ToInteger(OperatorCall call)
    {
        var number = ToNumber(call, 0);
        if (number.IsInteger)
            return number;
        return call.Count > 1
            ? call.Result(number.Round(0, call.Rounding(1)))
            : throw call.Error(ExpressionErrorCode.InvalidArgument,
                $"{number} is not a whole number; give a rounding mode to round it.");
    }

    private static object ToText(OperatorCall call)
    {
        var value = call.Value(0);
        return KindOf(value) is Kind.List or Kind.Object
            ? ToJson(value, call).GetRawText()
            : ExpressionValues.ToText(value, call.Name);
    }

    private static object ToBoolean(OperatorCall call)
    {
        if (call.Kind(0) == Kind.Boolean)
            return call.Boolean(0);
        return call.Text(0) switch
        {
            "true" => true,
            "false" => false,
            var text => throw call.Error(ExpressionErrorCode.InvalidArgument, $"\"{text}\" is not \"true\" or \"false\".")
        };
    }

    private static object FormatNumber(OperatorCall call)
    {
        var places = call.Count > 1 ? call.Places(1) : 0;
        if (places < 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "A number is formatted with zero or more decimal places.");
        var rounded = call.Number(0).Round(places, NumberRounding.HalfAwayFromZero);
        var text = rounded.ToString();
        var negative = text.StartsWith('-');
        if (negative)
            text = text[1..];
        var point = text.IndexOf('.');
        var whole = point < 0 ? text : text[..point];
        var fraction = point < 0 ? "" : text[(point + 1)..];
        fraction = fraction.PadRight(places, '0');
        if (call.Options is { } options && options.TryGetProperty("grouping", out var grouping) &&
            grouping.ValueKind == System.Text.Json.JsonValueKind.True)
        {
            var grouped = new StringBuilder();
            for (var index = 0; index < whole.Length; index++)
            {
                if (index > 0 && (whole.Length - index) % 3 == 0)
                    grouped.Append(',');
                grouped.Append(whole[index]);
            }
            whole = grouped.ToString();
        }
        var result = (negative && !rounded.IsZero ? "-" : "") + whole + (places > 0 ? "." + fraction : "");
        call.CheckLength(result.Length);
        return result;
    }

    private static object? Coalesce(OperatorCall call)
    {
        for (var index = 0; index < call.Count; index++)
        {
            var value = call.Value(index);
            if (value is not Missing && KindOf(value) != Kind.Null)
                return value;
        }
        return null;
    }

    // Cases written as a list of two-item lists are evaluated lazily: a match at a time, and only the chosen result.
    private static object? Switch(OperatorCall call)
    {
        var value = call.Value(0);
        if (call.Operands[1] is OperatorExpression { Operator: Ops.List } cases &&
            cases.Arguments.All(item => item is OperatorExpression { Operator: Ops.List, Arguments.Count: 2 }))
        {
            foreach (OperatorExpression pair in cases.Arguments)
            {
                if (Matches(call.Evaluate(pair.Arguments[0])))
                    return Checked(call.Evaluate(pair.Arguments[1]));
            }
            return call.Value(2);
        }

        foreach (var item in call.List(1))
        {
            var pair = KindOf(item) == Kind.List ? Items(item) : null;
            if (pair is not { Count: 2 })
                throw call.Error(ExpressionErrorCode.TypeMismatch, "Each case is a [match, result] pair.");
            if (Matches(pair[0]))
                return pair[1];
        }
        return call.Value(2);

        bool Matches(object? match) => match is Missing
            ? throw call.Error(ExpressionErrorCode.MissingValue, "A case's match does not exist.")
            : AreEqual(value, match, ignoreCase: false);

        object? Checked(object? result) => result is Missing
            ? throw call.Error(ExpressionErrorCode.MissingValue, "A case's result does not exist.")
            : result;
    }

    // A value an item expression computed: missing is missing_value.
    private static object? Present(OperatorCall call, object? value) => value is Missing
        ? throw call.Error(ExpressionErrorCode.MissingValue, "An item's value does not exist.")
        : value;

    private static object ConcatLists(OperatorCall call)
    {
        var joined = new List<object?>();
        for (var index = 0; index < call.Count; index++)
        {
            if (call.Kind(index) != Kind.List)
                throw call.Error(ExpressionErrorCode.TypeMismatch, "'concat' joins all texts or all lists.");
            joined.AddRange(call.List(index));
            call.CheckLength(joined.Count);
        }
        return joined;
    }

    // pick: one field name gives values, a list of field names keeps fields, an object renames.
    private static object? Pick(OperatorCall call)
    {
        var source = call.Value(0);
        var fields = call.Operands[1];
        Func<object?, object?> pick = fields switch
        {
            LiteralExpression { Value.ValueKind: JsonValueKind.String } => item => call.KeyFor(fields, item, field: true),
            LiteralExpression { Value.ValueKind: JsonValueKind.Array } names => item => Keep(call, item,
                names.Value.EnumerateArray().Select(name => name.ValueKind == JsonValueKind.String
                    ? name.GetString()!
                    : throw call.Error(ExpressionErrorCode.TypeMismatch, "'pick' keeps fields named by text.")).ToList()),
            OperatorExpression { Operator: Ops.List } names => item => Keep(call, item, names.Arguments.Select(name =>
                name is LiteralExpression { Value.ValueKind: JsonValueKind.String } text
                    ? text.Value.GetString()!
                    : throw call.Error(ExpressionErrorCode.TypeMismatch, "'pick' keeps fields named by text.")).ToList()),
            LiteralExpression { Value.ValueKind: JsonValueKind.Object } renames => item => renames.Value.EnumerateObject()
                .ToDictionary(pair => pair.Name, pair => call.KeyFor(new LiteralExpression(pair.Value), item, field: true)),
            OperatorExpression { Operator: Ops.Object } renames => item => Renamed(call, renames, item),
            _ => throw call.Error(ExpressionErrorCode.TypeMismatch,
                "'pick' takes a field name, a list of field names, or an object that renames.")
        };
        return KindOf(source) == Kind.List
            ? call.ResultList(Items(source).Select(pick).ToList())
            : pick(source);
    }

    // Keeps the named fields, nested ones nested; a field an item lacks is left out.
    private static Dictionary<string, object?> Keep(OperatorCall call, object? item, IReadOnlyList<string> names)
    {
        var kept = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var segments = ExpressionPath.Parse(name, relative: true).Segments;
            if (segments.Count == 0 || !ExpressionValues.TryReadFrom(item, segments, 0, out var value))
                continue;
            var parts = segments.Select(segment => segment.Name ?? segment.Index!.Value.ToString(CultureInfo.InvariantCulture)).ToArray();
            var target = kept;
            for (var index = 0; index < parts.Length - 1; index++)
            {
                if (!target.TryGetValue(parts[index], out var next) || next is not Dictionary<string, object?> nested)
                    target[parts[index]] = nested = new Dictionary<string, object?>(StringComparer.Ordinal);
                target = nested;
            }
            target[parts[^1]] = value;
        }
        return kept;
    }

    private static Dictionary<string, object?> Renamed(OperatorCall call, OperatorExpression renames, object? item)
    {
        if (renames.Arguments.Count % 2 != 0)
            throw call.Error(ExpressionErrorCode.Arity, "'object' takes key and value pairs.");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < renames.Arguments.Count; index += 2)
        {
            var key = call.EvaluateFor(renames.Arguments[index], item);
            if (KindOf(key) != Kind.Text)
                throw call.Error(ExpressionErrorCode.TypeMismatch, "An object's keys are text.");
            result[Text(key)!] = call.KeyFor(renames.Arguments[index + 1], item, field: true);
        }
        return result;
    }

    // sort: keys are a field name or an expression, {"desc": key} for descending; several keys in a list.
    private static object Sort(OperatorCall call)
    {
        var items = call.List(0);
        var keysOperand = call.Operands[1];
        var keys = keysOperand switch
        {
            OperatorExpression { Operator: Ops.List } list => list.Arguments,
            LiteralExpression { Value.ValueKind: JsonValueKind.Array } names =>
                names.Value.EnumerateArray().Select(name => (Expression)new LiteralExpression(name)).ToList(),
            _ => [keysOperand]
        };
        var order = keys.Select(key => key is OperatorExpression { Operator: Ops.Desc, Arguments.Count: 1 } desc
            ? (Key: desc.Arguments[0], Descending: true)
            : (Key: key, Descending: false)).ToList();

        var values = items.Select(item => order.Select(key => call.KeyFor(key.Key, item, field: true)).ToArray()).ToList();
        for (var position = 0; position < order.Count; position++)
        {
            var kinds = values.Select(row => KindOf(row[position])).Distinct().ToList();
            if (kinds.Count > 1)
                throw call.Error(ExpressionErrorCode.TypeMismatch,
                    $"'sort' compares keys of different types: {string.Join(", ", kinds.Select(Describe))}.");
            if (kinds is [var kind] && (TypeOf(kind) & ExpressionTypes.Ordered) == 0)
                throw call.Error(ExpressionErrorCode.TypeMismatch, $"'sort' orders numbers, text, dates and durations, not {Describe(kind)}.");
        }
        return Enumerable.Range(0, items.Count)
            .OrderBy(index => index, Comparer<int>.Create((left, right) =>
            {
                for (var position = 0; position < order.Count; position++)
                {
                    var compared = Compare(values[left][position], values[right][position], ignoreCase: false)!.Value;
                    if (compared != 0)
                        return order[position].Descending ? -compared : compared;
                }
                return 0;
            }))
            .Select(index => items[index])
            .ToList();
    }

    private static object Distinct(OperatorCall call)
    {
        var kept = new List<object?>();
        var seen = new List<object?>();
        foreach (var item in call.List(0))
        {
            var key = call.Count > 1 ? call.KeyFor(call.Operands[1], item, field: true) : item;
            if (seen.Any(other => AreEqual(other, key, ignoreCase: false)))
                continue;
            seen.Add(key);
            kept.Add(item);
        }
        return kept;
    }

    private static object? At(OperatorCall call)
    {
        var items = call.List(0);
        var number = call.Number(1);
        if (!number.TryGetInt32(out var index))
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"{number} is not an index.");
        if (index < 0)
            index += items.Count;
        return index >= 0 && index < items.Count ? items[index] : null;
    }

    private static List<object?> Flatten(IReadOnlyList<object?> items, int depth)
    {
        var flat = new List<object?>();
        foreach (var item in items)
        {
            if (depth > 0 && KindOf(item) == Kind.List)
                flat.AddRange(Flatten(Items(item), depth - 1));
            else
                flat.Add(item);
        }
        return flat;
    }

    private static object Group(OperatorCall call)
    {
        var groups = new List<(object? Key, List<object?> Items)>();
        foreach (var item in call.List(0))
        {
            var key = call.KeyFor(call.Operands[1], item, field: true);
            var index = groups.FindIndex(group => AreEqual(group.Key, key, ignoreCase: false));
            if (index < 0)
                groups.Add((key, [item]));
            else
                groups[index].Items.Add(item);
        }
        return groups.Select(group => (object?)(call.Count > 2
            ? new Dictionary<string, object?> { ["key"] = group.Key, ["value"] = Present(call, call.EvaluateFor(call.Operands[2], group.Items)) }
            : new Dictionary<string, object?> { ["key"] = group.Key, ["items"] = group.Items })).ToList();
    }

    private static object Zip(OperatorCall call)
    {
        var lists = Enumerable.Range(0, call.Count).Select(call.List).ToList();
        var length = lists.Min(list => list.Count);
        return Enumerable.Range(0, length).Select(index => (object?)lists.Select(list => list[index]).ToList()).ToList();
    }

    private static object Range(OperatorCall call)
    {
        var (start, end) = (call.Number(0), call.Number(1));
        var step = call.Count > 2 ? call.Number(2) : ExactNumber.One;
        if (step.IsZero)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "A range's step is not 0.");
        var span = (end - start).Divide(step);
        var count = span.Sign <= 0 ? 0 : span.Round(0, NumberRounding.Ceiling);
        if (count > call.Limits.ListLength)
            call.CheckLength(call.Limits.ListLength + 1);
        count.TryGetInt32(out var length);
        var result = new List<object?>(length);
        for (var index = 0; index < length; index++)
            result.Add(call.Result(start + step * index));
        return result;
    }

    // The numbers an aggregate is over: one list (through an optional item expression) or its operands.
    private static List<ExactNumber> Numbers(OperatorCall call, int keyIndex = 1)
    {
        var values = Values(call, keyIndex);
        return values.Select(value => KindOf(value) switch
        {
            Kind.Number => ExpressionValues.Number(value!),
            Kind.Null => throw call.Error(ExpressionErrorCode.MissingValue, $"'{call.Name}' meets a null."),
            var kind => throw call.Error(ExpressionErrorCode.TypeMismatch, $"'{call.Name}' takes numbers, not {Describe(kind)}.")
        }).ToList();
    }

    private static List<object?> Values(OperatorCall call, int keyIndex = 1)
    {
        if (call.Kind(0) == Kind.List)
        {
            if (keyIndex == 1 && call.Count > 2)
                throw call.Error(ExpressionErrorCode.Arity, $"'{call.Name}' over a list takes the list and one item expression.");
            var items = call.List(0);
            return call.Count > keyIndex
                ? items.Select(item => call.KeyFor(call.Operands[keyIndex], item, field: true)).ToList()
                : items.ToList();
        }
        return Enumerable.Range(0, call.Count).Select(call.Value).ToList();
    }

    private static List<ExactNumber> NonEmpty(OperatorCall call, List<ExactNumber> numbers) => numbers.Count > 0
        ? numbers
        : throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' of an empty list.");

    private static ExactNumber Mean(OperatorCall call, List<ExactNumber> numbers) =>
        call.Result(numbers.Aggregate(ExactNumber.Zero, (sum, next) => sum + next).Divide(numbers.Count));

    private static object Median(OperatorCall call)
    {
        var sorted = NonEmpty(call, Numbers(call)).Order().ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : call.Result((sorted[middle - 1] + sorted[middle]).Divide(2));
    }

    private static object? Extreme(OperatorCall call, int sign)
    {
        var values = Values(call);
        if (values.Count == 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' of an empty list.");
        var kinds = values.Select(KindOf).Distinct().ToList();
        if (kinds.Contains(Kind.Null))
            throw call.Error(ExpressionErrorCode.MissingValue, $"'{call.Name}' meets a null.");
        if (kinds.Count > 1 || (TypeOf(kinds[0]) & ExpressionTypes.Ordered) == 0)
            throw call.Error(ExpressionErrorCode.TypeMismatch,
                $"'{call.Name}' compares values of one ordered type, not {string.Join(", ", kinds.Select(Describe))}.");
        return values.Aggregate((best, next) => Compare(next, best, ignoreCase: false) * sign > 0 ? next : best);
    }

    private static ExactNumber Variance(OperatorCall call)
    {
        var numbers = NonEmpty(call, Numbers(call));
        var sample = call.Options is { } options && options.TryGetProperty("sample", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (sample && numbers.Count < 2)
            throw call.Error(ExpressionErrorCode.InvalidArgument, "A sample variance needs at least two values.");
        var mean = Mean(call, numbers);
        var squares = numbers.Aggregate(ExactNumber.Zero, (sum, next) => call.Result(sum + (next - mean) * (next - mean)));
        return call.Result(squares.Divide(sample ? numbers.Count - 1 : numbers.Count));
    }

    private static object Percentile(OperatorCall call)
    {
        var p = call.Number(1);
        if (p < ExactNumber.Zero || p > (ExactNumber)100)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"A percentile is between 0 and 100, not {p}.");
        var sorted = NonEmpty(call, Numbers(call, keyIndex: 2)).Order().ToList();
        var rank = p.Divide(100) * (sorted.Count - 1);
        var lower = rank.Round(0, NumberRounding.Floor);
        lower.TryGetInt32(out var index);
        var fraction = rank - lower;
        return fraction.IsZero
            ? sorted[index]
            : call.Result(sorted[index] + fraction * (sorted[index + 1] - sorted[index]));
    }

    private static object Merge(OperatorCall call)
    {
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < call.Count; index++)
        {
            foreach (var (key, value) in Members(call.Value(index)) ?? throw call.Error(ExpressionErrorCode.TypeMismatch,
                         "'merge' merges objects whose fields can be read."))
                merged[key] = value;
        }
        return merged;
    }

    private static object BuildObject(OperatorCall call)
    {
        if (call.Count % 2 != 0)
            throw call.Error(ExpressionErrorCode.Arity, "'object' takes key and value pairs.");
        var built = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < call.Count; index += 2)
        {
            if (call.Kind(index) != Kind.Text)
                throw call.Error(ExpressionErrorCode.TypeMismatch, "An object's keys are text.");
            built[call.Text(index)] = call.Value(index + 1);
        }
        return built;
    }

    // An approximate result: computed in binary floating point, finite, returned as a decimal.
    private static ExactNumber Approximate(OperatorCall call, double value) => double.IsFinite(value)
        ? call.Result(ExactNumber.From(value))
        : throw call.Error(ExpressionErrorCode.NumberOutOfRange, $"'{call.Name}' computes a number beyond the largest finite double.");

    private static double Hypot(double x, double y)
    {
        // Scaled, so that squaring neither overflows nor underflows.
        (x, y) = (Math.Abs(x), Math.Abs(y));
        var scale = Math.Max(x, y);
        if (scale == 0)
            return 0;
        (x, y) = (x / scale, y / scale);
        return scale * Math.Sqrt(x * x + y * y);
    }

    private static double Positive(OperatorCall call, int index)
    {
        var number = call.Number(index);
        return number.Sign > 0
            ? number.ToDouble()
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' takes a positive number, not {number}.");
    }

    private static double UnitInterval(OperatorCall call)
    {
        var number = call.Number(0);
        return number.Abs() <= ExactNumber.One
            ? number.ToDouble()
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' takes a number from -1 to 1, not {number}.");
    }

    // A root: exact when the number is an exact power, otherwise approximate.
    private static ExactNumber Root(OperatorCall call, int degree)
    {
        var number = call.Number(0);
        if (degree % 2 == 0 && number.Sign < 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' of a negative number, {number}.");
        if (number.IsZero)
            return number;
        var (unscaled, scale) = (BigInteger.Abs(number.Unscaled), number.Scale);
        var shift = ((scale % degree) + degree) % degree;
        if (shift != 0)
        {
            unscaled *= BigInteger.Pow(10, degree - shift);
            scale += degree - shift;
        }
        var root = IntegerRoot(unscaled, degree);
        if (BigInteger.Pow(root, degree) == unscaled)
            return ExactNumber.Create(number.Sign * root, scale / degree);
        var value = number.ToDouble();
        return Approximate(call, degree == 2 ? Math.Sqrt(value) : Math.Cbrt(value));
    }

    // The integer root, rounded down, by Newton's method.
    private static BigInteger IntegerRoot(BigInteger value, int degree)
    {
        if (value < 2)
            return value;
        var guess = BigInteger.One << (int)((value.GetBitLength() + degree - 1) / degree);
        while (true)
        {
            var next = ((degree - 1) * guess + value / BigInteger.Pow(guess, degree - 1)) / degree;
            if (next >= guess)
                return guess;
            guess = next;
        }
    }

    private static object Pow(OperatorCall call)
    {
        var (number, exponent) = (call.Number(0), call.Number(1));
        if (!exponent.IsInteger)
        {
            if (number.Sign < 0)
                throw call.Error(ExpressionErrorCode.InvalidArgument,
                    $"A negative number, {number}, to a fractional power, {exponent}, is not a real number.");
            if (number.IsZero)
                return exponent.Sign > 0 ? ExactNumber.Zero : throw new DivideByZeroException();
            return Approximate(call, Math.Pow(number.ToDouble(), exponent.ToDouble()));
        }

        if (number.IsZero)
            return exponent.Sign switch { > 0 => ExactNumber.Zero, 0 => ExactNumber.One, _ => throw new DivideByZeroException() };
        if (!exponent.Abs().TryGetInt32(out var power))
            return OutOfRange();
        if (number.Abs() == ExactNumber.One)
            return number.Sign < 0 && power % 2 != 0 ? number : ExactNumber.One;
        // Too large or too precise is known from the size of the result, before computing it.
        var magnitude = Math.Log10(Math.Abs(number.ToDouble())) * power;
        if (exponent.Sign > 0 && magnitude > 309)
            return OutOfRange();
        // A power has at least (digits - 1) × power + 1 digits; a reciprocal of a vast power is not worth computing.
        if ((long)(number.SignificantDigits - 1) * power + 1 > call.Limits.SignificantDigits ||
            (exponent.Sign < 0 && Math.Abs(magnitude) > 10 * call.Limits.SignificantDigits))
            throw new ExpressionException(ExpressionErrorCode.LimitExceeded,
                $"'{call.Name}' computes a number of more than {call.Limits.SignificantDigits} significant digits.",
                call.Name, ExpressionLimits.SignificantDigitsName);
        var raised = ExactNumber.Create(BigInteger.Pow(number.Unscaled, power), checked(number.Scale * power));
        return call.Result(exponent.Sign > 0 ? raised : ExactNumber.One.Divide(raised));

        ExactNumber OutOfRange() => throw call.Error(ExpressionErrorCode.NumberOutOfRange,
            $"{number} to the power {exponent} is beyond the largest finite double.");
    }

    private static BigInteger WholeNumber(OperatorCall call, int index)
    {
        var number = call.Number(index);
        return number.TryGetInteger(out var integer)
            ? integer
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"'{call.Name}' takes whole numbers, not {number}.");
    }

    private static IEnumerable<BigInteger> Whole(OperatorCall call) =>
        Enumerable.Range(0, call.Count).Select(index => WholeNumber(call, index)).ToList();

    private static int Bits(OperatorCall call)
    {
        var bits = WholeNumber(call, 1);
        return bits >= 0 && bits <= 1100
            ? (int)bits
            : throw call.Error(ExpressionErrorCode.InvalidArgument, $"A shift is from 0 to 1100 bits, not {bits}.");
    }

    private static object ShiftLeft(OperatorCall call)
    {
        var value = WholeNumber(call, 0);
        var bits = Bits(call);
        return value.IsZero ? ExactNumber.Zero : call.Result(value << bits);
    }

    private static object Factorial(OperatorCall call)
    {
        var n = WholeNumber(call, 0);
        if (n.Sign < 0)
            throw call.Error(ExpressionErrorCode.InvalidArgument, $"'factorial' takes a whole number from 0, not {n}.");
        // 171! is the first above the largest finite double.
        if (n > 170)
            throw call.Error(ExpressionErrorCode.NumberOutOfRange, $"{n}! is beyond the largest finite double.");
        var result = BigInteger.One;
        for (var factor = 2; factor <= (int)n; factor++)
            result *= factor;
        return call.Result(result);
    }
}
