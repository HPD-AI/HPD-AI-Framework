using System.Text;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Expressions;
using static HPD.Graph.Core.Expressions.ExpressionValues;
using Ops = HPD.Graph.Abstractions.Expressions.ExpressionOperators;

namespace HPD.Graph.Core.Expressions;

/// <summary>The implementations of the built-in operators, by name.</summary>
internal static class BuiltInOperators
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
            [Ops.Concat] = Concat,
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
            [Ops.Add] = call => Fold(call, (sum, next) => sum + next),
            [Ops.Sub] = call => call.Result(call.Number(0) - call.Number(1)),
            [Ops.Mul] = call => Fold(call, (product, next) => product * next),
            [Ops.Div] = call => call.Result(call.Number(0).Divide(call.Number(1))),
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
            }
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
}
