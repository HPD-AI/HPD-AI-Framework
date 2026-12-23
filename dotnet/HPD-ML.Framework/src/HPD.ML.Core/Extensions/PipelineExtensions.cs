namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Pipelines, and short forms for fitting, applying and predicting.</summary>
public static class PipelineExtensions
{
    extension(ILearner)
    {
        /// <summary>
        /// Joins learners and transforms, in order, into one learner. A pipeline can itself be a step.
        /// </summary>
        /// <remarks>
        /// <para>Each learner is fitted on the output of the steps before it; transforms are only applied.
        /// Validation data goes through the fitted steps and reaches every learner as ValidationData. No other
        /// step is fitted on it. The execution environment and cancellation reach every learner.</para>
        /// <para>Before anything is trained, the steps' input columns are checked. An
        /// <see cref="InvalidOperationException"/> names the step, its position from 1 ("2.1" is the first step
        /// inside step 2) and the column. Steps of your own are checked by their GetOutputSchema, and by
        /// <see cref="IRequiresColumns"/> if they implement it.</para>
        /// <para>The output of the steps before a learner is held in memory once that learner reads it.</para>
        /// <para>The fitted model has a <see cref="ComposedTransform"/> and <see cref="PipelineParameters"/>.
        /// InitialModel is not supported and throws.</para>
        /// <para>Progress carries the events of every learner. It completes once per fit, or reports the error
        /// that ended it. An observer stays subscribed for later fits until it is disposed. A Checkpoint is the
        /// model of the learner that reported it, not of the pipeline.</para>
        /// </remarks>
        public static ILearner Pipeline(params PipelineSteps steps) => new PipelineLearner(steps);
    }

    extension(ILearner learner)
    {
        /// <summary>Fits on training data alone.</summary>
        public IModel Fit(IDataHandle data) => learner.Fit(new LearnerInput(data));

        /// <summary>Fits on training data alone.</summary>
        public Task<IModel> FitAsync(IDataHandle data, CancellationToken ct = default)
            => learner.FitAsync(new LearnerInput(data), ct);
    }

    extension(IModel model)
    {
        /// <summary>Applies the model's transform.</summary>
        public IDataHandle Apply(IDataHandle data) => model.Transform.Apply(data);

        /// <summary>
        /// Predicts one row. Each column has the CLR type of its value; the label is not needed.
        /// The returned row is a copy that holds all output columns.
        /// </summary>
        /// <exception cref="NotSupportedException">The model is stateful: its output depends on earlier rows.</exception>
        /// <exception cref="InvalidOperationException">The model does not give exactly one row for this row.</exception>
        public IRow PredictOne(params (string Name, object Value)[] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (values.Length == 0)
                throw new ArgumentException("At least one column value is needed.", nameof(values));
            if (model.Transform.Properties.IsStateful)
                throw new NotSupportedException(
                    "This model is stateful: its output depends on the rows before it, so one row cannot be " +
                    "predicted alone. Apply the model to the whole series instead.");

            var columns = new (string, Array)[values.Length];
            var names = new HashSet<string>();
            for (int i = 0; i < values.Length; i++)
            {
                var (name, value) = values[i];
                if (value is null)
                    throw new ArgumentException(
                        $"The value of column '{name}' is null, so its type is unknown. " +
                        "For a missing value, pass float.NaN or an empty string.", nameof(values));
                if (!names.Add(name))
                    throw new ArgumentException($"Column '{name}' is given twice.", nameof(values));

                var column = Array.CreateInstance(value.GetType(), 1);
                column.SetValue(value, 0);
                columns[i] = (name, column);
            }

            var output = model.Transform.Apply(InMemoryDataHandle.FromColumns(columns));
            var outputNames = output.Schema.Columns.Select(c => c.Name).Distinct().ToArray();
            using var cursor = output.GetCursor(outputNames);
            if (!cursor.MoveNext())
                throw new InvalidOperationException(
                    "The model gave no output for this row: one of its transforms, such as one that drops rows " +
                    "with missing values, removed it.");

            // A row may only be valid until the cursor moves on, and may share arrays with the caller.
            var row = cursor.Current;
            var result = new Dictionary<string, object>(outputNames.Length);
            foreach (var name in outputNames)
            {
                var value = row.GetValue<object>(name);
                result[name] = value is Array array ? array.Clone() : value;
            }

            if (cursor.MoveNext())
                throw new InvalidOperationException("The model gave more than one output row for this row.");
            return new DictionaryRow(output.Schema, result);
        }
    }
}
