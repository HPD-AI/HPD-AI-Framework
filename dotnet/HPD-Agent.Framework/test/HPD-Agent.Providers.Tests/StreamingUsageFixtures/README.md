# Streaming usage fixtures

Recorded provider wire streams used by `ProviderStreamingUsageFixtureTests`. They are replayed through each
SDK's real `IChatClient` with a fake `HttpMessageHandler`; nothing here calls a live API.

| File | Source | Licence |
| --- | --- | --- |
| `anthropic-message-stream.sse` | `src/Anthropic.Tests/Helpers/FableFallback/stream-b-fallback.sse` in [anthropics/anthropic-sdk-csharp](https://github.com/anthropics/anthropic-sdk-csharp) at `90353f409f9514efde619fbff01a5c8d7e046469` (the commit the `Anthropic` 12.59.0 package was built from) | MIT, Copyright 2023 Anthropic, PBC |
| `dashscope-single-generation-message-sse.txt` | `test/Cnblogs.DashScope.Tests.Shared/RawHttpData/single-generation-message-sse.response.body.txt` in [cnblogs/DashScopeSDK](https://github.com/cnblogs/DashScopeSDK) at `0acd80b35a84d3d039782103a23d2e4b2cb92df1` (the commit `Cnblogs.DashScope.AI` 1.1.2 was built from) | MIT, Copyright (c) 2024 cnblogs |

Both files are copied unchanged. The other fixtures are written inline in the test, in the wire shape the
pinned SDK parses (see `docs-notes/provider-usage-semantics-audit.md` for the source locations).
