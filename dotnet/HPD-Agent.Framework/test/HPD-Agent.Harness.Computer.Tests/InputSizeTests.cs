using HPD.Agent.ToolHarness;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What the computer tools cost on every request, in characters of input schema. A contract change that passes a budget is a choice to make, not an accident.</summary>
public class InputSizeTests
{
    [Theory]
    [InlineData("Act", 47_000, 6_200)]
    [InlineData("Observe", 8_500, 5_500)]
    public void Schemas_stay_within_their_budget(string name, int full, int compact)
    {
        var tool = ComputerObserveTests.Functions().Single(function => function.Name == name);
        var shown = InputSchemaText.Shown(tool.JsonSchema, InputSchemaMode.Compact)!.Value;
        Assert.InRange(tool.JsonSchema.GetRawText().Length, 1, full);
        Assert.InRange(shown.GetRawText().Length, 1, compact);
    }

    [Fact]
    public void Act_names_every_step_once()
    {
        var tool = ComputerObserveTests.Functions().Single(function => function.Name == "Act");
        var text = InputSchemaText.Shown(tool.JsonSchema, InputSchemaMode.Compact)!.Value.GetProperty("properties").GetProperty("request").GetProperty("description").GetString()!;
        var steps = tool.JsonSchema.GetProperty("properties").GetProperty("request").GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("oneOf")
            .EnumerateArray().Select(step => step.GetProperty("properties").GetProperty("step").GetProperty("const").GetString()!).ToList();
        Assert.True(steps.Count > 30);
        var kinds = text.Split("step: ").Skip(1).SelectMany(part => part[..part.IndexOfAny([',', '}'])].Split('|')).Select(kind => kind.Trim().Trim('"')).ToList();
        Assert.Equal(steps.Order(StringComparer.Ordinal), kinds.Order(StringComparer.Ordinal));
        foreach (var shape in new[] { "\nCell = ", "\nFind = ", "\nAt = " })
            Assert.Equal(2, text.Split(shape).Length);
    }
}
