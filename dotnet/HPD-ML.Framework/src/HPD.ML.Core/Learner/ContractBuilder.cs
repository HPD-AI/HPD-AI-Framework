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

        return new ModelContract(
        [
            new ModelOperation(
                ModelContract.Predict,
                new Schema(inputs),
                new Schema([.. outputs.Select(name => schema.FindByName(name)!)]))
        ]);
    }

    private static IEnumerable<ITransform> Steps(ITransform transform)
        => transform is ComposedTransform composed ? composed.Transforms.SelectMany(Steps) : [transform];
}
