using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace HPD.Agent.AspNetCore.OpenApi.Tests;

/// <summary>
/// A setting section declared in a library outside core has no property on a core type, so the schema transformer adds each registered section
/// to the definition and run schemas by the section's own schema. The sections here are described by hand: registering a real one would change
/// the process-wide registry other tests of the document read.
/// </summary>
public sealed class HPDAgentOpenApiExtensionSectionTests
{
    private static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["headless"] = new JsonObject { ["type"] = "boolean", ["x-runSettable"] = true },
            ["viewportWidth"] = new JsonObject { ["type"] = "integer", ["x-runSettable"] = false }
        },
        ["additionalProperties"] = false
    };

    private static readonly AgentSectionDescription[] Sections =
    [
        new("browser", "Fixture.BrowserSettings", RunSettable: true, Schema()),
        new("storage", "Fixture.StorageSettings", RunSettable: false, Schema())
    ];

    [Fact]
    public void Definition_ListsEverySection_ByItsOwnSchema()
    {
        var schema = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = new Dictionary<string, IOpenApiSchema>() };
        HPDAgentOpenApiSchemaTransformer.AddExtensionSections(schema, run: false, Sections);

        Assert.Equal(["browser", "storage"], schema.Properties!.Keys.Order(StringComparer.Ordinal));
        var browser = Assert.IsType<OpenApiSchema>(schema.Properties["browser"]);
        Assert.Equal(JsonSchemaType.Boolean, ((OpenApiSchema)browser.Properties!["headless"]).Type);
        Assert.False(browser.AdditionalPropertiesAllowed);
        Assert.True(((JsonNodeExtension)browser.Properties["headless"].Extensions!["x-runSettable"]).Node!.GetValue<bool>());
    }

    [Fact]
    public void Run_ListsOnlyTheSectionsARunMayChange()
    {
        var schema = new OpenApiSchema { Type = JsonSchemaType.Object };
        HPDAgentOpenApiSchemaTransformer.AddExtensionSections(schema, run: true, Sections);
        Assert.Equal(["browser"], schema.Properties!.Keys);
    }

    [Fact]
    public void NoSections_LeaveTheSchemaAsItWas()
    {
        var schema = new OpenApiSchema { Type = JsonSchemaType.Object };
        HPDAgentOpenApiSchemaTransformer.AddExtensionSections(schema, run: true, []);
        Assert.Null(schema.Properties);
    }
}
