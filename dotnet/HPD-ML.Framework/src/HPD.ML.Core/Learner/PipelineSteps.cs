namespace HPD.ML.Core;

using System.Collections;
using HPD.ML.Abstractions;

/// <summary>
/// The argument list of <c>ILearner.Pipeline(...)</c>. It accepts learners and transforms in any order,
/// and nothing else.
/// </summary>
public sealed class PipelineSteps : IEnumerable<object>
{
    private readonly List<object> _steps = [];

    public void Add(ILearner step) => AddStep(step);

    public void Add(ITransform step) => AddStep(step);

    public IEnumerator<object> GetEnumerator() => _steps.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void AddStep(object? step)
        => _steps.Add(step ?? throw new ArgumentNullException(nameof(step), $"Pipeline step {_steps.Count + 1} is null."));
}
