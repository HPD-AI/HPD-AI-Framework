# HPD-Agent OVHcloud AI Endpoints Provider

OpenAI-compatible chat provider for OVHcloud AI Endpoints.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithOVHcloud(model: "gpt-oss-120b");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `ovhcloud:ApiKey` (OVHCLOUD_API_KEY)
- `ovhcloud:Endpoint` (OVHCLOUD_ENDPOINT, OVHCLOUD_BASE_URL)

Default endpoint: `https://oai.endpoints.kepler.ai.cloud.ovh.net/v1/`

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/ovhcloud.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
