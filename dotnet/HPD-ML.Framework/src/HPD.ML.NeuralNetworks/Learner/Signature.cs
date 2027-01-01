namespace HPD.ML.NeuralNetworks;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>What the label asks for. Saved as a number, so append new ones.</summary>
internal enum Answer
{
    Amount,
    YesNo,
    Class
}

/// <summary>What goes into a network and what comes out, which the columns decide.</summary>
internal sealed class Signature(Feature[] features, Answer answer, int outputs)
{
    private int?[] _tableSizes = new int?[features.Length];

    public Feature[] Features => features;
    public Answer Answer => answer;

    /// <summary>How many numbers the network must give for each row.</summary>
    public int Outputs => outputs;

    /// <summary>The shape of the labels of a batch: the numbers of the classes, one for each row, or numbers for each row.</summary>
    public int[] TargetShape(int rows) => answer == Answer.Class ? [rows] : [rows, outputs];

    /// <summary>For amounts: how the numbers of the network and the label belong together.</summary>
    public Scaling? Scaling { get; set; } = answer == Answer.Amount ? Scaling.None(outputs) : null;

    /// <summary>What a label asks for, or an error if no network can learn it.</summary>
    public static (Answer Answer, int Outputs) Of(ISchema schema, string label, int? classes)
    {
        var (answer, outputs) = Read(schema, label, classes);
        return NewColumns(answer, outputs).Any(c => c.Name == label)
            ? throw new InvalidOperationException(
                $"The label is named '{label}', and so is a column that the model adds. Rename the column first, for example with new ColumnRenameTransform(\"{label}\", \"Actual{label}\").")
            : (answer, outputs);
    }

    private static (Answer Answer, int Outputs) Read(ISchema schema, string label, int? classes)
    {
        var type = Feature.Find(schema, label).Type;
        var element = Feature.Element(type);
        bool list = Feature.IsList(type);

        if (classes is { } count)
            return !list && element != typeof(bool) && Feature.IsNumber(element)
                ? (Answer.Class, count)
                : throw new InvalidOperationException(
                    $"'{label}' holds {Feature.Describe(type)}, but classes are whole numbers from 0. " +
                    (element == typeof(bool) ? "Leave out 'classes' for yes/no." : "Use ValueToKey first."));
        if (element == typeof(string))
            throw new InvalidOperationException(
                $"'{label}' holds text. If it is a class, use ValueToKey first and say how many classes there are.");
        if (list ? element != typeof(float) : !Feature.IsNumber(element))
            throw new InvalidOperationException(
                $"'{label}' holds {Feature.Describe(type)}, but a label is a bool, a number or a float[]. Convert the column first.");
        if (list)
            return type.Dimensions is [> 0 and var size]
                ? (Answer.Amount, size)
                : throw new InvalidOperationException(
                    $"The size of '{label}' is not declared, so it is not known what the network must give. " +
                    "Declare it in the schema as FieldType.Vector<float>(n).");
        return (element == typeof(bool) ? Answer.YesNo : Answer.Amount, 1);
    }

    public static ISchema OutputSchema(ISchema schema, Answer answer, int outputs)
        => new Schema([.. schema.Columns, .. NewColumns(answer, outputs)], schema.Level);

    private static Column[] NewColumns(Answer answer, int outputs)
    {
        var score = new Column("Score", outputs == 1 ? FieldType.Scalar<float>() : FieldType.Vector<float>(outputs));
        return answer switch
        {
            Answer.YesNo => [score, new("Probability", FieldType.Scalar<float>()), new("PredictedLabel", FieldType.Scalar<bool>())],
            Answer.Class => [score, new("PredictedLabel", FieldType.Scalar<uint>())],
            _ => [score]
        };
    }

    /// <summary>
    /// Records the network once. That settles the shape of every weight, because the sizes come from the columns, and
    /// finds what is wrong with the network before all rows are read.
    /// </summary>
    public void Settle(Module network)
    {
        using var recording = new Recording(training: false);
        var (inputs, output) = Record(network, [.. features.Select(f => f.IsWords ? new[] { 1, 1 } : [1, .. f.Shape])]);
        if (recording.Now.Keys.Except(network.Numbers().Select(n => n.Stored)).FirstOrDefault() is { } lost)
            throw new InvalidOperationException(
                $"The network uses numbers of {lost.Leaf} that would not be saved. Keep every layer, weight and state in a field of " +
                "its class, and create none in Compute.");
        Tensor[] others =
        [
            .. recording.Randoms.Select(r => r.Numbers), .. recording.Now.Keys.Select(s => s.Leaf!),
            .. recording.Caches.Values.Select(c => c.Leaf)
        ];
        var sizes = new Graph([.. inputs, .. others], [output]).TableSizes();
        _tableSizes = [.. inputs.Select(x => sizes.TryGetValue(x, out int size) ? size : (int?)null)];
        recording.Complete();
    }

    /// <summary>What the network gives for inputs of these shapes. It is called in a recording.</summary>
    public (Tensor[] Inputs, Tensor Output) Record(Module network, IReadOnlyList<int[]> shapes)
    {
        Tensor[] inputs = [.. shapes.Select(s => new Tensor(Op.Input, s))];
        int rows = shapes[0][0];
        var output = network.Forward(Columns(inputs));
        if (output.Sizes.SequenceEqual([rows, outputs]))
            return (inputs, output);

        if (output.Sizes is [_, > 1 and var several] && output.Sizes[0] == rows && answer == Answer.Amount && outputs == 1)
            throw new InvalidOperationException(
                $"The network gives {several} numbers per row, but the label is one number. If it is a class, add " +
                $"'classes: {several}'. Otherwise end the network with Dense(1).");
        throw new InvalidOperationException(
            $"For {rows} row(s) the network must give {Tensor.Describe([rows, outputs])}, but it gives {output}. End it with " +
            $"Dense({outputs}){(output.Sizes.Length == 2 ? "" : ", after Flatten if a row has more than one axis")}.");
    }

    public Columns Columns(IReadOnlyList<Tensor> inputs)
        => new(features.Select((f, i) => (f.Name, inputs[i])).ToDictionary());

    /// <summary>What to keep of each feature in a row: numbers, or a <see cref="LateValue"/> to give to <see cref="Read(object, int, RowPlace)"/>.</summary>
    /// <param name="check">Whether to find out now if a late value can be read.</param>
    public object[] Keep(IRow row, RowPlace place, bool check)
    {
        var kept = new object[features.Length];
        for (int i = 0; i < kept.Length; i++)
            kept[i] = features[i].Keep(row, place, _tableSizes[i], check);
        return kept;
    }

    /// <summary>The numbers of one feature, from what was kept of a row.</summary>
    public float[] Read(object kept, int feature, RowPlace place)
        => features[feature].Read(kept, place, _tableSizes[feature]);

    /// <summary>Refuses numbers that are too large to learn from, unless they are the numbers of words.</summary>
    public void CheckSize(float[] numbers, int feature, RowPlace place)
    {
        if (!features[feature].IsWords && _tableSizes[feature] is null)
            features[feature].CheckSize(numbers, place);
    }

    /// <summary>The label of a row, in its own units.</summary>
    public float[] ReadTarget(IRow row, string label, RowPlace place)
    {
        var stored = row.GetValue<object?>(label);
        switch (answer)
        {
            case Answer.YesNo:
                return RowValue.TryConvert<bool>(stored, out bool yes) ? [yes ? 1 : 0] : throw Wrong("a bool");

            case Answer.Class:
                if (!RowValue.TryConvert<int>(stored, out int right))
                    throw stored is IFormattable number
                        ? new InvalidOperationException(
                            $"The label '{label}' is {number.ToString(null, CultureInfo.InvariantCulture)} in {place}, but a class is a whole " +
                            "number from 0. Use ValueToKey to number the classes, or leave out 'classes' if the label is an amount.")
                        : Wrong("a whole number");
                if (right < 0 || right >= outputs)
                    throw new InvalidOperationException(
                        $"'{label}' has class {right} in {place}, but with classes: {outputs} they go from 0 to {outputs - 1}. " +
                        "Set 'classes' to the number of classes, and number them from 0.");
                return [right];

            default:
                float[] amounts = stored is float[] several ? several
                    : outputs == 1 && RowValue.TryConvert<float>(stored, out float single) ? [single]
                    : throw Wrong(outputs == 1 ? "a number" : $"a float[] of {outputs}");
                if (amounts.Length != outputs)
                    throw new InvalidOperationException(
                        $"The label '{label}' has {amounts.Length} numbers in {place}, but {outputs} are declared. Every row must have as many.");
                if (Array.FindIndex(amounts, a => !float.IsFinite(a)) is >= 0 and var missing)
                    throw new InvalidOperationException(
                        $"The label '{label}' has {amounts[missing]} in {place}, and a network cannot learn from that. " +
                        "Drop rows without a label first.");
                return amounts;
        }

        InvalidOperationException Wrong(string needed) => new(
            $"The label '{label}' holds {(stored is null ? "null" : "a " + stored.GetType().Name)} in {place}, but must be {needed}. " +
            "Convert the column, or drop such rows first.");
    }

    /// <summary>The inputs for some of the rows together.</summary>
    public Values[] Batch(ArraySegment<float[][]> rows, ReadOnlySpan<int> part)
    {
        var batch = new Values[features.Length];
        for (int f = 0; f < batch.Length; f++)
        {
            int longest = 0;
            foreach (int row in part)
                longest = Math.Max(longest, rows[row][f].Length);
            batch[f] = features[f].Empty(part.Length, features[f].Width(longest));
            for (int i = 0; i < part.Length; i++)
                Feature.Fill(batch[f], i, rows[part[i]][f]);
        }
        return batch;
    }
}
