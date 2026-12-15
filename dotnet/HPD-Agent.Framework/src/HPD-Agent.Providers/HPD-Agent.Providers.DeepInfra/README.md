# HPD-Agent DeepInfra Provider

DeepInfra OpenAI-compatible chat provider for HPD-Agent.

## Usage

```csharp
var definition = new AgentConfig()
    .WithDeepInfra("meta-llama/Meta-Llama-3-8B-Instruct");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

If `apiKey` is not supplied, HPD resolves `deepinfra:ApiKey` from configuration or `DEEPINFRA_API_KEY` from the environment.

The default endpoint is `https://api.deepinfra.com/v1/openai/`. Set `endpoint`, `deepinfra:Endpoint`, `DEEPINFRA_ENDPOINT`, or `DEEPINFRA_BASE_URL` to use a compatible proxy.

## Model catalog

The provider also exposes DeepInfra's own model catalog (`IModelCatalogClient`; no model name needed). It reads the native `GET /models/list` route at the host root, which lists each model's context size, per-token prices (converted to USD per million tokens), capability tags (tools, reasoning, structured output, multimodal) and a deprecation marker. Listing returns text-generation models only; the list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/deepinfra.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
