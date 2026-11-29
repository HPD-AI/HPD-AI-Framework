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
