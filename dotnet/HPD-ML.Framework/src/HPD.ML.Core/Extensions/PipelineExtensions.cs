namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Pipelines, written <c>step | step | step</c>, and short forms for fitting, applying and predicting.</summary>
/// <remarks>
/// <para><c>|</c> means "then". It joins learners and transforms, in any order, into one learner, or into one
/// transform when nothing in it learns. The steps are always one flat list, however they were joined, and the
/// operands stay as they are, so one beginning can have several endings. Put the pipeline in parentheses to
/// call a method on it.</para>
/// <example><code>
/// var model = (ILearner.MinMaxNormalize("Age")
///     | ITransform.Concatenate("Features", "Age", "Income")
///     | ILearner.LogisticRegression("Left"))
///     .Fit(train, validation: check);
/// </code></example>
/// <para>Steps collected in code are joined with <c>steps.Aggregate((a, b) => a | b)</c>. In a list of
/// learners, a transform goes along with its neighbor: <c>transform | learner</c> is a learner.</para>
/// <para>Each learner is fitted on the output of the steps before it; transforms are only applied.
/// Validation data goes through the fitted steps and reaches every learner as ValidationData. No other
/// step is fitted on it. The execution environment and cancellation reach every learner.</para>
/// <para>Before anything is trained, the steps' input columns are checked. An
/// <see cref="InvalidOperationException"/> names the step, its position from 1 and the column. Steps of your
/// own are checked by their GetOutputSchema, and by <see cref="IRequiresColumns"/> if they implement it.</para>
/// <para>The output of the steps before a learner is held in memory once that learner reads it.</para>
/// <para>The fitted model has a <see cref="ComposedTransform"/> with one transform per step, and
/// <see cref="PipelineParameters"/>. Fitting <c>from:</c> such a model, also a loaded one, trains only the last
/// learner further. Every learner before it is not fitted again: the transform it gave in the model is reused,
/// because what the last learner learned only means something on the same scaling. Transform steps are taken
/// from the pipeline. A last learner that cannot continue says so.</para>
/// <para>The model must come from the same steps. An error tells when the number of steps or of learners, the
/// type of a transform step, or the columns that a step reads differ, as far as the steps declare them with
/// <see cref="IRequiresColumns"/>. Nothing else is checked. An earlier learner of another kind on the same
/// columns, or with other settings, is not noticed and has no effect, because its fitted transform is reused; changed settings of a
/// transform step are not noticed either, and do take effect.</para>
/// <para>Progress carries the events of every learner. It completes once per fit, or reports the error that
/// ended it. An observer stays subscribed for later fits until it is disposed. A Checkpoint is the model of the
/// learner that reported it, not of the pipeline.</para>
/// <para>Subscribe to the pipeline that is fitted. One that was joined into a longer pipeline gave it its
/// steps, and reports nothing when the longer one is fitted. Fits that run at the same time, of one pipeline or
/// of pipelines that share a learner, mix their events.</para>
/// </remarks>
public static class PipelineExtensions
{
    extension(ILearner)
    {
        /// <summary>Fits <paramref name="first"/>, then <paramref name="next"/> on its output. See <see cref="PipelineExtensions"/>.</summary>
        public static ILearner operator |(ILearner first, ILearner next) => PipelineLearner.Join(first, next);

        /// <summary>Fits <paramref name="first"/>, then applies <paramref name="next"/>. See <see cref="PipelineExtensions"/>.</summary>
        public static ILearner operator |(ILearner first, ITransform next) => PipelineLearner.Join(first, next);
    }

    extension(ITransform)
    {
        /// <summary>Applies <paramref name="first"/>, then fits <paramref name="next"/>. See <see cref="PipelineExtensions"/>.</summary>
        public static ILearner operator |(ITransform first, ILearner next) => PipelineLearner.Join(first, next);

        /// <summary>Applies <paramref name="first"/>, then <paramref name="next"/>. See <see cref="PipelineExtensions"/>.</summary>
        public static ITransform operator |(ITransform first, ITransform next)
            => new ComposedTransform([.. PipelineLearner.StepsOf(first, next).Cast<ITransform>()]);
    }

    extension(ILearner learner)
    {
        /// <summary>Fits on training data.</summary>
        /// <param name="data">The training data.</param>
        /// <param name="validation">Rows that are not trained on. A learner may use them to decide when to stop or to calibrate.</param>
        /// <param name="from">
        /// A model of the same learner to train further, on new data. A learner that cannot do this throws a
        /// <see cref="NotSupportedException"/>. <see cref="PipelineExtensions"/> says what a pipeline does.
        /// </param>
        /// <param name="ct">Stops the training with an <see cref="OperationCanceledException"/>.</param>
        /// <param name="keepReference">
        /// False to keep no summary of the training data in the model (<see cref="ReferenceExtensions"/>).
        /// </param>
        public IModel Fit(
            IDataHandle data, IDataHandle? validation = null, IModel? from = null, CancellationToken ct = default,
            bool keepReference = true)
        {
            var model = learner.Fit(new LearnerInput(data, validation, from), ct);
            return keepReference ? model.WithReference(data, ct) : model;
        }

        /// <summary>Fits in the background, on the thread pool.</summary>
        /// <inheritdoc cref="extension(ILearner).Fit(IDataHandle, IDataHandle?, IModel?, CancellationToken)" path="/param"/>
        public Task<IModel> FitAsync(
            IDataHandle data, IDataHandle? validation = null, IModel? from = null, CancellationToken ct = default,
            bool keepReference = true)
            => Task.Run(() => learner.Fit(data, validation, from, ct, keepReference), ct);

        /// <summary>Fits in the background, on the thread pool.</summary>
        public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
            => Task.Run(() => learner.Fit(input, ct), ct);
    }

    extension(IModel model)
    {
        /// <summary>Applies the model's transform.</summary>
        public IDataHandle Apply(IDataHandle data) => model.Transform.Apply(data);

        /// <summary>
        /// Predicts one row. Each value is a .NET value of its column, or null for a missing one; the label is not needed.
        /// The answer is a batch of one row with all output columns, which the caller disposes. A photo in it is read
        /// again if you ask for it.
        /// </summary>
        /// <exception cref="NotSupportedException">The model is stateful: its output depends on earlier rows.</exception>
        /// <exception cref="InvalidOperationException">The model does not give exactly one row for this row.</exception>
        public ColumnBatch PredictOne(params (string Name, object? Value)[] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (values.Length == 0)
                throw new ArgumentException("At least one column value is needed.", nameof(values));
            if (model.Transform.Properties.IsStateful)
                throw new NotSupportedException(
                    "This model is stateful: its output depends on the rows before it, so one row cannot be " +
                    "predicted alone. Apply the model to the whole series instead.");

            var trained = model.Contract?.Find(ModelContract.Predict)?.Inputs;
            var columns = new (string Name, ColumnData Values)[values.Length];
            var names = new HashSet<string>();
            try
            {
                for (int i = 0; i < values.Length; i++)
                {
                    var (name, value) = values[i];
                    if (!names.Add(name))
                        throw new ArgumentException($"Column '{name}' is given twice.", nameof(values));

                    // A missing value has no type of its own: it is that of the column the model was trained on.
                    var type = value is null
                        ? trained?.Find(name)?.Type ?? throw new ArgumentException(
                            $"The value of column '{name}' is null, and the model does not say what that column holds. " +
                            "Give the row as a table instead.", nameof(values))
                        : null;
                    var one = value is LargeValue ? new LargeValue[1] : new object?[1];
                    one.SetValue(value, 0);
                    // A large value stays one, also where the model was trained on the values themselves.
                    var held = trained?.Find(name)?.Type ?? DataType.Bytes;
                    columns[i] = (name, value is LargeValue
                        ? ColumnData.FromArray(one, held.Kind == DataKind.Large ? held : DataType.Large(held))
                        : ColumnData.FromArray(one, type));
                }
            }
            catch
            {
                foreach (var column in columns)
                    column.Values?.Dispose();
                throw;
            }

            using var input = Table.From((ReadOnlySpan<(string, ColumnData)>)columns);
            ColumnBatch? result = null;
            try
            {
                foreach (var batch in model.Transform.Apply(input).Batches())
                {
                    if (batch.Rows > 0 && result is null && batch.Rows == 1)
                    {
                        result = batch;
                        continue;
                    }
                    int rows = batch.Rows;
                    batch.Dispose();
                    if (rows > 0)
                        throw new InvalidOperationException("The model gave more than one output row for this row.");
                }
            }
            catch
            {
                result?.Dispose();
                throw;
            }
            return result ?? throw new InvalidOperationException(
                "The model gave no output for this row: one of its transforms, such as one that drops rows " +
                "with missing values, removed it.");
        }
    }
}
