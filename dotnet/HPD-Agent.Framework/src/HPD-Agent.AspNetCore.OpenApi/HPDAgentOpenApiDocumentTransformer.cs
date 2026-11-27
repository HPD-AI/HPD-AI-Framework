using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HPD.Agent.AspNetCore.OpenApi;

internal sealed class HPDAgentOpenApiDocumentTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        document.Info = new OpenApiInfo
        {
            Title = "HPD Agent API",
            Version = ContractVersion(),
            Description =
                "HTTP resources, runtime-owned thread execution, and resumable " +
                "committed agent events for HPD-Agent."
        };

        document.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        document.Extensions["x-hpd-protocol"] = new JsonNodeExtension(
            JsonValue.Create("hpd-agent-http+committed-sse-v1"));
        document.Extensions["x-hpd-document-name"] = new JsonNodeExtension(
            JsonValue.Create(context.DocumentName));

        HPDAgentOpenApiPortableSchema.EnsureReferenceComponents(document);

        return Task.CompletedTask;
    }

    // The informational version carries SemVer build metadata such as "+<commit>". Build metadata
    // does not change the API, and keeping it would make the contract, and every SDK generated from
    // it, differ on each commit.
    private static string ContractVersion()
    {
        var version = typeof(HPDAgentOpenApiDocumentTransformer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
            return "0.0.0";
        var metadata = version.IndexOf('+', StringComparison.Ordinal);
        return metadata < 0 ? version : version[..metadata];
    }
}
