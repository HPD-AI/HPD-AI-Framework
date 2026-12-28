namespace HPD.ML.Core;

using HPD.ML.Abstractions;

public static class DriftExtensions
{
    extension(IModel model)
    {
        /// <summary>
        /// How far some rows, and the model's answers to them, are from what the model was trained on. The answers of a
        /// stateful model are not compared, since they depend on the order of the rows.
        /// </summary>
        /// <exception cref="InvalidOperationException">The model keeps no summary of its training data.</exception>
        public DriftReport MeasureDrift(IDataHandle rows, DriftOptions? options = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(rows);
            var contract = model.Contract;
            if (contract?.Reference is not { Count: > 0 } reference)
                throw new InvalidOperationException(
                    "The model keeps no summary of its training data, so there is nothing to compare with.");

            var counter = new DriftCounter(reference);
            counter.Add(rows, output: false, ct);
            var predict = contract.Find(ModelContract.Predict)!;
            if (!predict.Stateful && predict.Inputs.Columns.All(c => rows.Schema.FindByName(c.Name) is not null))
                counter.Add(model.Invoke(ModelContract.Predict, rows), output: true, ct);
            return counter.Report(options);
        }
    }
}
