# HPD-Agent.Providers.OpenAICompatible

Shared OpenAI-compatible chat-completions infrastructure for HPD-Agent provider implementations.

## Install

```bash
dotnet add package HPD-Agent.Providers.OpenAICompatible
```

## Use when

Use this package when implementing a provider whose API follows the OpenAI chat-completions protocol. Applications using an existing service should reference its concrete `HPD-Agent.Providers.*` package, which supplies the service's registration and configuration.

## Provider building blocks

- Derive a provider from `OpenAICompatibleChatProviderBase<TConfig>` and a configuration type from `OpenAICompatibleProviderConfig`.
- Supply an `OpenAICompatibleProviderDefinition` with the provider key, endpoint, default model, credentials, capabilities, and request profile.
- Supply generated `JsonTypeInfo<TConfig>` metadata and a provider-specific error handler.
- Override the base class's client creation, configuration, or wrapping hooks when the service requires additional behavior.

The package includes streaming chat-completions handling, request profiles, model metadata, credential binding, and shared error handling. Service-specific authentication and supported operations belong to the concrete provider. It does not register a model service by itself.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/overview.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
