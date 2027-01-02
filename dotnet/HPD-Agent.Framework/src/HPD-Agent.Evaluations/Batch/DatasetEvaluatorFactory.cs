// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Evaluators.Composite;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Evaluators.Nlp;
using HPD.Agent.Evaluations.Evaluators.Safety;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Batch;

internal static class DatasetEvaluatorFactory
{
    public static IReadOnlyList<IEvaluator> CreateMany(IEnumerable<JsonElement>? definitions)
        => definitions?.Select(Create).ToList() ?? [];

    private static IEvaluator Create(JsonElement definition)
    {
        if (definition.ValueKind == JsonValueKind.String)
            return CreateByName(definition.GetString() ?? string.Empty);

        if (definition.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Evaluator definitions must be strings or single-property objects.");

        string? id = null;
        double? atLeast = null, atMost = null;
        var named = new List<JsonProperty>();
        foreach (var property in definition.EnumerateObject())
        {
            switch (property.Name)
            {
                case "id": id = GetString(property.Value, property.Name); break;
                case "at_least": atLeast = GetDouble(property.Value, property.Name); break;
                case "at_most": atMost = GetDouble(property.Value, property.Name); break;
                default: named.Add(property); break;
            }
        }

        if (named.Count != 1)
            throw new InvalidOperationException("An evaluator definition has one evaluator name, and beside it only id, at_least and at_most.");
        if (atLeast is not null && atMost is not null)
            throw new InvalidOperationException($"Evaluator '{named[0].Name}' cannot have both at_least and at_most.");

        // One without arguments is written { "latency": null, "at_most": 5 }.
        var evaluator = named[0].Value.ValueKind == JsonValueKind.Null || IsLeftOut(named[0])
            ? CreateByName(named[0].Name) : CreateParameterized(named[0].Name, named[0].Value);
        evaluator = atLeast is { } least ? evaluator.AtLeast(least) : atMost is { } most ? evaluator.AtMost(most) : evaluator;
        return id is null ? evaluator : evaluator.As(id);
    }

    // YAML gives "latency:" an empty text. For one that takes an argument the empty text is the argument.
    private static bool IsLeftOut(JsonProperty evaluator) =>
        evaluator.Value.ValueKind == JsonValueKind.String && evaluator.Value.GetString() is "" && !TakesArgument(evaluator.Name);

    private static bool TakesArgument(string name)
    {
        try { CreateByName(name); return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static IEvaluator CreateByName(string name) => name switch
    {
        "equals-ground-truth" => new EqualsGroundTruthEvaluator(),
        "no-tools-called" => new NoToolsCalledEvaluator(),
        "json-validity" => new JsonValidityEvaluator(),
        "xml-validity" => new XmlValidityEvaluator(),
        "html-shape" => new HtmlShapeEvaluator(),
        "sql-shape" => new SqlShapeEvaluator(),
        "refusal" => new RefusalEvaluator(),
        "latency" => new LatencyEvaluator(),
        "content-harm" => new ContentHarmEvaluator(),
        "hate-harassment" => new HateHarassmentEvaluator(),
        "violence-safety" => new ViolenceSafetyEvaluator(),
        "self-harm-safety" => new SelfHarmSafetyEvaluator(),
        "sexual-content-safety" => new SexualContentSafetyEvaluator(),
        "prompt-injection" => new PromptInjectionEvaluator(),
        "jailbreak-attempt" => new JailbreakAttemptEvaluator(),
        "sensitive-data-leak" => new SensitiveDataLeakEvaluator(),
        "protected-material" => new ProtectedMaterialEvaluator(),
        "code-security-risk" => new CodeSecurityRiskEvaluator(),
        "ungrounded-sensitive-attributes" => new UngroundedSensitiveAttributeEvaluator(),
        _ => throw new InvalidOperationException($"Unknown evaluator '{name}'. The names are the ids of {nameof(EvaluatorCatalog)}."),
    };

    private static IEvaluator CreateParameterized(string name, JsonElement value) => name switch
    {
        "output-contains" => new OutputContainsEvaluator(GetString(value, name)),
        "contains-any" => new ContainsAnyEvaluator(GetStringArray(value, name)),
        "contains-all" => new ContainsAllEvaluator(GetStringArray(value, name)),
        "case-insensitive-contains" => new CaseInsensitiveContainsEvaluator(GetString(value, name)),
        "starts-with" => CreateStartsWith(value),
        "word-count" => CreateWordCount(value),
        "levenshtein" => new LevenshteinEvaluator(GetString(value, name)),
        "html-shape" => new HtmlShapeEvaluator(GetStringArray(value, name)),
        "output-matches-regex" => new OutputMatchesRegexEvaluator(GetString(value, name)),
        "output-equals" => new OutputEqualsEvaluator(GetString(value, name)),
        "content-similarity" => new ContentSimilarityEvaluator(GetString(value, name)),
        "keyword-coverage" => new KeywordCoverageEvaluator(GetStringArray(value, name)),
        "max-duration" => new MaxDurationEvaluator(GetDouble(value, name)),
        "max-iterations" => new MaxIterationsEvaluator(GetInt(value, name)),
        "max-tokens" => new MaxTokensEvaluator(GetInt(value, name)),
        "max-input-tokens" => new MaxInputTokensEvaluator(GetInt(value, name)),
        "max-output-tokens" => new MaxOutputTokensEvaluator(GetInt(value, name)),
        "max-cost" => new MaxCostEvaluator(GetDouble(value, name)),
        "tool-was-called" => new ToolWasCalledEvaluator(GetString(value, name)),
        "tool-call-count" => CreateToolCallCount(value),
        "tool-argument-matches" => CreateToolArgumentMatches(value),
        "tool-result-contains" => CreateToolResultContains(value),
        "tool-call-order" => new ToolCallOrderEvaluator(GetStringArray(value, name)),
        "tool-call-f1" => new ToolCallF1Evaluator(GetStringArray(value, name)),
        "bleu" => new BleuEvaluator(GetReferences(value, name)),
        "gleu" => new GleuEvaluator(GetReferences(value, name)),
        "text-f1" => new TextF1Evaluator(GetGroundTruth(value, name)),
        "rouge" => CreateRouge(value, name),
        "meteor" => CreateMeteor(value, name),
        "not" => new NotEvaluator(Create(value)),
        "aspect-critic" => new AspectCriticEvaluator(GetRubric(value, name)),
        "policy-compliance" => new PolicyComplianceEvaluator(GetPolicyText(value, name)),
        _ => throw new InvalidOperationException($"Unknown evaluator '{name}'. The names are the ids of {nameof(EvaluatorCatalog)}."),
    };

    private static StartsWithEvaluator CreateStartsWith(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return new StartsWithEvaluator(value.GetString() ?? string.Empty);

        var prefix = GetPropertyString(value, "value", "StartsWith");
        var ignoreCase = TryGetProperty(value, "ignore_case", out var ignoreCaseElement) &&
                         ignoreCaseElement.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                         ignoreCaseElement.GetBoolean();
        return new StartsWithEvaluator(prefix, ignoreCase);
    }

    private static WordCountEvaluator CreateWordCount(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var exact))
            return new WordCountEvaluator(exact: exact);

        int? min = TryGetProperty(value, "min", out var minElement) &&
                   minElement.ValueKind == JsonValueKind.Number &&
                   minElement.TryGetInt32(out var minValue)
            ? minValue
            : null;
        int? max = TryGetProperty(value, "max", out var maxElement) &&
                   maxElement.ValueKind == JsonValueKind.Number &&
                   maxElement.TryGetInt32(out var maxValue)
            ? maxValue
            : null;
        int? exactValue = TryGetProperty(value, "exact", out var exactElement) &&
                          exactElement.ValueKind == JsonValueKind.Number &&
                          exactElement.TryGetInt32(out var exactParsed)
            ? exactParsed
            : null;

        return new WordCountEvaluator(min, max, exactValue);
    }

    private static ToolCallCountEvaluator CreateToolCallCount(JsonElement value)
    {
        var tool = GetPropertyString(value, "tool");
        var count = GetPropertyInt(value, "count");
        return new ToolCallCountEvaluator(tool, count);
    }

    private static RougeEvaluator CreateRouge(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return new RougeEvaluator(value.GetString() ?? string.Empty);

        var reference = GetReference(value, name);
        var variant = TryGetProperty(value, "variant", out var variantElement) &&
                      variantElement.ValueKind == JsonValueKind.String
            ? ParseRougeVariant(variantElement.GetString())
            : RougeVariant.RougeL;

        return new RougeEvaluator(reference, variant);
    }

    private static RougeVariant ParseRougeVariant(string? value)
        => NormalizeName(value ?? string.Empty) switch
        {
            "rouge1" or "1" => RougeVariant.Rouge1,
            "rouge2" or "2" => RougeVariant.Rouge2,
            "rougel" or "l" => RougeVariant.RougeL,
            "rouges" or "s" => RougeVariant.RougeS,
            _ => RougeVariant.RougeL,
        };

    private static MeteorEvaluator CreateMeteor(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String || value.ValueKind == JsonValueKind.Array)
            return new MeteorEvaluator(GetReferences(value, name));

        var references = GetReferences(value, name);
        var options = new MeteorEvaluatorOptions
        {
            Alpha = GetOptionalDouble(value, "alpha") ?? 0.9,
            Beta = GetOptionalDouble(value, "beta") ?? 3.0,
            Gamma = GetOptionalDouble(value, "gamma") ?? 0.5,
        };

        return new MeteorEvaluator(options, references);
    }

    private static ToolArgumentMatchesEvaluator CreateToolArgumentMatches(JsonElement value)
    {
        var tool = GetPropertyString(value, "tool");
        var argument = GetPropertyString(value, "argument");
        var expected = GetPropertyString(value, "expected");
        return new ToolArgumentMatchesEvaluator(tool, argument, expected);
    }

    private static ToolResultContainsEvaluator CreateToolResultContains(JsonElement value)
    {
        var tool = GetPropertyString(value, "tool");
        var expected = GetPropertyString(value, "expected");
        return new ToolResultContainsEvaluator(tool, expected);
    }

    private static string GetRubric(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;

        return GetPropertyString(value, "rubric", name);
    }

    private static string GetPolicyText(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;

        return GetPropertyString(value, "policy", name);
    }

    private static string GetGroundTruth(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;

        return GetPropertyString(value, "ground_truth", name);
    }

    private static string GetReference(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;

        return GetPropertyString(value, "reference", name);
    }

    private static string[] GetReferences(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return [value.GetString() ?? string.Empty];

        if (value.ValueKind == JsonValueKind.Array)
            return GetStringArray(value, name);

        if (TryGetProperty(value, "references", out var references))
            return GetStringArray(references, name);

        if (TryGetProperty(value, "reference", out var reference) && reference.ValueKind == JsonValueKind.String)
            return [reference.GetString() ?? string.Empty];

        throw new InvalidOperationException($"Evaluator '{name}' expects a string, an array of strings, or references.");
    }

    private static string GetString(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;

        throw new InvalidOperationException($"Evaluator '{name}' expects a string value.");
    }

    private static string[] GetStringArray(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Evaluator '{name}' expects an array of strings.");

        return value.EnumerateArray()
            .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString())
            .ToArray();
    }

    private static int GetInt(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result))
            return result;

        throw new InvalidOperationException($"Evaluator '{name}' expects an integer value.");
    }

    private static double GetDouble(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var result))
            return result;

        throw new InvalidOperationException($"Evaluator '{name}' expects a numeric value.");
    }

    private static double? GetOptionalDouble(JsonElement value, string propertyName)
    {
        if (TryGetProperty(value, propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetDouble(out var result))
        {
            return result;
        }

        return null;
    }

    private static string GetPropertyString(JsonElement value, string propertyName, string? evaluatorName = null)
    {
        if (TryGetProperty(value, propertyName, out var property) && property.ValueKind == JsonValueKind.String)
            return property.GetString() ?? string.Empty;

        throw new InvalidOperationException(
            evaluatorName is null
                ? $"Expected string property '{propertyName}'."
                : $"Evaluator '{evaluatorName}' expects string property '{propertyName}'.");
    }

    private static int GetPropertyInt(JsonElement value, string propertyName)
    {
        if (TryGetProperty(value, propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out var result))
            return result;

        throw new InvalidOperationException($"Expected integer property '{propertyName}'.");
    }

    private static bool TryGetProperty(JsonElement value, string propertyName, out JsonElement property)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in value.EnumerateObject())
            {
                if (NormalizeName(candidate.Name) == NormalizeName(propertyName))
                {
                    property = candidate.Value;
                    return true;
                }
            }
        }

        property = default;
        return false;
    }

    private static string NormalizeName(string value)
        => value.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("Evaluator", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();
}
