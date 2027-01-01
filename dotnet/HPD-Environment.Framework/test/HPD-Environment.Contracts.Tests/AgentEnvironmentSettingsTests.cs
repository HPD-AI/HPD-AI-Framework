namespace HPD.Environment.Contracts.Tests;

using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

/// <summary>The settings are saved in agent definitions, so their JSON form cannot change later.</summary>
public sealed partial class AgentEnvironmentSettingsTests
{
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(AgentEnvironmentSettings))]
    private sealed partial class Json : JsonSerializerContext;

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"files":"readOnly"}""")]
    [InlineData("""{"files":"none","commands":false,"internet":"inherit"}""")]
    [InlineData("""{"sandbox":"gpu","files":{"docs":"readOnly","project":"readWrite"},"commands":true}""")]
    [InlineData("""{"desktop":true,"services":["cache","db"],"internet":"blocked"}""")]
    [InlineData("""{"desktop":"qa"}""")]
    public void SettingsKeepTheirSavedForm(string json)
    {
        var settings = JsonSerializer.Deserialize(json, Json.Default.AgentEnvironmentSettings)!;

        Assert.Equal(json, JsonSerializer.Serialize(settings, Json.Default.AgentEnvironmentSettings));
        Assert.Equal(settings, JsonSerializer.Deserialize(json, Json.Default.AgentEnvironmentSettings));
    }

    [Theory]
    [InlineData("""{"files":"write"}""")]
    [InlineData("""{"files":{"docs":1}}""")]
    [InlineData("""{"files":true}""")]
    [InlineData("""{"files":{"docs":"none","docs":"readWrite"}}""")]
    [InlineData("""{"desktop":""}""")]
    [InlineData("""{"internet":"all"}""")]
    public void AValueThatMeansNothing_IsRefused(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, Json.Default.AgentEnvironmentSettings));

    [Theory]
    [InlineData("")]
    [InlineData("Docs")]
    [InlineData("../up")]
    [InlineData("a b")]
    public void APartName_IsAPlainWord(string name) =>
        Assert.Throws<ArgumentException>(() => EnvironmentPartNames.Validate(name));
}
