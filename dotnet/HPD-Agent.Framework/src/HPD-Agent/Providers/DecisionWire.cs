#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// A decision backend's request limits, checked before a request is sent so an over-limit request fails without a
/// round trip.
/// </summary>
/// <param name="MaxQuestions">The most questions one request may ask.</param>
/// <param name="MaxChoiceCandidates">The most candidates one choice question may have.</param>
/// <param name="MaxScoreLevels">The most levels one score question may have.</param>
/// <param name="MaxCandidateIdLength">The longest a choice candidate's id may be, in characters.</param>
public sealed record DecisionRequestLimits(
    int? MaxQuestions = null,
    int? MaxChoiceCandidates = null,
    int? MaxScoreLevels = null,
    int? MaxCandidateIdLength = null)
{
    /// <summary>No limits: the backend refuses a request over its own.</summary>
    public static DecisionRequestLimits None { get; } = new();

    internal void Check(DecisionRequest request)
    {
        if (MaxQuestions is { } questions && request.Questions.Count > questions)
            throw new ArgumentException(
                $"The decision request asks {request.Questions.Count} questions; this backend takes at most {questions}.",
                nameof(request));
        foreach (var question in request.Questions)
        {
            if (question is ChoiceDecisionQuestion choice)
            {
                if (MaxChoiceCandidates is { } candidates && choice.Candidates.Count > candidates)
                    throw new ArgumentException(
                        $"Decision question '{choice.Id}' has {choice.Candidates.Count} candidates; this backend takes at most {candidates}.",
                        nameof(request));
                if (MaxCandidateIdLength is { } length &&
                    choice.Candidates.FirstOrDefault(candidate => candidate.Id.Length > length) is { } tooLong)
                    throw new ArgumentException(
                        $"Decision question '{choice.Id}' has a candidate id of {tooLong.Id.Length} characters; this backend takes at most {length}.",
                        nameof(request));
            }

            if (question is ScoreDecisionQuestion score && MaxScoreLevels is { } levels && score.Levels.Count > levels)
                throw new ArgumentException(
                    $"Decision question '{score.Id}' has {score.Levels.Count} levels; this backend takes at most {levels}.",
                    nameof(request));
        }
    }
}

/// <summary>
/// Reads the decisions protocol's answers, shared by the System One and Gemini API dialects: <c>noul</c>,
/// <c>choice</c>, <c>score</c> and <c>refusal</c> answers, each checked against the question it answers.
/// </summary>
/// <param name="providerName">The provider an invalid response is reported against.</param>
/// <param name="roundedProbabilities">
/// Whether the backend may round probabilities for display, so a distribution may miss one by the rounding its digits
/// allow; otherwise it must sum to one within float error.
/// </param>
internal sealed class DecisionWireReader(string providerName, bool roundedProbabilities)
{
    /// <summary>The error float arithmetic carries, including a float32 softmax's: never narrower than this.</summary>
    private const double FloatTolerance = 1e-6;

    /// <summary>
    /// The text of protocol content: text items joined by blank lines. Anything else is refused, naming where it was.
    /// </summary>
    internal static string Text(IEnumerable<AIContent> contents, string where, string protocol)
    {
        var builder = new StringBuilder();
        foreach (var content in contents)
        {
            if (content is not TextContent text)
                throw new NotSupportedException(
                    $"Content of type '{content.GetType().Name}' is not supported in {where}: {protocol} takes text only there.");
            if (string.IsNullOrEmpty(text.Text))
                continue;
            if (builder.Length > 0)
                builder.Append("\n\n");
            builder.Append(text.Text);
        }

        return builder.ToString();
    }

    /// <summary>A question's instructions as text, refused when empty: both dialects require them.</summary>
    internal static string RequiredInstructions(DecisionQuestion question, string protocol)
    {
        var instructions = Text(question.Instructions, "decision instructions", protocol);
        return instructions.Length > 0
            ? instructions
            : throw new ArgumentException(
                $"Decision question '{question.Id}' has no instructions; {protocol} requires them on every question.",
                nameof(question));
    }

    /// <summary>
    /// The answer to <paramref name="question"/>: an <see cref="UnansweredDecisionAnswer"/> when the response leaves
    /// it out or refuses it, else the answer of its kind, with the element as its raw representation.
    /// </summary>
    internal DecisionAnswer Read(DecisionQuestion question, JsonElement? element)
    {
        if (element is not { } answer || answer.ValueKind == JsonValueKind.Null)
            return new UnansweredDecisionAnswer(question.Id, question.Kind);

        DecisionAnswer read;
        try
        {
            read = ReadAnswer(question, answer);
        }
        catch (ArgumentException ex)
        {
            throw Invalid($"the answer to '{question.Id}' is invalid: {ex.Message}", ex);
        }

        read.RawRepresentation = answer;
        return read;
    }

    internal InvalidOperationException Invalid(string reason, Exception? inner = null) =>
        new($"The {providerName} decisions API returned an invalid response: {reason}.", inner);

    /// <summary>A token count from a usage object, refused when negative.</summary>
    internal long? Tokens(JsonElement usage, string name)
    {
        if (!usage.TryGetProperty(name, out var element) || !element.TryGetInt64(out var tokens))
            return null;
        return tokens >= 0 ? tokens : throw Invalid($"the usage's {name} is negative");
    }

    private DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object)
            throw Invalid($"the answer to '{question.Id}' is not an object");
        var type = answer.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        switch (question, type)
        {
            case (BinaryDecisionQuestion, "noul"):
                return new BinaryDecisionAnswer(question.Id, Number(answer, "noul", question.Id))
                {
                    AdditionalProperties = Confidence(answer)
                };

            case (ChoiceDecisionQuestion choice, "choice"):
            {
                var selected = answer.TryGetProperty("choice", out var picked) && picked.ValueKind == JsonValueKind.String
                    ? picked.GetString()!
                    : throw Invalid($"the answer to '{question.Id}' has no choice");
                if (!choice.Candidates.Any(candidate => string.Equals(candidate.Id, selected, StringComparison.Ordinal)))
                    throw Invalid($"the answer to '{question.Id}' chose '{selected}', which is not a candidate");
                var probabilities = Distribution(
                    answer, question.Id, choice.Candidates.Select(static candidate => (candidate.Id, candidate.Id)));

                return new ChoiceDecisionAnswer(question.Id, selected, probabilities)
                {
                    AdditionalProperties = Confidence(answer)
                };
            }

            case (ScoreDecisionQuestion score, "score"):
            {
                var probabilities = Distribution(
                    answer, question.Id,
                    score.Levels.Select(static (level, index) => (index.ToString(CultureInfo.InvariantCulture), level.Id)));

                double? position = null;
                if (answer.TryGetProperty("score", out var scoreElement) && scoreElement.ValueKind == JsonValueKind.Number)
                {
                    var raw = scoreElement.GetDouble();
                    if (!double.IsFinite(raw))
                        throw Invalid($"the answer to '{question.Id}' has a non-finite score");
                    position = Math.Clamp(raw, 0d, score.Levels.Count - 1);
                }

                var properties = Confidence(answer);
                if (answer.TryGetProperty("legend", out var legend) && legend.ValueKind == JsonValueKind.Object)
                {
                    var byLevel = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    for (var index = 0; index < score.Levels.Count; index++)
                        if (legend.TryGetProperty(index.ToString(CultureInfo.InvariantCulture), out var entry))
                            byLevel[score.Levels[index].Id] = entry.Clone();
                    if (byLevel.Count > 0)
                        (properties ??= new AdditionalPropertiesDictionary())[SystemOneDecisionClient.LegendKey] = byLevel;
                }

                return new ScoreDecisionAnswer(question.Id, position, probabilities) { AdditionalProperties = properties };
            }

            case (_, "refusal"):
                return new UnansweredDecisionAnswer(question.Id, question.Kind) { Reason = DecisionUnansweredReason.Refusal };

            default:
                throw Invalid($"the answer to '{question.Id}' is of type '{type}', which does not match its {question.Kind} question");
        }
    }

    private double Number(JsonElement answer, string name, string questionId) =>
        answer.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? Probability(value.GetDouble())
            : throw Invalid($"the answer to '{questionId}' has no {name}");

    private static double Probability(double value) =>
        double.IsFinite(value) && value is >= 0d and <= 1d
            ? value
            : throw new ArgumentException($"{value.ToString(CultureInfo.InvariantCulture)} is not a probability.");

    private static AdditionalPropertiesDictionary? Confidence(JsonElement answer) =>
        answer.TryGetProperty(SystemOneDecisionClient.ConfidenceKey, out var confidence) &&
        confidence.ValueKind == JsonValueKind.Number
            ? new AdditionalPropertiesDictionary { [SystemOneDecisionClient.ConfidenceKey] = Probability(confidence.GetDouble()) }
            : null;

    /// <summary>
    /// A choice or score answer's distribution, which must give every option a probability and sum to one.
    /// </summary>
    /// <remarks>
    /// A backend that rounds probabilities for display, often to two decimals, may miss one by up to half a unit of
    /// each value's last decimal place: 0.6 and 0.39 sum close enough, 0.8 and 0.1 do not. A backend that sends them
    /// unrounded must sum to one within float error.
    /// </remarks>
    private List<DecisionProbability> Distribution(
        JsonElement answer, string questionId, IEnumerable<(string Key, string Id)> options)
    {
        if (!answer.TryGetProperty("probabilities", out var distribution) || distribution.ValueKind != JsonValueKind.Object)
            throw Invalid($"the answer to '{questionId}' has no probabilities");

        var probabilities = new List<DecisionProbability>();
        double sum = 0d, tolerance = 0d;
        foreach (var (key, id) in options)
        {
            if (!distribution.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number)
                throw Invalid($"the answer to '{questionId}' gives no probability for '{id}'");
            var probability = Probability(value.GetDouble());
            probabilities.Add(new DecisionProbability(id, probability));
            sum += probability;
            if (roundedProbabilities)
                tolerance += HalfUnit(value.GetRawText());
        }

        if (Math.Abs(sum - 1d) > tolerance + FloatTolerance)
            throw Invalid(
                $"the probabilities of '{questionId}' sum to {sum.ToString(CultureInfo.InvariantCulture)}, not one");
        return probabilities;
    }

    /// <summary>How far a number written with these digits may be from the value it was rounded from.</summary>
    private static double HalfUnit(string number)
    {
        if (number.IndexOfAny(['e', 'E']) >= 0)
            return FloatTolerance;
        var point = number.IndexOf('.');
        var decimals = point < 0 ? 0 : number.Length - point - 1;
        // A value with many digits is an unrounded float: allow only float error. Fewer than two decimals is still
        // treated as two, since a backend rounding to two decimals writes 0.5 as 0.5.
        return decimals > 6 ? FloatTolerance : 0.5 * Math.Pow(10, -Math.Max(decimals, 2));
    }
}
