using System.Text.Json;
using HPD.Agent;
using Xunit;

namespace HPD.Agent.Tests.Serialization;

/// <summary>
/// Tests for config serialization.
/// Verifies that AgentConfig with ToolHarnesses and Middlewares can be
/// serialized to JSON and deserialized back.
/// </summary>
public class ConfigSerializationTests
{
    [Fact]
    public void AgentConfig_OmittedCollapsing_DefaultsToEnabled()
    {
        var config = JsonSerializer.Deserialize("{}", HPDJsonContext.Default.AgentConfig);

        Assert.NotNull(config);
        Assert.True(config.Collapsing.Enabled);
    }

    [Fact]
    public void AgentConfig_ExplicitlyDisabledCollapsing_RemainsDisabled()
    {
        var config = JsonSerializer.Deserialize(
            """{ "collapsing": { "enabled": false } }""",
            HPDJsonContext.Default.AgentConfig);

        Assert.NotNull(config);
        Assert.False(config.Collapsing.Enabled);
    }

    [Fact]
    public void AgentConfig_NullCollapsing_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => JsonSerializer.Deserialize(
            """{ "collapsing": null }""",
            HPDJsonContext.Default.AgentConfig));
    }

    [Fact]
    public void Clone_PreservesCollapsingConfiguration()
    {
        var source = new AgentConfig
        {
            Collapsing = new CollapsingSettings
            {
                Enabled = false,
                MaxFunctionNamesInDescription = 3,
                EnableErrorRecovery = false,
                RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve,
                HideToolHarnessInteractionsWithinTurn = false,
                NeverCollapse = ["SmallHarness"]
            }
        };

        var snapshot = source.Clone();

        Assert.NotSame(source.Collapsing, snapshot.Collapsing);
        Assert.False(snapshot.Collapsing.Enabled);
        Assert.Equal(3, snapshot.Collapsing.MaxFunctionNamesInDescription);
        Assert.False(snapshot.Collapsing.EnableErrorRecovery);
        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, snapshot.Collapsing.RecoveryHistoryMode);
        Assert.False(snapshot.Collapsing.HideToolHarnessInteractionsWithinTurn);
        Assert.Contains("SmallHarness", snapshot.Collapsing.NeverCollapse);
    }

    [Fact]
    public void Runtime_DefaultsHarnessCollapsingToEnabled()
    {
        var builder = new AgentConfig();

        Assert.True(builder.Collapsing.Enabled);
    }

    [Fact]
    public void ConfigureHarnessCollapsing_CustomizesWithoutEnabling()
    {
        var builder = new AgentConfig
        {
            Collapsing = new CollapsingSettings { Enabled = false }
        };

        builder.ConfigureHarnessCollapsing(config => config with { NeverCollapse = [.. config.NeverCollapse, "SmallHarness"] });

        Assert.False(builder.Collapsing.Enabled);
        Assert.Contains("SmallHarness", builder.Collapsing.NeverCollapse);
    }

    [Fact]
    public void WithoutHarnessCollapsing_DisablesDefault()
    {
        var builder = new AgentConfig().WithoutHarnessCollapsing();

        Assert.False(builder.Collapsing.Enabled);
    }

    [Fact]
    public void ToolHarnessReference_SimpleString_RoundTrip()
    {
        // Arrange
        var reference = new ToolHarnessReference { Name = "MathToolHarness" };
        var options = new JsonSerializerOptions { WriteIndented = true };

        // Act
        var json = JsonSerializer.Serialize(reference, options);
        var deserialized = JsonSerializer.Deserialize<ToolHarnessReference>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("MathToolHarness", deserialized.Name);
        Assert.Null(deserialized.Functions);
        Assert.Null(deserialized.Config);
        Assert.Null(deserialized.Metadata);
    }

    [Fact]
    public void ToolHarnessReference_ImplicitConversion_FromString()
    {
        // Arrange & Act
        ToolHarnessReference reference = "SearchToolHarness";

        // Assert
        Assert.Equal("SearchToolHarness", reference.Name);
    }

    [Fact]
    public void ToolHarnessReference_RichSyntax_RoundTrip()
    {
        // Arrange
        var json = """
            {
              "name": "FileToolHarness",
              "functions": ["ReadFile", "WriteFile"],
              "config": { "basePath": "/tmp" },
              "metadata": { "allowDelete": false }
            }
            """;

        // Act
        var reference = JsonSerializer.Deserialize<ToolHarnessReference>(json);
        var serialized = JsonSerializer.Serialize(reference);
        var roundTripped = JsonSerializer.Deserialize<ToolHarnessReference>(serialized);

        // Assert
        Assert.NotNull(reference);
        Assert.Equal("FileToolHarness", reference.Name);
        Assert.NotNull(reference.Functions);
        Assert.Equal(2, reference.Functions.Count);
        Assert.Contains("ReadFile", reference.Functions);
        Assert.Contains("WriteFile", reference.Functions);
        Assert.True(reference.Config.HasValue);
        Assert.True(reference.Metadata.HasValue);

        Assert.NotNull(roundTripped);
        Assert.Equal("FileToolHarness", roundTripped.Name);
    }

    [Fact]
    public void ToolHarnessReference_RejectsRemovedMiddlewareConfigs()
    {
        const string json = """{"name":"DatabaseHarness","middlewareConfigs":{"RateLimit":{}}}""";

        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ToolHarnessReference>(json));
        Assert.Contains("Unknown harness reference property 'middlewareConfigs'", error.Message);
    }

    [Fact]
    public void MiddlewareReference_SimpleString_RoundTrip()
    {
        // Arrange
        var reference = new MiddlewareReference { Name = "LoggingMiddleware" };
        var options = new JsonSerializerOptions { WriteIndented = true };

        // Act
        var json = JsonSerializer.Serialize(reference, options);
        var deserialized = JsonSerializer.Deserialize<MiddlewareReference>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("LoggingMiddleware", deserialized.Name);
        Assert.Null(deserialized.Config);
    }

    [Fact]
    public void MiddlewareReference_ImplicitConversion_FromString()
    {
        // Arrange & Act
        MiddlewareReference reference = "RetryMiddleware";

        // Assert
        Assert.Equal("RetryMiddleware", reference.Name);
    }

    [Fact]
    public void MiddlewareReference_RichSyntax_RoundTrip()
    {
        // Arrange
        var json = """
            {
              "name": "RateLimitMiddleware",
              "config": { "requestsPerMinute": 60 }
            }
            """;

        // Act
        var reference = JsonSerializer.Deserialize<MiddlewareReference>(json);
        var serialized = JsonSerializer.Serialize(reference);
        var roundTripped = JsonSerializer.Deserialize<MiddlewareReference>(serialized);

        // Assert
        Assert.NotNull(reference);
        Assert.Equal("RateLimitMiddleware", reference.Name);
        Assert.True(reference.Config.HasValue);

        Assert.NotNull(roundTripped);
        Assert.Equal("RateLimitMiddleware", roundTripped.Name);
    }

    [Fact]
    public void AgentConfig_WithToolHarnesses_RoundTrip()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            SystemInstructions = "You are a helpful assistant.",
            ToolHarnesses = new List<ToolHarnessReference>
            {
                "MathToolHarness",
                new ToolHarnessReference
                {
                    Name = "SearchToolHarness",
                    Functions = new List<string> { "WebSearch" }
                }
            }
        };

        // Act
        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var deserialized = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("TestAgent", deserialized.Name);
        Assert.Equal(2, deserialized.ToolHarnesses.Count);
        Assert.Equal("MathToolHarness", deserialized.ToolHarnesses[0].Name);
        Assert.Equal("SearchToolHarness", deserialized.ToolHarnesses[1].Name);
    }

    [Fact]
    public void AgentConfig_WithMiddlewares_RoundTrip()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            Middlewares = new List<MiddlewareReference>
            {
                "LoggingMiddleware",
                new MiddlewareReference { Name = "RetryMiddleware" }
            }
        };

        // Act
        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var deserialized = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal(2, deserialized.Middlewares.Count);
        Assert.Equal("LoggingMiddleware", deserialized.Middlewares[0].Name);
        Assert.Equal("RetryMiddleware", deserialized.Middlewares[1].Name);
    }

    [Fact]
    public void AgentConfig_CompleteExample_RoundTrip()
    {
        
        var json = """
            {
              "name": "ResearchAgent",
              "systemInstructions": { "text": "You are a research assistant." },
              "toolHarnesses": [
                "MathToolHarness",
                { "name": "SearchToolHarness" },
                { "name": "FileToolHarness", "functions": ["ReadFile"] }
              ],
              "middlewares": [
                "LoggingMiddleware",
                "RetryMiddleware"
              ],
              "collapsing": {
                "enabled": true,
                "neverCollapse": ["MathToolHarness"]
              }
            }
            """;

        // Act
        var config = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("ResearchAgent", config.Name);
        Assert.Equal("You are a research assistant.", config.SystemInstructions);

        // ToolHarnesses
        Assert.Equal(3, config.ToolHarnesses.Count);
        Assert.Equal("MathToolHarness", config.ToolHarnesses[0].Name);
        Assert.Equal("SearchToolHarness", config.ToolHarnesses[1].Name);
        Assert.Equal("FileToolHarness", config.ToolHarnesses[2].Name);
        Assert.Single(config.ToolHarnesses[2].Functions!);
        Assert.Equal("ReadFile", config.ToolHarnesses[2].Functions![0]);

        // Middlewares
        Assert.Equal(2, config.Middlewares.Count);
        Assert.Equal("LoggingMiddleware", config.Middlewares[0].Name);
        Assert.Equal("RetryMiddleware", config.Middlewares[1].Name);

        // Collapsing
        Assert.True(config.Collapsing.Enabled);
        Assert.Contains("MathToolHarness", config.Collapsing.NeverCollapse);
    }

    [Fact]
    public void ToolHarnessReference_StringSyntax_Serialization()
    {
        // Arrange - simple reference should serialize as string
        var reference = new ToolHarnessReference { Name = "MathToolHarness" };

        // Act
        var json = JsonSerializer.Serialize(reference);

        // Assert - should be serialized as simple string
        Assert.Equal("\"MathToolHarness\"", json);
    }

    [Fact]
    public void ToolHarnessReference_RichSyntax_Serialization()
    {
        // Arrange - reference with config should serialize as object
        var reference = new ToolHarnessReference
        {
            Name = "SearchToolHarness",
            Functions = new List<string> { "WebSearch" }
        };

        // Act
        var json = JsonSerializer.Serialize(reference);
        var parsed = JsonDocument.Parse(json);

        // Assert - should be serialized as object
        Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind);
        Assert.Equal("SearchToolHarness", parsed.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void MiddlewareReference_StringSyntax_Serialization()
    {
        // Arrange - simple reference should serialize as string
        var reference = new MiddlewareReference { Name = "LoggingMiddleware" };

        // Act
        var json = JsonSerializer.Serialize(reference);

        // Assert - should be serialized as simple string
        Assert.Equal("\"LoggingMiddleware\"", json);
    }
}
