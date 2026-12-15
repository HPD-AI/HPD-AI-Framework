# HPD-Agent.Providers.OpenAI

OpenAI and Azure OpenAI provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.OpenAI
```

## Use When

Use this package when you need the OpenAI model provider in HPD Agent applications.


## Codex completed responses and model policy

The experimental `openai/codex` client implements both `IChatClient` operations over streaming Responses. `GetResponseAsync` collects the same validated stream using MEAI aggregation. Failed or unterminated streams throw; incomplete responses retain an incomplete finish reason. Compaction and other specialized consumers use the ordinary chat contract.

Hosts can set `OpenAIProviderConfig.CodexModelPolicy` to an `OpenAICodexModelPolicy` containing the exact model ID, account-discovered reasoning levels, and default. Explicit Off maps to Low; unspecified effort uses the server default. Only Low, Medium, High, and ExtraHigh are implemented, and explicit requests must also satisfy the supplied catalog constraints. Unknown catalog levels are metadata, not selectable modes. A null policy defers model availability to Codex while still validating implemented request levels.

Both completed and streaming response operations are advertised as supported. `RequiresStreamingTransport` describes the wire requirement. Signing copies request-owned headers before the credential lease ends; streaming does not retain the signer buffer. SDK retries are disabled, and a new operation acquires fresh credentials.

## Codex model catalog

The experimental `codex` backend also answers for its model catalog: the models the signed-in account may use, with
their context window and reasoning levels, read from the Codex models endpoint with the same account credential as
chat. Like the rest of the backend, the endpoint is not an official OpenAI contract.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/openai-and-azure-openai.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
