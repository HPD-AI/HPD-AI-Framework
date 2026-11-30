#nullable enable

using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// Structural JSON comparison: objects by key set (order ignored), arrays in order, numbers by value
/// (JavaScript and .NET print some doubles differently), strings and literals exactly.
/// </summary>
internal static class JsonAssert
{
    public static void Equivalent(JsonElement expected, string actualJson)
    {
        using JsonDocument actual = JsonDocument.Parse(actualJson);
        var problems = new List<string>();
        Compare(expected, actual.RootElement, "$", problems);
        Assert.True(problems.Count == 0, string.Join("\n", problems) + "\nexpected: " + expected.GetRawText() + "\nactual:   " + actualJson);
    }

    public static JsonElement WithoutKeys(JsonElement element, IReadOnlyCollection<string> keys)
    {
        JsonObject node = JsonNode.Parse(element.GetRawText())!.AsObject();
        foreach (string key in keys)
        {
            Assert.True(node.Remove(key), $"The vector JSON has no '{key}'.");
        }

        using JsonDocument document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static void Compare(JsonElement expected, JsonElement actual, string path, List<string> problems)
    {
        if (expected.ValueKind != actual.ValueKind)
        {
            problems.Add($"{path}: expected {expected.ValueKind} {expected.GetRawText()}, got {actual.ValueKind} {actual.GetRawText()}");
            return;
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var expectedNames = expected.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
                var actualNames = actual.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (string missing in expectedNames.Except(actualNames).Order(StringComparer.Ordinal))
                {
                    problems.Add($"{path}.{missing}: missing");
                }

                foreach (string extra in actualNames.Except(expectedNames).Order(StringComparer.Ordinal))
                {
                    problems.Add($"{path}.{extra}: unexpected {actual.GetProperty(extra).GetRawText()}");
                }

                foreach (string name in expectedNames.Intersect(actualNames))
                {
                    Compare(expected.GetProperty(name), actual.GetProperty(name), $"{path}.{name}", problems);
                }

                break;
            case JsonValueKind.Array:
                if (expected.GetArrayLength() != actual.GetArrayLength())
                {
                    problems.Add($"{path}: expected {expected.GetArrayLength()} items, got {actual.GetArrayLength()}");
                    break;
                }

                int index = 0;
                foreach ((JsonElement e, JsonElement a) in expected.EnumerateArray().Zip(actual.EnumerateArray()))
                {
                    Compare(e, a, $"{path}[{index++}]", problems);
                }

                break;
            case JsonValueKind.Number:
                if (expected.GetDouble() != actual.GetDouble())
                {
                    problems.Add($"{path}: expected {expected.GetRawText()}, got {actual.GetRawText()}");
                }

                break;
            case JsonValueKind.String:
                if (!string.Equals(expected.GetString(), actual.GetString(), StringComparison.Ordinal))
                {
                    problems.Add($"{path}: expected {expected.GetRawText()}, got {actual.GetRawText()}");
                }

                break;
        }
    }
}
