namespace HPD.ML.Tuning;

using System.Collections;
using System.Globalization;
using HPD.ML.Abstractions;

/// <summary>What a search found.</summary>
/// <param name="Model">The best try, trained on all rows.</param>
/// <param name="Learner">The learner of the best try. Use it to train once more, for example with newer rows.</param>
/// <param name="BestOnSearchFolds">
/// How the chosen try did. Its score is optimistic, because it is the best of many on the same folds. To say how good
/// the model is, report <see cref="HeldBackScore"/>.
/// </param>
/// <param name="Trials">Every try that ended, the best first. One that the time limit cut off is not here.</param>
public sealed record TuningResult(IModel Model, ILearner Learner, TrialResult BestOnSearchFolds, IReadOnlyList<TrialResult> Trials)
{
    /// <summary>
    /// The metric of the best try on the rows that <see cref="TuningOptions.HeldBack"/> kept from the search, trained on
    /// the other rows. Those rows had no part in the choice, so this is what to report. <see cref="Model"/> is trained
    /// on them too, and so is likely a little better. It is as unsure as a measurement on that few rows is. Null if
    /// there is none, and <see cref="NoHeldBackScoreReason"/> says why.
    /// </summary>
    public double? HeldBackScore { get; init; }

    /// <summary>Why <see cref="HeldBackScore"/> is null, or null if it is not.</summary>
    public string? NoHeldBackScoreReason { get; init; }
}

public enum TrialOutcome
{
    /// <summary>It was measured on all folds.</summary>
    Finished,
    /// <summary>It was worse than the best try on each of the first two folds, so the other folds were left out.</summary>
    StoppedEarly,
    /// <summary>It threw an error, or its metric was not a finite number.</summary>
    Failed
}

/// <summary>How one try did.</summary>
/// <param name="Number">1 for the first try, 2 for the next, and so on.</param>
/// <param name="Settings">What it asked for, and the values it got.</param>
/// <param name="Outcome">Whether it was finished.</param>
/// <param name="Score">The average of the metric over all folds. NaN if it was not finished.</param>
/// <param name="FoldScores">The metric for each fold that was measured. The folds are the same for every try.</param>
/// <param name="Duration">How long it took.</param>
/// <param name="Error">Why it failed, or null.</param>
public sealed record TrialResult(
    int Number,
    TrialSettings Settings,
    TrialOutcome Outcome,
    double Score,
    IReadOnlyList<double> FoldScores,
    TimeSpan Duration,
    Exception? Error)
{
    public override string ToString()
    {
        string result = Outcome switch
        {
            TrialOutcome.Finished => Score.ToString("G5", CultureInfo.InvariantCulture),
            TrialOutcome.StoppedEarly => "stopped early",
            _ => $"failed: {Error?.Message}"
        };
        return $"Try {Number}: {result} ({Settings})";
    }
}

/// <summary>The settings of one try, in the order in which it asked for them.</summary>
public sealed class TrialSettings : IReadOnlyDictionary<string, object?>
{
    private readonly KeyValuePair<string, object?>[] _settings;

    internal TrialSettings(IEnumerable<KeyValuePair<string, object?>> settings) => _settings = [.. settings];

    public object? this[string name] => TryGetValue(name, out var value) ? value : throw new KeyNotFoundException(
        $"This try did not ask for '{name}'. It asked for: {string.Join(", ", Keys)}.");

    public IEnumerable<string> Keys => _settings.Select(s => s.Key);
    public IEnumerable<object?> Values => _settings.Select(s => s.Value);
    public int Count => _settings.Length;
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, out object? value)
    {
        int place = Array.FindIndex(_settings, s => s.Key == key);
        value = place < 0 ? null : _settings[place].Value;
        return place >= 0;
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _settings.AsEnumerable().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Such as "LearningRate = 0.07, Leaves = 41".</summary>
    public override string ToString() => _settings.Length == 0 ? "no settings" : string.Join(", ", _settings.Select(s => s.Value switch
    {
        double or float => string.Create(CultureInfo.InvariantCulture, $"{s.Key} = {s.Value:G4}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{s.Key} = {s.Value ?? "null"}")
    }));
}
