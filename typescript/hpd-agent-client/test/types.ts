import {
  AgentClient,
  ClientToolRegistry,
  createExpandedToolHarness,
  model,
  type AgentConfig,
  type AgentConfigUpdate,
  type AgentDefinitionDto,
  type AgentDefinitionSource,
  type AgentRunConfig,
  type EventCatalogDto,
  type EventHandlers,
  type InputCatalogDto,
  type MiddlewareDescriptorDto,
  type MiddlewareReference,
  type ProviderAuthentication,
  type ProviderDescriptorDto,
  type RequestOptions,
  type ThreadHistory,
  type ToolHarnessDescriptorDto,
  type ToolHarnessReference,
} from '../src/index.js';

declare const client: AgentClient;
declare const signal: AbortSignal;
const requestOptions: RequestOptions = { signal, timeoutMs: 10_000 };
const { session, thread } = await client.sessions.create(
  {},
  { ...requestOptions, agentId: 'assistant' });

const handlers: EventHandlers = {
  TEXT_DELTA: ({ event }) => {
    const text: string = event.text;
    // @ts-expect-error Text deltas contain string text.
    const invalid: number = text;
  },
};

await thread.observe({ handlers, ...requestOptions });

const state = await thread.state(requestOptions);
// Reading a thread names no agent.
// @ts-expect-error
await thread.state({ agentId: 'assistant' });
const pendingRequest = state.pendingRequests[0]?.request;
if (pendingRequest) {
  const type: 'CLIENT_TOOL_INVOKE_REQUEST'
    | 'PARENT_QUESTION_REQUEST'
    | 'PERMISSION_REQUEST'
    | 'USER_QUESTION_REQUEST' = pendingRequest.type;
}

// @ts-expect-error A permission response must select a declared choice.
await thread.respond({
  type: 'PERMISSION_RESPONSE',
  requestId: 'permission-1',
  sourceName: 'test',
});

await thread.respond({
  type: 'PERMISSION_RESPONSE',
  requestId: 'permission-1',
  sourceName: 'test',
  choiceId: 'allow_once',
}, requestOptions);

const history: ThreadHistory = await thread.history(requestOptions);
const firstText: string | undefined = history.messages[0]?.text;
const appliedCursor: string = history.appliedCursor.value;

const content = await thread.content.upload(new Blob(['hello']), 'hello.txt', requestOptions);
const contentRef = content.toMessageContent('hello.txt');
await thread.content.list(requestOptions);
await thread.content.download(content.contentId, requestOptions);
await thread.content.delete(content.contentId, requestOptions);
await thread.executions.list(requestOptions);
// @ts-expect-error
await thread.executions.list({ agentId: 'assistant' });
await thread.contextUsage(requestOptions);
await thread.graph(requestOptions);
await thread.update({ name: 'Renamed', description: null, tags: null }, requestOptions);
await session.update({ metadata: {} }, requestOptions);

const definitions: AgentDefinitionDto[] = await client.agents.list(requestOptions);
const definition: AgentDefinitionDto = await client.agents.get('assistant', requestOptions);
const definitionSource: AgentDefinitionSource = definition.source;
const processLocalPaths: string[] = definitions.flatMap((item) => item.processLocal.map((part) => part.path));
const providers: ProviderDescriptorDto[] = await client.composition.providers(requestOptions);
const harnesses: ToolHarnessDescriptorDto[] = await client.composition.harnesses(requestOptions);
const middleware: MiddlewareDescriptorDto[] = await client.composition.middleware(requestOptions);
const eventCatalog: EventCatalogDto = await client.composition.events(requestOptions);
const inputCatalog: InputCatalogDto = await client.composition.inputs(requestOptions);
await client.evaluations.catalog(requestOptions);
await client.api.agents.listAgents({}, requestOptions);

const harness = createExpandedToolHarness('test', 'Test tools', [{
  name: 'echo',
  description: 'Echo a value.',
  parametersSchema: { type: 'object' },
}]);
new ClientToolRegistry().registerHarness(harness, () => 'echoed');

const portableHarness: ToolHarnessReference = "SupportTools";
const richHarness: ToolHarnessReference = {
  name: "SearchTools",
  functions: ["Search", "Read"],
  config: { maxResults: 20 },
};
const portableMiddleware: MiddlewareReference = "LoggingMiddleware";
const richMiddleware: MiddlewareReference = {
  name: "RateLimitMiddleware",
  config: { requestsPerMinute: 60 },
};
void [portableHarness, richHarness, portableMiddleware, richMiddleware];

// @ts-expect-error A rich ToolHarness reference has no arbitrary top-level fields.
const invalidHarness: ToolHarnessReference = { name: "SearchTools", typo: true };
// @ts-expect-error A rich middleware reference has no arbitrary top-level fields.
const invalidMiddleware: MiddlewareReference = { name: "RateLimitMiddleware", typo: true };
void [invalidHarness, invalidMiddleware];

const config = {
  name: "Support Assistant",
  systemInstructions: { text: "Resolve support requests." },
  clients: {
    chat: model("openai", "gpt-5-mini"),
  },
  toolHarnesses: [
    "SupportTools",
    { name: "SearchTools", functions: ["Search", "Read"] },
  ],
} satisfies AgentConfig;
void config;

const invalidHarnessConfig = {
  // @ts-expect-error AgentConfig preserves the rich ToolHarness reference shape.
  toolHarnesses: [{ name: "SearchTools", typo: true }],
} satisfies AgentConfig;
const invalidMiddlewareConfig = {
  // @ts-expect-error AgentConfig preserves the rich middleware reference shape.
  middlewares: [{ name: "RateLimitMiddleware", typo: true }],
} satisfies AgentConfig;
void [invalidHarnessConfig, invalidMiddlewareConfig];

const patch = {
  systemInstructions: { text: "Escalate ambiguous requests." },
  toolHarnesses: [],
  clear: ["validation"],
} satisfies AgentConfigUpdate;
void patch;

const runConfig = {
  clients: { chat: model("anthropic", "claude-sonnet-4.5") },
  systemInstructions: { append: "Use a concise diagnostic style." },
} satisfies AgentRunConfig;
void runConfig;

const detailedRunConfig = {
  clients: {
    transport: "chat",
    chat: model("openai", "gpt-5", { reasoning: { effort: "extraHigh", output: "summary" } }),
  },
  tools: { toolMode: "Auto" },
  security: {
    approval: "reviewProtectedActions",
    sandbox: { escape: "ask" },
    permissionOverrides: [{ selector: { functionName: "WriteFile" }, requiresPermission: true }],
  },
  streaming: { coalesceDeltas: true },
  resets: ["/clients/chat/reasoning"],
} satisfies AgentRunConfig;
void detailedRunConfig;

const numericEnums = {
  clients: {
    // @ts-expect-error Reasoning effort is a camelCase name on the wire, not a number.
    chat: model("openai", "gpt-5", { reasoning: { effort: 3 } }),
    // @ts-expect-error The model transport is "chat" or "realtime", not a number.
    transport: 1,
  },
  // @ts-expect-error The system instructions are an object, not a string.
  systemInstructions: "Resolve support requests.",
} satisfies AgentRunConfig;
void numericEnums;

const authentication: ProviderAuthentication = {
  type: "api-key",
  secretKey: "configured-key",
};
if (authentication.type === "api-key") {
  const secretKey: string = authentication.secretKey;
  void secretKey;
}

// @ts-expect-error API-key authentication requires secretKey.
const invalidAuthentication: ProviderAuthentication = { type: "api-key" };
const invalidNestedAuthentication = {
  clients: {
    chat: {
      provider: {
        key: "openai",
        // @ts-expect-error Nested provider authentication preserves required fields.
        authentication: { type: "api-key" },
      },
    },
  },
} satisfies AgentConfig;
void [invalidAuthentication, invalidNestedAuthentication];
