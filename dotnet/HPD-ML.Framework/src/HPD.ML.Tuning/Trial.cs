namespace HPD.ML.Tuning;

using System.Numerics;

/// <summary>
/// One try. The function that makes the learner asks it for each value that may change. Asking for the same name again
/// in one try gives the same value.
/// </summary>
public sealed class Trial
{
    private readonly Func<Question, double> _choose;
    private readonly List<Answer> _answers = [];
    private readonly Lock _lock = new();
    private ArgumentException? _misuse;

    /// <param name="choose">For a question, a place from 0 to 1, or the number of a choice.</param>
    internal Trial(Func<Question, double> choose) => _choose = choose;

    /// <summary>A number from <paramref name="min"/> to <paramref name="max"/>.</summary>
    /// <param name="name">What it is called in the result. Each setting needs a name of its own.</param>
    /// <param name="min">The lowest value.</param>
    /// <param name="max">The highest value.</param>
    /// <param name="log">Whether 0.01 to 0.1 is as far as 0.1 to 1. Good for learning rates and penalties.</param>
    /// <param name="start">The value for the first try, such as one that you use today. Without it, that is random too.</param>
    public double Number(string name, double min, double max, bool log = false, double? start = null)
        => AskNumber(name, new Range(min, max, log, IsWhole: false), start, place => At(place, min, max, log));

    /// <inheritdoc cref="Number(string, double, double, bool, double?)"/>
    public float Number(string name, float min, float max, bool log = false, float? start = null)
        => AskNumber(name, new Range(min, max, log, IsWhole: false), start, place => Math.Clamp((float)At(place, min, max, log), min, max));

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
    /// <inheritdoc cref="Number(string, double, double, bool, double?)"/>
    public int Whole(string name, int min, int max, bool log = false, int? start = null)
        // Half a step more at both ends, or else the ends would come up half as often.
        => AskNumber(name, new Range(min, max, log, IsWhole: true), start,
            place => (int)Math.Clamp(Math.Round(At(place, min - 0.5, max + 0.5, log)), min, max));

    /// <summary>One of some values, such as names, true and false, or whole option records. The first try takes the first.</summary>
    /// <param name="name">What it is called in the result. Each setting needs a name of its own.</param>
    /// <param name="choices">The values. They have no order: use <see cref="Whole"/> for 1, 2, 3.</param>
    public T OneOf<T>(string name, params T[] choices)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (choices is not { Length: > 0 })
            throw Misuse($"'{name}' has no values to choose from.");
        return Ask(name, new Choices(choices.Length), (0, choices[0]), place => choices[(int)place]);
    }

    internal IReadOnlyList<Answer> Answers { get { lock (_lock) return [.. _answers]; } }

    internal TrialSettings Settings() => new(Answers.Select(a => KeyValuePair.Create(a.Question.Name, a.Value)));

    /// <summary>A question that cannot work is a mistake in the program and not a try that failed.</summary>
    internal void ThrowIfMisused()
    {
        if (_misuse is not null)
            throw _misuse;
    }

    private T AskNumber<T>(string name, Range range, T? start, Func<double, T> valueAt) where T : struct, INumber<T>
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        double? first = start is { } given ? double.CreateChecked(given) : null;
        CheckRange(name, range, first);
        double half = range.IsWhole ? 0.5 : 0;
        return Ask(name, range,
            first is { } value ? (PlaceOf(value, range.Min - half, range.Max + half, range.Log), start!.Value) : null, valueAt);
    }

    private T Ask<T>(string name, Kind kind, (double Place, T Value)? start, Func<double, T> valueAt)
    {
        lock (_lock)
        {
            if (_answers.Find(a => a.Question.Name == name) is { } earlier)
                return earlier.Question.Kind == kind && (earlier.Value is T || (earlier.Value is null && default(T) is null))
                    ? (T)earlier.Value!
                    : throw Misuse($"'{name}' is asked for twice in one try, and not in the same way. Give each setting a name of its own.");

            var question = new Question(name, kind, start?.Place);
            double place = _choose(question);
            // The start itself, because there and back again would change its last digits.
            var chosen = start is { } first && first.Place == place ? first.Value : valueAt(place);
            _answers.Add(new(question, place, chosen));
            return chosen;
        }
    }

    private void CheckRange(string name, Range range, double? start)
    {
        var (min, max) = (range.Min, range.Max);
        if (!double.IsFinite(max - min))
            throw Misuse($"'{name}' goes from {min} to {max}, but both must be finite numbers.");
        if (min > max)
            throw Misuse($"'{name}' goes from {min} to {max}, but the lowest value comes first.");
        if (range.Log && min <= 0)
            throw Misuse($"'{name}' starts at {min}, but with log: true it must start above 0.");
        if (start is { } value && !(value >= min && value <= max))
            throw Misuse($"'{name}' has the start {value}, but it goes from {min} to {max}.");
    }

    private ArgumentException Misuse(FormattableString message)
        => _misuse ??= new ArgumentException(FormattableString.Invariant(message));

    private static double At(double place, double min, double max, bool log)
        => Math.Clamp(log ? Math.Exp(Math.Log(min) + place * (Math.Log(max) - Math.Log(min))) : min + place * (max - min), min, max);

    private static double PlaceOf(double value, double min, double max, bool log)
        => min == max ? 0.5
            : log ? (Math.Log(value) - Math.Log(min)) / (Math.Log(max) - Math.Log(min))
            : (value - min) / (max - min);
}

/// <summary>What may be answered.</summary>
internal abstract record Kind;

internal sealed record Range(double Min, double Max, bool Log, bool IsWhole) : Kind;

internal sealed record Choices(int Count) : Kind;

/// <param name="Start">The place of the value for the first try, if there is one.</param>
internal sealed record Question(string Name, Kind Kind, double? Start)
{
    /// <summary>How many choices, or 0 for a number.</summary>
    public int ChoiceCount => Kind is Choices choices ? choices.Count : 0;

    /// <summary>
    /// What tries are compared by. A number is known by its place in its range, so a range may differ from try to try.
    /// Choices are only the same if there are as many.
    /// </summary>
    public (string, int) Key => (Name, ChoiceCount);
}

/// <param name="Place">From 0 to 1 for a number, and which one for a choice.</param>
internal sealed record Answer(Question Question, double Place, object? Value);
