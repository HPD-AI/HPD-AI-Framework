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

    /// <summary>How many numbers the label of a row has: one for a class, which is its number.</summary>
    public int TargetWidth => answer == Answer.Class ? 1 : outputs;

    /// <summary>For amounts: how the numbers of the network and the label belong together.</summary>
    public Scaling? Scaling { get; set; } = answer == Answer.Amount ? Scaling.None(outputs) : null;

    /// <summary>What a label asks for, or an error if no network can learn it.</summary>
    public static (Answer Answer, int Outputs) Of(DataSchema schema, string label, int? classes)
    {
        var (answer, outputs) = Read(schema, label, classes);
        return NewColumns(answer, outputs).Any(c => c.Name == label)
            ? throw new InvalidOperationException(
                $"The label is named '{label}', and so is a column that the model adds. Rename the column first, for example with new ColumnRenameTransform(\"{label}\", \"Actual{label}\").")
            : (answer, outputs);
    }

    private static (Answer Answer, int Outputs) Read(DataSchema schema, string label, int? classes)
    {
        var type = Feature.Find(schema, label).Type;
        bool list = Feature.IsList(type);

        if (classes is { } count)
            return type.IsNumber && type.Kind != DataKind.Bool
                ? (Answer.Class, count)
                : throw new InvalidOperationException(
                    $"'{label}' holds {type}, but classes are whole numbers from 0. " +
                    (type.Kind == DataKind.Bool ? "Leave out 'classes' for yes/no." : "Use ValueToKey first."));
        if (type.Kind is DataKind.Text or DataKind.Categorical)
            throw new InvalidOperationException(
                $"'{label}' holds text. If it is a class, use ValueToKey first and say how many classes there are.");
        if (list ? type.Element!.Kind != DataKind.Float32 : !type.IsNumber)
            throw new InvalidOperationException(
                $"'{label}' holds {type}, but a label is a bool, a number or a vector of Float32. Convert the column first.");
        if (list)
            return type is { Kind: DataKind.Vector, Shape.Count: 1 }
                ? (Answer.Amount, type.Size)
                : throw new InvalidOperationException(
                    $"The size of '{label}' is not declared, so it is not known what the network must give. " +
                    "Declare it in the schema as DataType.Vector(DataType.Float32, n).");
        return (type.Kind == DataKind.Bool ? Answer.YesNo : Answer.Amount, 1);
    }

    public static DataSchema OutputSchema(DataSchema schema, Answer answer, int outputs)
        => schema.With(NewColumns(answer, outputs));

    /// <summary>The columns that a network adds.</summary>
    public static DataField[] NewColumns(Answer answer, int outputs)
    {
        var score = new DataField("Score", outputs == 1 ? DataType.Float32 : DataType.Vector(DataType.Float32, outputs));
        return answer switch
        {
            Answer.YesNo => [score, new("Probability", DataType.Float32), new("PredictedLabel", DataType.Bool)],
            Answer.Class => [score, new("PredictedLabel", DataType.UInt32)],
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

    /// <summary>The features in the rows of a batch.</summary>
    public FeatureColumn[] Bind(ColumnBatch batch)
    {
        var columns = new FeatureColumn[features.Length];
        for (int i = 0; i < columns.Length; i++)
            columns[i] = new(features[i], batch, _tableSizes[i]);
        return columns;
    }

    /// <summary>The label in the rows of a batch.</summary>
    public TargetColumn Target(ColumnBatch batch, string label) => new(this, batch, label);

    /// <summary>The inputs for some of the rows of a batch together. Their large values must be loaded.</summary>
    public Values[] Batch(FeatureColumn[] columns, ReadOnlySpan<int> rows)
    {
        var batch = new Values[columns.Length];
        for (int f = 0; f < batch.Length; f++)
        {
            int longest = 0;
            foreach (int row in rows)
                longest = Math.Max(longest, columns[f].Row(row).Length);
            batch[f] = features[f].Empty(rows.Length, features[f].Width(longest));
            for (int i = 0; i < rows.Length; i++)
                Feature.Fill(batch[f], i, columns[f].Row(rows[i]));
        }
        return batch;
    }
}

/// <summary>The label in the rows of one batch, in its own units.</summary>
internal sealed class TargetColumn
{
    private readonly Signature _signature;
    private readonly string _label;
    private readonly ColumnData _column;
    private readonly double[]? _numbers; // of a column of one number per row

    public TargetColumn(Signature signature, ColumnBatch batch, string label)
    {
        (_signature, _label) = (signature, label);
        _column = batch[label];
        if (_column.Type.IsNumber)
            _numbers = batch.ReadDoubles(label, MissingNumbers.NaN);
    }

    public void Read(int row, RowPlace place, Span<float> into)
    {
        int outputs = _signature.Outputs;
        bool there = !_column.IsMissing(row);
        switch (_signature.Answer)
        {
            case Answer.YesNo:
                into[0] = there && _column.Type.Kind == DataKind.Bool ? (float)_numbers![row] : throw Wrong("a bool");
                break;

            case Answer.Class:
                if (!there || _numbers is null)
                    throw Wrong("a whole number");
                double right = _numbers[row];
                if (!double.IsInteger(right))
                    throw new InvalidOperationException(
                        $"The label '{_label}' is {right.ToString(CultureInfo.InvariantCulture)} in {place}, but a class is a whole " +
                        "number from 0. Use ValueToKey to number the classes, or leave out 'classes' if the label is an amount.");
                if (right < 0 || right >= outputs)
                    throw new InvalidOperationException(
                        $"'{_label}' has class {right.ToString(CultureInfo.InvariantCulture)} in {place}, but with classes: {outputs} they go " +
                        $"from 0 to {outputs - 1}. Set 'classes' to the number of classes, and number them from 0.");
                into[0] = (float)right;
                break;

            default:
                if (there && _numbers is not null && outputs == 1)
                    into[0] = (float)_numbers[row];
                else
                    Several(row, place, there, into);
                if (Feature.FirstMissing(into) is >= 0 and var missing)
                    throw new InvalidOperationException(
                        $"The label '{_label}' has {into[missing]} in {place}, and a network cannot learn from that. " +
                        "Drop rows without a label first.");
                break;
        }

        InvalidOperationException Wrong(string needed) => new(
            $"The label '{_label}' holds {(_column.IsMissing(row) ? "null" : _column.Type.ToString())} in {place}, but must be {needed}. " +
            "Convert the column, or drop such rows first.");
    }

    private void Several(int row, RowPlace place, bool there, Span<float> into)
    {
        var type = _column.Type;
        if (!there || !Feature.IsList(type) || type.Element!.Kind != DataKind.Float32)
            throw new InvalidOperationException(
                $"The label '{_label}' holds {(there ? type.ToString() : "null")} in {place}, but must be " +
                $"{(into.Length == 1 ? "a number" : $"a vector of {into.Length} floats")}. Convert the column, or drop such rows first.");
        var (start, count) = type.Kind == DataKind.List ? _column.List().Range(row) : (row * type.Size, type.Size);
        if (count != into.Length)
            throw new InvalidOperationException(
                $"The label '{_label}' has {count} numbers in {place}, but {into.Length} are declared. Every row must have as many.");
        var values = type.Kind == DataKind.List ? _column.List().Child.Column<float>() : _column.Column<float>();
        var present = values.ElementValidity;
        for (int i = 0; i < count; i++)
            into[i] = present[start + i] ? values.Values[start + i] : float.NaN;
    }
}
