using System.Collections.Immutable;
using HPD.Agent.SourceGenerator.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>Build-time diagnostics for key-discriminated unions, recursion and opaque JSON values.</summary>
public sealed class AIContractShapeDiagnosticsTests
{
    [Fact]
    public void RecursionWithoutALimit_IsADiagnosticThatNamesTheFix()
    {
        var diagnostic = SingleDiagnostic("""
            public sealed record Node(string Name, System.Collections.Generic.IReadOnlyList<Node> Children);
            """, "Node");

        Assert.Equal("HPDAI003", diagnostic.Id);
        Assert.Contains("mark 'Node' with [AIRecursiveContract]", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void MarkedRecursion_ProducesADefinitionWithItsDeclaredLimit()
    {
        var result = Analyze("""
            [HPD.Agent.AIRecursiveContract(MaxDepth = 5)]
            public sealed record Node(string Name, System.Collections.Generic.IReadOnlyList<Node> Children);
            """, "Node");

        var recursive = Assert.IsType<RecursiveContractNode>(result.Contract);
        Assert.Equal(5, recursive.MaxDepth);
        var body = Assert.IsType<ObjectContractNode>(recursive.Body);
        var children = Assert.IsType<ArrayContractNode>(body.Properties.Single(property => property.JsonName == "children").Contract);
        Assert.Equal(recursive.DefinitionId, Assert.IsType<ContractReferenceNode>(children.Item).DefinitionId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void RecursionLimitOutsideTheRange_IsRejected(int maxDepth)
    {
        var diagnostic = SingleDiagnostic($$"""
            [HPD.Agent.AIRecursiveContract(MaxDepth = {{maxDepth}})]
            public sealed record Node(string Name, System.Collections.Generic.IReadOnlyList<Node> Children);
            """, "Node");

        Assert.Equal("HPDAI012", diagnostic.Id);
    }

    [Fact]
    public void UnionCaseContainingItself_IsRejected()
    {
        var diagnostic = SingleDiagnostic("""
            [HPD.Agent.AIKeyedUnion, HPD.Agent.AIRecursiveContract]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(Group))]
            public abstract record Step;
            public sealed record Group : Step { [HPD.Agent.AIUnionKey] public required Group Steps { get; init; } }
            """, "Step");

        Assert.Equal("HPDAI003", diagnostic.Id);
        Assert.Contains("refer to the union base type", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public sealed record A : U { public required string X { get; init; } }", "must mark exactly one member with [AIUnionKey]")]
    [InlineData("public sealed record A : U { [HPD.Agent.AIUnionKey] public string? X { get; init; } }", "must be required and non-nullable")]
    [InlineData("public sealed record A : U { [HPD.Agent.AIUnionKey] public required string X { get; init; } public string? Y { get; init; } }", "key 'y' of case 'B' is also a member of case 'A'")]
    public void InvalidKeyedUnionCases_AreRejected(string caseA, string expected)
    {
        var diagnostic = SingleDiagnostic($$"""
            [HPD.Agent.AIKeyedUnion]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(A))]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(B))]
            public abstract record U;
            {{caseA}}
            public sealed record B : U { [HPD.Agent.AIUnionKey] public required string Y { get; init; } }
            """, "U");

        Assert.Equal("HPDAI010", diagnostic.Id);
        Assert.Contains(expected, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void KeyedUnionWithTypeDiscriminators_IsRejected()
    {
        var diagnostic = SingleDiagnostic("""
            [HPD.Agent.AIKeyedUnion]
            [System.Text.Json.Serialization.JsonDerivedType(typeof(A), "a")]
            public abstract record U;
            public sealed record A : U { [HPD.Agent.AIUnionKey] public required string X { get; init; } }
            """, "U");

        Assert.Equal("HPDAI010", diagnostic.Id);
        Assert.Contains("declares a type discriminator", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void JsonValueOnANonJsonElementMember_IsRejected()
    {
        var diagnostic = SingleDiagnostic("""
            public sealed record Request([property: HPD.Agent.AIJsonValue] string Payload);
            """, "Request");

        Assert.Equal("HPDAI011", diagnostic.Id);
    }

    [Theory]
    [InlineData("System.Text.Json.JsonElement")]
    [InlineData("System.Text.Json.Nodes.JsonNode")]
    [InlineData("object")]
    public void OpenMembersWithoutOptIn_AreStillRejected(string type)
    {
        var diagnostic = SingleDiagnostic($"public sealed record Request({type} Payload);", "Request");

        Assert.Equal("HPDAI002", diagnostic.Id);
    }

    [Fact]
    public void JsonValueMember_IsAnOpaqueContract()
    {
        var result = Analyze("""
            public sealed record Request([property: HPD.Agent.AIJsonValue] System.Text.Json.JsonElement Payload);
            """, "Request");

        var contract = Assert.IsType<ObjectContractNode>(result.Contract);
        Assert.IsType<JsonValueContractNode>(contract.Properties.Single().Contract);
        Assert.Equal(
            "{\"type\":\"object\",\"properties\":{\"payload\":{}},\"required\":[\"payload\"],\"additionalProperties\":false}",
            AICanonicalSchemaEmitter.EmitRoot(contract));
    }

    [Fact]
    public void JsonValueWithASchemaKind_PublishesItsPlaceholder_AndStillBindsAsOpaque()
    {
        var result = Analyze("""
            public sealed record Request(
                [property: HPD.Agent.AIJsonValue(SchemaKind = "expression")] System.Text.Json.JsonElement Test,
                [property: HPD.Agent.AIJsonValue(SchemaKind = "when"), System.ComponentModel.Description("Only when.")] System.Text.Json.JsonElement? When,
                [property: HPD.Agent.AIJsonValue] System.Text.Json.JsonElement Plain);
            """, "Request");

        var contract = Assert.IsType<ObjectContractNode>(result.Contract);
        Assert.Equal(["expression", "when", null], contract.Properties.Select(static property => Assert.IsType<JsonValueContractNode>(property.Contract).SchemaKind));
        var schema = AICanonicalSchemaEmitter.EmitRoot(contract);
        Assert.Contains("\"test\":{\"x-hpd-schema\":\"expression\"}", schema, StringComparison.Ordinal);
        Assert.Contains("\"when\":{\"x-hpd-schema\":\"when\",\"description\":\"Only when.\"}", schema, StringComparison.Ordinal);
        Assert.Contains("\"plain\":{}", schema, StringComparison.Ordinal);
        // The binder is the opaque one: no code is emitted for the kind.
        Assert.DoesNotContain("expression", AIBindingSourceEmitter.EmitRoot("Request", contract), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("URLValue", "urlValue")]
    [InlineData("IOStream", "ioStream")]
    [InlineData("Id", "id")]
    [InlineData("ID", "id")]
    [InlineData("already", "already")]
    public void OutputNaming_MatchesTheSerializerCamelCasePolicy(string name, string expected)
    {
        Assert.Equal(expected, AIContractAnalyzer.ToCamelCase(name));
        Assert.Equal(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name), AIContractAnalyzer.ToCamelCase(name));
    }

    private static Diagnostic SingleDiagnostic(string source, string typeName)
    {
        var result = Analyze(source, typeName);
        Assert.Null(result.Contract);
        return Assert.Single(result.Diagnostics);
    }

    private static AIContractAnalysisResult Analyze(string source, string typeName)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location))
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "AIContractShapeDiagnosticsTests",
            [CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var type = compilation.GlobalNamespace.GetTypeMembers(typeName)
            .Single(candidate => SymbolEqualityComparer.Default.Equals(candidate.ContainingAssembly, compilation.Assembly));
        return AIContractAnalyzer.Analyze(type, typeName, null);
    }
}
