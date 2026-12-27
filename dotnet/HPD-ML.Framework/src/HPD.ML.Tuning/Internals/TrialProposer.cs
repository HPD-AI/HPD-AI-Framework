namespace HPD.ML.Tuning;

using HPD.ML.Core;

/// <summary>
/// Chooses the settings of the next try: a tree-structured Parzen estimator (Bergstra et al., 2011) that proposes all
/// settings together, as Optuna does.
/// </summary>
/// <remarks>
/// The tries so far are split into the best tenth and the others. A proposal starts from a whole try of the best tenth
/// and moves each of its settings a little. Of 24 such proposals, the one wins that is likely among the good tries and
/// unlikely among the others. Because a try is taken as a whole, settings that belong together stay together, and so do
/// a learner and the settings that only it has.
/// </remarks>
internal sealed class TrialProposer(int? seed)
{
    private const int RandomTrials = 10;
    private const int Proposals = 24;
    private const double GoodShare = 0.1;
    private const int MostGood = 25;

    private readonly Random _random = SeededRandom.Create(seed is { } s ? unchecked(s * 31 + 17) : null); // not the numbers that made the folds
    private readonly List<(IReadOnlyList<Answer> Answers, double Loss)> _done = [];

    /// <summary>A try with new settings. It chooses each when it is asked for.</summary>
    public Trial Propose(bool random)
    {
        bool isFirst = _done.Count == 0 && !random;
        Dictionary<(string, int), double>? plan = null;
        if (!random && _done.Count >= RandomTrials)
            plan = Plan();
        return new Trial(question =>
        {
            if (isFirst && question.Start is { } start)
                return start;
            // A setting that the plan does not have was never asked for next to the others.
            return plan is not null && plan.TryGetValue(question.Key, out double place) ? place : Anywhere(question.ChoiceCount);
        });
    }

    /// <param name="loss">Lower is better. Infinite for a try that failed.</param>
    public void Learn(Trial trial, double loss) => _done.Add((trial.Answers, loss));

    public bool WasTried(Trial trial)
    {
        var answers = trial.Answers;
        return _done.Exists(d => d.Answers.Count == answers.Count && d.Answers.Zip(answers).All(pair =>
            pair.First.Question.Key == pair.Second.Question.Key &&
            (pair.First.Question.ChoiceCount > 0 ? pair.First.Place == pair.Second.Place : Equals(pair.First.Value, pair.Second.Value))));
    }

    private double Anywhere(int choices) => choices > 0 ? _random.Next(choices) : _random.NextDouble();

    private Dictionary<(string, int), double>? Plan()
    {
        var ordered = _done.OrderBy(d => d.Loss).Select(d => d.Answers).ToList();
        int good = Math.Min(Math.Min((int)Math.Ceiling(GoodShare * ordered.Count), MostGood), _done.Count(d => double.IsFinite(d.Loss)));
        if (good == 0)
            return null;
        var likely = new Density(ordered[..good]);
        var unlikely = new Density(ordered[good..]);

        Dictionary<(string, int), double>? best = null;
        double bestScore = double.NegativeInfinity;
        for (int i = 0; i < Proposals; i++)
        {
            int start = _random.Next(good + 1);
            // One in a few starts from no good try at all, so that the search never closes in on one place for good.
            var proposal = start < good
                ? likely.Near(start, _random)
                : ordered[_random.Next(ordered.Count)].ToDictionary(a => a.Question.Key, a => Anywhere(a.Question.ChoiceCount));
            double score = likely.Log(proposal) - unlikely.Log(proposal);
            if (best is null || score > bestScore)
                (best, bestScore) = (proposal, score);
        }
        return best;
    }

    /// <summary>How likely settings are, if each of some tries makes those near it likely, and one more try makes all equally likely.</summary>
    private sealed class Density
    {
        private readonly List<Dictionary<(string Name, int Choices), (double Place, double Width)>> _tries;

        public Density(IReadOnlyList<IReadOnlyList<Answer>> tries)
        {
            _tries = [.. tries.Select(t => t.ToDictionary(a => a.Question.Key, a => (a.Place, 1.0)))];
            foreach (var key in _tries.SelectMany(t => t.Keys).Where(k => k.Choices == 0).Distinct().ToList())
            {
                // Each reaches as far as its farther neighbour: far where there are few tries, near where there are many.
                var having = _tries.Where(t => t.ContainsKey(key)).OrderBy(t => t[key].Place).ToList();
                double least = 1 / Math.Min(100.0, having.Count + 2);
                for (int i = 0; i < having.Count; i++)
                {
                    double place = having[i][key].Place;
                    double before = i > 0 ? place - having[i - 1][key].Place : having.Count == 1 ? place : 0;
                    double after = i < having.Count - 1 ? having[i + 1][key].Place - place : having.Count == 1 ? 1 - place : 0;
                    having[i][key] = (place, Math.Clamp(Math.Max(before, after), least, 1));
                }
            }
        }

        public Dictionary<(string, int), double> Near(int which, Random random)
        {
            var result = new Dictionary<(string, int), double>();
            foreach (var (key, (place, width)) in _tries[which])
                result[key] = key.Choices == 0 ? Normal.Draw(place, width, random)
                    : random.NextDouble() < Stays(key.Choices) ? place : random.Next(key.Choices);
            return result;
        }

        public double Log(Dictionary<(string Name, int Choices), double> settings)
        {
            double sum = 1;
            foreach (var key in settings.Keys)
                sum /= Math.Max(1, key.Choices);
            foreach (var one in _tries)
            {
                double product = 1;
                foreach (var (key, place) in settings)
                {
                    if (!one.TryGetValue(key, out var near))
                        product /= Math.Max(1, key.Choices);
                    else if (key.Choices > 0)
                        product *= (place == near.Place ? Stays(key.Choices) : 0) + (1 - Stays(key.Choices)) / key.Choices;
                    else
                        product *= Normal.Density(place, near.Place, near.Width);
                }
                sum += product;
            }
            return Math.Log(sum / (_tries.Count + 1));
        }

        /// <summary>How often a choice is kept. Otherwise it is any of them.</summary>
        private double Stays(int choices) => 1 / (1 + choices / (_tries.Count + 1.0));
    }

    /// <summary>The normal distribution, cut off below 0 and above 1.</summary>
    private static class Normal
    {
        public static double Draw(double mean, double width, Random random)
        {
            while (true) // at least a third of the draws lie inside, because the mean does and the width is at most 1
            {
                double radius = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
                double value = mean + width * radius * Math.Cos(2 * Math.PI * random.NextDouble());
                if (value is >= 0 and <= 1)
                    return value;
            }
        }

        public static double Density(double value, double mean, double width)
        {
            double distance = (value - mean) / width;
            double inside = Below((1 - mean) / width) - Below(-mean / width);
            return Math.Exp(-0.5 * distance * distance) / (width * Math.Sqrt(2 * Math.PI) * inside);
        }

        /// <summary>The share of the standard normal distribution below a value (Abramowitz and Stegun 7.1.26, exact to 1e-7).</summary>
        private static double Below(double value)
        {
            double x = Math.Abs(value) / Math.Sqrt(2), t = 1 / (1 + 0.3275911 * x);
            double tail = ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
            return value < 0 ? tail / 2 : 1 - tail / 2;
        }
    }
}
