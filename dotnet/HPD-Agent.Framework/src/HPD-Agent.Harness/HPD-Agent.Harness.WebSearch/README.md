# HPD-Agent.ToolHarness.WebSearch

Web search toolharness for HPD-Agent. Provides AI functions for web, news,
and answer search through the Tavily API. Custom providers can implement
`IWebSearchConnector`.

## Install

```bash
dotnet add package HPD-Agent.ToolHarness.WebSearch
```

## Use When

Use this package when an agent needs web results, news, or answer search through Tavily. Supply the `Tavily:ApiKey` secret, or implement `IWebSearchConnector` for another search provider.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/harnesses/web-search.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
