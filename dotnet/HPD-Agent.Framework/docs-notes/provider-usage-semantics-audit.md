# Provider streaming usage semantics audit

Status: December 2026, branch `provider-usage-declarations`.

## Why

`ProviderUsageAccumulator` folds the `UsageContent` items a model stream yields into one measurement per
provider attempt, using one of three modes:

| Mode | Meaning | Accumulator |
| --- | --- | --- |
| `FinalOnly` | at most one usage update per stream | throws on a second update |
| `CumulativeSnapshot` | each update holds the request's totals so far | the latest update replaces the earlier ones |
| `Delta` | each update is a separate piece | updates are added |

Until this change core carried `ProviderStreamingUsageSemanticsCatalog`, a table that marked all 36 shipped chat
provider keys `FinalOnly` without looking at the SDKs. A live Gemini run failed every streamed call with
*"A final-only provider emitted more than one usage update."*: the Google SDK emits a `UsageContent` for every
chunk. The table is gone. Each provider now answers `GetService(typeof(ProviderStreamingUsageSemanticsDeclaration))`
from the client it builds, and an undeclared client that streams usage is still an error
(`ProviderStreamingUsageSemantics.Resolve`).

## Method

For every shipped chat provider (and the OpenAI realtime client) I identified the `IChatClient` that produces the
streamed updates, obtained its source at the exact commit the pinned package was built from (the nupkg's
`<repository commit=…>`; AWS.Bedrock.MEAI has no commit in its nuspec, so its release tag was matched through the
upstream CHANGELOG), and read where `GetStreamingResponseAsync` creates `UsageContent`. Nothing was decompiled:
upstream source was available for every package. Downloaded source was kept outside the repository and never built
or run. No live API was called.

Sources read:

| Package | Version | Upstream | Commit / tag |
| --- | --- | --- | --- |
| Google_GenerativeAI.Microsoft / Google_GenerativeAI | 4.2.0 | gunpal5/Google_GenerativeAI | `42c1f332827897f09872085daceb6265033dcdf3` |
| Anthropic | 12.59.0 | anthropics/anthropic-sdk-csharp | `90353f409f9514efde619fbff01a5c8d7e046469` |
| Microsoft.Extensions.AI.OpenAI | 11.1.0 | dotnet/extensions | `ec513f282588f3913b27da41b51bca01c333b3a7` |
| AWS.Bedrock.MEAI | 1.1.1 | aws/aws-dotnet-ai | tag `release_2026-10-19` (`64c0a2758fd7422084d289d4a86dff06ca2db907`) |
| OllamaSharp | 5.5.0 | awaescher/OllamaSharp | `135abcc3e31ac6a1ec535ff4c891e11ed1328df4` |
| Microsoft.ML.OnnxRuntimeGenAI(.Managed) | 0.18.0 | microsoft/onnxruntime-genai | tag `v0.18.0` (`00d66ef04ec56c0dae66d93ae2690f72e7bb90eb`) |
| Cnblogs.DashScope.AI | 1.1.2 | cnblogs/DashScopeSDK | `0acd80b35a84d3d039782103a23d2e4b2cb92df1` |
| Cohere | 1.0.1 | tryAGI/Cohere | `0e01f102fa774ed71b5dbf33ff526736db057ade` |
| Mistral | 1.0.0 | tryAGI/Mistral | `e195705db92ed8e5664791e4a3837ea5a464d11d` |
| Together | 0.9.1 | tryAGI/Together | `1d19b20321d15d48d7bb2b9f14068b75f1d19929` |
| HuggingFace | 0.4.2 | tryAGI/HuggingFace | `7ae6dd2adb2596dc03486c705e7d10d52b442b9f` |

## Evidence table

"Observed" is what the code at that commit does, plus the provider's documented wire behaviour where the SDK
forwards it. "Was" is the deleted catalog entry.

| Provider key | Streaming `IChatClient` | Package@version | Where `UsageContent` is created | Observed semantics | Was | Declared |
| --- | --- | --- | --- | --- | --- | --- |
| **google-ai** | `GenerativeAIChatClient` | Google_GenerativeAI.Microsoft@4.2.0 | `GenerativeAIChatClient.cs:299` yields `ToChatResponseUpdate` per chunk; `Extensions/MicrosoftExtensions.cs:523` adds `UsageContent` whenever the chunk has `usageMetadata` | Gemini sends `usageMetadata` on every chunk as running totals → several updates, cumulative. Multi-hop continuation: see open question 1 | FinalOnly ✗ | **CumulativeSnapshot** |
| anthropic | `AnthropicChatClient` (`AsIChatClient`) | Anthropic@12.59.0 | `AnthropicClientExtensions.cs:752` (`message_start`: input), `:781` (`message_delta`: cumulative output), one update at `:956` after the loop | Wire is mixed (input at start, output at delta); the SDK folds both into **one** terminal update | FinalOnly ✓ | FinalOnly |
| openai, azure-openai (Responses, default) and openai/codex | `OpenAIResponsesChatClient` | Microsoft.Extensions.AI.OpenAI@11.1.0 | `OpenAIResponsesChatClient.cs:482-489`, only for `response.completed` | one update | FinalOnly ✓ | FinalOnly |
| openai, azure-openai (`ChatApi = ChatCompletions`) | `OpenAIChatClient` | Microsoft.Extensions.AI.OpenAI@11.1.0 | `OpenAIChatClient.cs:440`, every update whose `ChatTokenUsage` is set | OpenAI sends usage once (final chunk, `choices: []`); the client forwards any chunk that has it, and the path is also pointed at OpenAI-compatible endpoints that repeat totals | FinalOnly (true for api.openai.com only) | **CumulativeSnapshot** |
| azure-ai | `OpenAIChatClient` (via `AzureOpenAIClient` / AI Projects connection) | Microsoft.Extensions.AI.OpenAI@11.1.0 | same as above | as above | FinalOnly (wire-dependent) | **CumulativeSnapshot** |
| bedrock | `BedrockChatClient` | AWS.Bedrock.MEAI@1.1.1 | `BedrockChatClient.cs:535-542`, only for the ConverseStream `metadata` event | one update (Bedrock sends `metadata` once, after `messageStop`) | FinalOnly ✓ | FinalOnly |
| ollama | `OllamaApiClient` | OllamaSharp@5.5.0 | `MicrosoftAi/AbstractionMapper.cs:342-346`, only for `ChatDoneResponseStream` (`"done": true`) | one update | FinalOnly ✓ | FinalOnly |
| onnx-runtime | `OnnxRuntimeGenAIChatClient` (+ HPD `StructuredToolCallingOnnxRuntimeChatClient`) | Microsoft.ML.OnnxRuntimeGenAI@0.18.0 | `src/csharp/OnnxRuntimeGenAIChatClient.cs:224`, one final metadata update; the structured wrapper replays one `ChatResponse` | one update | FinalOnly ✓ | FinalOnly |
| **dashscope** | `DashScopeChatClient` | Cnblogs.DashScope.AI@1.1.2 | `DashScopeChatClient.cs:187` (multimodal) and `:238` (text), every event whose `usage` is set | DashScope's native SSE carries `usage` on every event as running totals (recorded fixture: 10 events, output 1→40) | FinalOnly ✗ | **CumulativeSnapshot** |
| cohere | `CohereClient` | Cohere@1.0.1 | `Extensions/CohereClient.ChatClient.cs:47-70`: sets `Stream = false`, one non-streaming call, one update | one update | FinalOnly ✓ | FinalOnly |
| mistral | `MistralClient` | Mistral@1.0.0 | `Extensions/MistralClient.ChatClient.cs:129`, every chunk whose `usage` is set | Mistral sends usage on the last chunk; the client forwards any chunk that has it (request totals) | FinalOnly (wire-dependent) | **CumulativeSnapshot** |
| together | `TogetherClient` | Together@0.9.1 | `Extensions/TogetherClient.ChatClient.cs:141`, a separate update for every chunk whose `usage` is set | Together sends usage on the last chunk; the client forwards any chunk that has it (request totals) | FinalOnly (wire-dependent) | **CumulativeSnapshot** |
| huggingface | HPD `HuggingFaceConfiguredChatClient` over `HuggingFaceInferenceClient` | HPD + HuggingFace@0.4.2 | HPD `HuggingFaceProvider.cs`; previously forwarded every chunk's `usage` | **Normalised**: HPD now keeps the latest usage and yields it once after the stream | FinalOnly (not guaranteed before) | FinalOnly |
| openrouter | HPD `OpenRouterChatClient` | HPD | HPD `OpenRouterChatClient.cs` | **Normalised** the same way. Before: the usage chunk (`choices: []`) was skipped by the empty-choices check, so no usage was ever reported in streaming; a usage chunk that also had choices dropped them | FinalOnly (unreachable before) | FinalOnly |
| cerebras, deepseek, hyperbolic, lmstudio, minimax, nebius, nscale, nvidia-nim, ovhcloud, perplexity, sambanova, scaleway, siliconflow, venice, zai, groq, fireworks, deepinfra, moonshot, xai | HPD `OpenAICompatibleChatClient` (Moonshot/xAI subclasses only change the request) | HPD | HPD `OpenAICompatibleChatClient.cs` | **Normalised**: keeps the latest `usage` (request totals) and yields one update after the stream, whatever the server's shape (final chunk, chunk with the last delta, or every chunk). Before: one update per usage-bearing chunk, and a usage chunk's choices were dropped (`continue`) | FinalOnly (not guaranteed before) | FinalOnly |
| replicate | — | tryAGI.Replicate@1.0.7 | The package ships only an image generator; there is no Replicate chat client | n/a | FinalOnly (dead entry) | none needed |
| test | — | — | test-only key | n/a | FinalOnly | the test fake declares itself |
| openai (**Realtime**) | `OpenAIRealtimeClient` + HPD `OpenAIRealtimeTranscriptionDefaults` | Microsoft.Extensions.AI.OpenAI@11.1.0 | `OpenAIRealtimeClientSession.cs:759-760` map `response.created` and `response.done` through `MapResponseCreatedOrDone`, which copies `response.usage` at `:978`; HPD forwards it as `AgentUsageUpdate` | OpenAI fills `usage` on `response.done` (whole-response totals) | CumulativeSnapshot | CumulativeSnapshot |

Wrongly declared before: **google-ai** and **dashscope** (several cumulative updates per stream; both crash under
`FinalOnly`), and **replicate** (no chat client exists). `openai`/`azure-openai` Chat Completions, `azure-ai`,
`mistral` and `together` were only right while the server sends one usage chunk; the client code does not
guarantee it, so they now declare `CumulativeSnapshot`, which gives the same total for one chunk and the right total
for several. The HPD-owned OpenAI-compatible, OpenRouter and Hugging Face clients did not guarantee `FinalOnly`
either; they now do, by construction.

## Where the declarations live

| Provider | Declaration | Attached in |
| --- | --- | --- |
| anthropic | `AnthropicProvider.StreamingUsage` | `AnthropicProvider.CreateChatClient` |
| azure-ai | `AzureAIProvider.StreamingUsage` | `AzureAIProvider.CreateAsync` |
| bedrock | `BedrockProvider.StreamingUsage` | `BedrockProvider.CreateChatClient` |
| cohere | `CohereProvider.StreamingUsage` | `CohereProvider.CreateChatClient` |
| dashscope | `DashScopeProvider.StreamingUsage` | `DashScopeProvider.CreateChatClient` |
| google-ai | `GoogleAIProvider.StreamingUsage` | `GoogleAIProvider.CreateChatClient` |
| huggingface | `HuggingFaceConfiguredChatClient.StreamingUsage` | the client's `GetService` |
| mistral | `MistralProvider.StreamingUsage` | `MistralProvider.CreateChatClient` |
| ollama | `OllamaProvider.StreamingUsage` | `OllamaProvider.CreateChatClient` |
| onnx-runtime | `OnnxRuntimeProvider.StreamingUsage` | `OnnxRuntimeProvider.CreateAsync` |
| openai, azure-openai, codex | `OpenAIStreamingUsage.Responses/ChatCompletions` | `OpenAIStreamingUsage.CreateChatClient`, `OpenAICodexProvider` |
| openrouter | `OpenRouterChatClient.StreamingUsage` | the client's `GetService` |
| OpenAI-compatible family | `OpenAICompatibleChatClient.CreateStreamingUsageDeclaration(providerKey)` | the client's `GetService`; every HPD wrapper forwards unknown services to it |
| openai realtime | `OpenAIRealtimeTranscriptionDefaults.StreamingUsage` | the client's `GetService` |

Third-party stacks get the declaration through `IChatClient.WithStreamingUsageSemantics(declaration)`, a
`DelegatingChatClient` that answers only that service. A declaration's `AdapterId` names the SDK client and version,
so a package upgrade is a visible change to the execution identity's usage-semantics key.

## Tests

`test/HPD-Agent.Providers.Tests/ProviderStreamingUsageFixtureTests.cs` replays each stream through the pinned SDK
and the stack the provider builds (via the extracted `CreateChatClient` builders), then accumulates with the
semantics that stack declares:

* google-ai: three chunks with growing `usageMetadata`; one test reproduces the original crash under `FinalOnly`,
  one checks the declared `CumulativeSnapshot` total.
* anthropic: a recorded stream from the SDK's own test suite (`StreamingUsageFixtures/anthropic-message-stream.sse`).
* dashscope: a recorded stream from the SDK's own test suite (`StreamingUsageFixtures/dashscope-single-generation-message-sse.txt`).
* openai (Responses and Chat Completions), bedrock (event-stream frames built with AWSSDK.Core's encoder), ollama,
  cohere, mistral, together: source-derived wire shapes, through the real SDK parsers.
* huggingface, openrouter and the OpenAI-compatible client: the three wire shapes servers use, each normalised to one
  terminal update.

The Google SDK builds its `HttpClient` privately, so the test swaps the SDK client's `GenerativeModel` for one on the
same platform adapter with a replaying `HttpClient` (reflection on `<model>k__BackingField`, test-only).

## Defects found on the way (pre-existing, not usage semantics)

1. **Mistral 1.0.0 cannot read Mistral's stream.** Its generated `ChatCompletionAsStreamAsync`
   (`Generated/Mistral.ChatClient.ChatCompletionAsStream.g.cs:382`) parses each SSE `data` payload as a
   `CompletionEvent` with a *required* `data` property (`Mistral.Models.CompletionEvent.g.cs:16`). Mistral documents the
   bare chunk (`data: {"id":…,"object":"chat.completion.chunk",…}`); fed that, the SDK throws
   *"JSON deserialization for type 'Mistral.CompletionEvent' was missing required properties including: 'data'"*
   (reproduced in a scratch run of the fixture). The committed fixture uses the `{"data": chunk}` shape the parser
   accepts, so it pins the usage path, not the wire compatibility.
2. **Mistral authorization never matched.** HPD built an `EndPointAuthorization` with `Type = "ApiKey"`; the SDK's
   operations require `Type = "Http"` (`Mistral.Security.g.cs`), so every call failed with *"requires one of the
   configured security alternatives: Bearer"* before sending. Fixed here by using the SDK's bearer constructor
   (`MistralProvider.CreateMistralClient`).
3. **Together 0.9.1 cannot read Together's stream.** Its union converter for `ChatCompletionStream` scores the
   alternatives on a `data` property; a bare chunk scores neither, so `IsEvent` is false and
   `TogetherClient.ChatClient.cs:52` skips every event: no text, no tool calls, no usage. The fixture uses the
   `{"data": chunk}` shape for the same reason as Mistral.
4. **HuggingFace 0.4.2 cannot serialize its chat request or read its chunks** with its own source-generation context
   (`JsonTypeInfo metadata for type 'HuggingFace.ChatRequest' was not provided…`, and the same for
   `ChatCompletionChunk`), so HPD's Hugging Face chat client fails before sending. The fixture tests HPD's projection
   over chunks parsed into the SDK's model type with the reflection resolver.
5. Groq reports usage in `x_groq.usage`, which `OpenAICompatibleChatClient` does not read, and the Groq profile does
   not request `stream_options.include_usage`; Moonshot documents its usage inside `choices[0].usage`. Both providers'
   streamed usage is therefore missing (not wrong). Several other OpenAI-compatible profiles (cerebras, hyperbolic,
   lmstudio, nebius, nvidia-nim, ovhcloud, perplexity, scaleway, siliconflow, zai, deepinfra, xai) do not request
   streamed usage either; they report it only if the server sends it unasked.

6. **Gemini call IDs were tool names.** The Google SDK's chat adapter builds `new FunctionCallContent(name, name, …)`
   (`GenerativeAI.Microsoft/Extensions/MicrosoftExtensions.cs:699`) and ignores `functionCall.id`. Several calls to one
   tool in a response then shared an ID, and HPD's tool loop failed at `toolRequests.ToDictionary(tr => tr.CallId, …)`
   (`Agent.cs`) with *"An item with the same key has already been added. Key: GetOrder"*. Going back, the SDK sends each
   result as `functionResponse.name = CallId`. Fixed in HPD's `GoogleCallIdChatClient`: each call gets Gemini's `id`, or
   a generated one, and results go back under the tool name, in order (`GoogleCallIdTests`, including a full agent round
   trip). Other providers take call IDs from the wire (anthropic, openai/azure, bedrock, mistral, together, huggingface,
   cohere) or generate them (ollama, onnx-runtime). HPD's OpenAI-compatible and OpenRouter clients drop a tool call
   whose `id` is missing. HPD's core checks neither duplicate nor missing call IDs.

Items 1, 3 and 4 need an SDK upgrade or an HPD-owned client; they were left alone.

## Open questions

1. **Gemini automatic continuation.** `GenerativeModel.EnableAutomaticContinuation` defaults to `true`
   (`GenerativeModel.GenerateContent.cs:14`). When a stream ends with a continuation token (finish reason
   `CONTINUATION`, or a failure after a checkpoint), the SDK sends another request and keeps yielding into the same
   stream (`:105`). Each hop's `usageMetadata` restarts from that hop, and the SDK's own non-streaming merge *sums* hops
   (`Core/ContinuationHelper.cs:31`). So a multi-hop stream is cumulative within a hop and additive across hops, which
   none of the three modes describe; `CumulativeSnapshot` keeps only the last hop. Options: (a) HPD's Google wrapper
   folds hops into one terminal update, treating a `CONTINUATION` finish reason as the boundary (the failure-resume
   path has no reliable boundary signal); (b) HPD turns automatic continuation off and surfaces the continuation; or
   (c) a new mode, e.g. `SegmentedCumulative`, with a segment marker on the update.
   **Resolved** (`model-call-continuation-design.md`): HPD turns the SDK's continuation off, and the agent loop
   resumes `CONTINUATION` responses as separate attempts (`AttemptKind = Continuation`). Each stream is one request,
   so `CumulativeSnapshot` is exact.
2. Should the three SDK streaming defects above be fixed by replacing those SDK clients with HPD-owned ones (as for
   OpenRouter and the OpenAI-compatible family), or by upgrading the packages once upstream fixes them?
