namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Works out what a fitted transform takes and gives. Inputs are the columns its steps read and do not make
/// themselves. Outputs are the columns its steps add or replace, unless a later step uses them up.
/// </summary>
internal static class ContractBuilder
{
    public static ModelContract? Build(ITransform transform, ISchema trainedOn, IReadOnlySet<string>? trainingOnly)
    {
        var inputs = new List<IColumn>();
        var outputs = new List<string>();
        var made = new HashSet<string>();
        var schema = trainedOn;
        var walked = new List<(string[] Reads, string[] Makes)>();
        var known = new Dictionary<string, IReadOnlyList<string>>();
        var files = new HashSet<string>();
        var others = new Dictionary<string, ModelOperation>();
        bool stateful = false;
        // A step before a learner may need the label too, such as one that copies it. Then it has to be given.
        trainingOnly = trainingOnly?.Where(name => WorksWithout(transform, trainedOn, name)).ToHashSet();

        foreach (var step in Steps(transform))
        {
            if (step is not IRequiresColumns consumer)
                return null;

            var after = step.GetOutputSchema(schema);
            // A column that a step leaves alone stays the same object.
            string[] produced =
            [
                .. after.Columns
                    .Where(c => !c.IsHidden && !ReferenceEquals(schema.FindByName(c.Name), c))
                    .Select(c => c.Name)
            ];

            stateful |= step.Properties.IsStateful;
            if (step is IProvidesOperations provider)
                foreach (var operation in provider.Operations(schema))
                    others[operation.Name] = operation with
                    {
                        Inputs = Traced(operation.Inputs, walked, trainedOn, trainingOnly),
                        Stateful = operation.Stateful || stateful
                    };
            walked.Add(([.. consumer.RequiredColumns.Select(c => c.Name)], produced));

            // What the first steps that read a column as it was given say of it.
            foreach (var need in consumer.RequiredColumns.Where(n => !made.Contains(n.Name)))
            {
                if (need.Values is not null)
                    known.TryAdd(need.Name, need.Values);
            }

            // A column that becomes a file name further on is one itself: a copy of it may be what is opened.
            foreach (var need in consumer.RequiredColumns.Where(n => n.Kind == ColumnKind.File))
            {
                var from = new HashSet<string> { need.Name };
                for (int i = walked.Count - 2; i >= 0; i--)
                    if (walked[i].Makes.Any(from.Contains))
                        from.UnionWith(walked[i].Reads);
                files.UnionWith(from);
            }

            foreach (var need in consumer.RequiredColumns)
            {
                if (trainingOnly?.Contains(need.Name) != true && !made.Contains(need.Name)
                    && inputs.All(c => c.Name != need.Name))
                {
                    inputs.Add(schema.FindByName(need.Name) ?? throw new InvalidOperationException(
                        $"{step.GetType().Name} reads column '{need.Name}', which the training data does not have."));
                }

                // A step that makes nothing, such as one that selects columns, uses nothing up.
                if (need.UsesUp && produced.Length > 0)
                    outputs.Remove(need.Name);
            }

            foreach (var name in produced)
            {
                made.Add(name);
                if (!outputs.Contains(name) && trainingOnly?.Contains(name) != true)
                    outputs.Add(name);
            }

            outputs.RemoveAll(name => after.FindByName(name) is null);
            schema = after;
        }

        ModelOperation[] operations =
        [
            new(
                ModelContract.Predict,
                new Schema(inputs),
                new Schema([.. outputs.Select(name => schema.FindByName(name)!)]),
                [], stateful),
            .. others.Values
        ];
        return new ModelContract([.. operations.Select(o => o with
        {
            Details = [.. o.Inputs.Columns.Select(c => Detail(c, known, files))]
        })]);
    }

    private static bool WorksWithout(ITransform transform, ISchema trainedOn, string column)
    {
        try
        {
            transform.GetOutputSchema(
                new Schema([.. trainedOn.Columns.Where(c => c.Name != column)], trainedOn.Level));
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static InputDetail Detail(
        IColumn column, Dictionary<string, IReadOnlyList<string>> known, HashSet<string> files)
    {
        if (files.Contains(column.Name))
            return new(column.Name, ValueKind.File);
        if (known.TryGetValue(column.Name, out var values))
            return new(column.Name, ValueKind.Category, values);

        var type = Nullable.GetUnderlyingType(column.Type.ClrType) ?? column.Type.ClrType;
        var kind = column.Type.IsVector || type.IsArray ? ValueKind.Numbers
            : type == typeof(bool) ? ValueKind.YesNo
            : type == typeof(string) ? ValueKind.Text
            : type == typeof(DateTime) || type == typeof(DateTimeOffset) ? ValueKind.Time
            : type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? ValueKind.Number
            : ValueKind.WholeNumber;
        return new(column.Name, kind);
    }

    /// <summary>What must be given, so that the steps before can make the columns that an operation reads.</summary>
    private static Schema Traced(
        ISchema needed, List<(string[] Reads, string[] Makes)> before, ISchema trainedOn, IReadOnlySet<string>? trainingOnly)
    {
        var names = needed.Columns.Select(c => c.Name).ToList();
        for (int i = before.Count - 1; i >= 0; i--)
        {
            var (reads, makes) = before[i];
            if (!makes.Any(names.Contains))
                continue;
            names.RemoveAll(makes.Contains);
            names.AddRange(reads.Where(r => trainingOnly?.Contains(r) != true && !names.Contains(r)));
        }

        return new([.. names.Select(name => trainedOn.FindByName(name) ?? needed.FindByName(name)!)]);
    }

    internal static IEnumerable<ITransform> Steps(ITransform transform)
        => transform is ComposedTransform composed ? composed.Transforms.SelectMany(Steps) : [transform];
}
