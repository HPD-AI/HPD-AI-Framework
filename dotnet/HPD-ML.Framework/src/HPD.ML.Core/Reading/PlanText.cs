namespace HPD.ML.Core;

using System.Globalization;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>What the steps of a plan do, as text, as far as it can be looked at. A delegate says only what it gives.</summary>
internal static class PlanText
{
    public static string Step(StepNode step)
    {
        var text = new StringBuilder();
        switch (step)
        {
            case FilterNode { Condition: { } condition } filter:
                Part(text, "filter");
                Part(text, Expression(condition, filter.Input.Schema, out _));
                break;
            case SelectNode select:
                Part(text, "select");
                foreach (var (from, i) in select.From.Select((from, i) => (from, i)))
                    Part(text, $"{from} {select.Schema[i].Name}");
                break;
            case ComputeNode { Expression: { } expression } compute:
                Part(text, "compute");
                Part(text, compute.Names.Single());
                Part(text, Expression(expression, compute.Input.Schema, out _));
                break;
            case SampleNode sample:
                Part(text, "sample");
                Part(text, sample.Settings);
                break;
            default:
                Part(text, step.GetType().Name);
                foreach (var field in step.Schema.Fields)
                    Part(text, $"{field.Name}: {field.Type}");
                break;
        }
        return text.ToString();
    }

    /// <summary>The steps from the source up, and the columns of each source.</summary>
    public static string Whole(PlanNode node)
    {
        var text = new StringBuilder();
        Add(node);
        return text.ToString();

        void Add(PlanNode at)
        {
            // Keeping what was computed is not a step of the plan.
            if (at is KeptPlan kept)
            {
                Add(kept.Plan);
                return;
            }
            foreach (var input in at.Inputs)
                Add(input);
            // A concatenation names its sources' plans itself.
            if (at is ConcatNode concat)
                foreach (var source in concat.Sources)
                    Add(PlanNode.Of(source));
            if (at is StepNode step)
                Part(text, Step(step));
            else
            {
                Part(text, at.GetType().Name);
                if (at is OperatorNode operation)
                    Part(text, operation.Settings);
                foreach (var field in at.Schema.Fields)
                    Part(text, $"{field.Name}: {field.Type}");
            }
        }
    }

    // Every part says its length, so that no two lists of parts read alike.
    private static void Part(StringBuilder text, string part) => text.Append(part.Length).Append(':').Append(part);

    public static bool HoldsLarge(DataType type)
        => type.Kind == DataKind.Large
        || type.Element is { } element && HoldsLarge(element)
        || type.Fields.Any(f => HoldsLarge(f.Type));

    /// <param name="whole">False if it holds a value of a type of your own, which is not in the text.</param>
    public static string Expression(Expr expression, DataSchema schema, out bool whole)
    {
        var text = new StringBuilder();
        bool all = true;
        Write(expression);
        whole = all;
        return text.ToString();

        void Write(Expr e)
        {
            text.Append(e.Op).Append('<').Append(e.Bind(schema)).Append(">(");
            if (e.Op == ExprOp.Column)
                Part(text, e.ColumnNames.Single());
            else if (e.Op == ExprOp.Literal)
            {
                if (Literal(e) is { } value)
                    Part(text, value);
                else
                    all = false;
            }
            foreach (var operand in e.Operands)
                Write(operand);
            text.Append(')');
        }
    }

    private static string? Literal(Expr e)
    {
        var invariant = CultureInfo.InvariantCulture;
        return e switch
        {
            Literal<bool> v => v.Value ? "true" : "false",
            Literal<sbyte> v => v.Value.ToString(invariant),
            Literal<short> v => v.Value.ToString(invariant),
            Literal<int> v => v.Value.ToString(invariant),
            Literal<long> v => v.Value.ToString(invariant),
            Literal<byte> v => v.Value.ToString(invariant),
            Literal<ushort> v => v.Value.ToString(invariant),
            Literal<uint> v => v.Value.ToString(invariant),
            Literal<ulong> v => v.Value.ToString(invariant),
            Literal<Half> v => BitConverter.HalfToUInt16Bits(v.Value).ToString(invariant),
            Literal<float> v => BitConverter.SingleToUInt32Bits(v.Value).ToString(invariant),
            Literal<double> v => BitConverter.DoubleToUInt64Bits(v.Value).ToString(invariant),
            Literal<decimal> v => v.Value.ToString(invariant),
            Literal<string> v => v.Value,
            Literal<byte[]> v => Convert.ToHexString(v.Value),
            Literal<DateTime> v => $"{v.Value.Ticks} {v.Value.Kind}",
            Literal<DateOnly> v => v.Value.DayNumber.ToString(invariant),
            Literal<TimeOnly> v => v.Value.Ticks.ToString(invariant),
            Literal<Guid> v => v.Value.ToString(),
            _ => null
        };
    }
}
