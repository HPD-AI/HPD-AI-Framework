# HPD-Agent.AspNetCore.OpenApi

Optional `.NET 10` and `.NET 11` OpenAPI 3.1 document generation for the HPD-Agent HTTP API.

## Registration

```csharp
using HPD.Agent;
using HPD.Agent.AspNetCore;
using HPD.Agent.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddHPDAgentRuntime("assistant", runtime => runtime
    .AddAgent("assistant", new AgentConfig { Name = "Assistant" }));
builder.Services.AddHPDAgentOpenApi();

var app = builder.Build();
app.MapHPDAgentOpenApiDocuments();
app.MapHPDAgent("assistant");
```

Documents are available at:

```text
/openapi/hpd-agent-v1.json
/openapi/hpd-agent-v1.yaml
```

Use `MapHPDAgentOpenApi` or `MapHPDAgentOpenApiDocuments` to expose the
canonical document. These endpoints finalize custom converter-backed portable
configuration schemas before serialization, including the typed ToolHarness
and middleware reference arrays. Calling the framework's `MapOpenApi` directly
bypasses that finalization.

The document adds HPD-specific descriptions for:

- typed public agent inputs;
- permission, clarification, continuation, and client-tool responses;
- accepted thread execution submissions;
- runtime state and context-use responses;
- execution cancellation and queue promotion;
- multipart content upload;
- binary content download;
- resumable committed SSE with cursor replay;
- the application event union, including custom output events, with durability
  and module metadata per event schema;
- client-tool-provider WebSocket metadata;
- agent definitions (`AgentDefinitionDto`) with their `409` read-only problem;
- the runtime composition under the `Composition` tag: providers, harnesses,
  middleware, and the event and input catalogs.

## Authentication and clients

Authentication remains owned by the consuming ASP.NET Core application. The generated document does not invent a security scheme or attach one to every operation. Add the document transformer, security scheme, and operation requirements that match your host's middleware before using the contract for protected endpoints:

```csharp
using Microsoft.OpenApi;

builder.Services.AddHPDAgentOpenApi(configure: options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??=
            new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] =
            new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT"
            };
        return Task.CompletedTask;
    });
});
```

Place the transformer after `AddHPDAgentOpenApi` and add operation-level security requirements with your normal ASP.NET Core OpenAPI conventions. The generated contract is OpenAPI 3.1 and can be consumed by Kiota, OpenAPI Generator, or another 3.1-capable client generator.

HPD also provides a deterministic C# client generator for its canonical hosted
contract. See the
[client generator guide](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent.ClientGenerator/README.md) for runtime
event unions, resumable SSE, client-tool WebSockets, authentication, and generated
API-change checks.

Customize the standard `OpenApiOptions` through the optional callback:

```csharp
builder.Services.AddHPDAgentOpenApi(configure: options =>
{
    options.ShouldInclude = description =>
        description.RelativePath?.StartsWith("api/hpd-agent") == true;
});
```

This package does not include Swagger UI, Scalar, ReDoc, or client generation.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/hosting/openapi-contract.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
