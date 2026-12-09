import { HpdApiError } from "@hpd-research/hpd-agent-client";
import type {
  AgentConfig, AgentConfigUpdate, AgentDefinitionDto, ProcessLocalPartDto, ThreadExecutionDto,
} from "@hpd-research/hpd-agent-client";

/** The chat provider and model a definition names, or that its chat client is set in code. */
export interface ChatModel {
  readonly provider: string;
  readonly model: string;
  /** The definition carries a process-local chat client, which replaces the provider client. */
  readonly inCode: boolean;
}

export function chatModel(definition: AgentDefinitionDto): ChatModel {
  const chat = definition.config.clients?.chat;
  return {
    provider: chat?.provider?.key ?? "",
    model: chat?.modelName ?? "",
    inCode: chatClientPart(definition) !== null,
  };
}

/** The process-local chat client of a code agent, when it has one. */
export function chatClientPart(definition: AgentDefinitionDto): ProcessLocalPartDto | null {
  return definition.processLocal.find(part => part.kind === "client" && /^clients\.chat\b/iu.test(part.path)) ?? null;
}

export function chatModelLabel(value: ChatModel): string {
  if (value.inCode) return "Chat client set in code";
  if (!value.provider && !value.model) return "No chat model";
  return [value.provider, value.model].filter(Boolean).join(" / ");
}

/** The model an agent talks to, in words: "OpenAI · gpt-5-mini", or the provider and model a code client reports. */
export function modelSummary(definition: AgentDefinitionDto): string {
  const model = chatModel(definition);
  if (model.inCode) {
    const details = chatClientPart(definition)?.details ?? {};
    const reported = [details.provider, details.model].filter(Boolean).join(" · ");
    return reported ? `${reported} (client in code)` : "Chat client in code";
  }
  if (!model.provider && !model.model) return "No chat model";
  return [providerName(model.provider), model.model].filter(Boolean).join(" · ");
}

/** What an agent can call: its native functions and the harnesses it references. */
const providerNames: Readonly<Record<string, string>> = Object.freeze({
  openai: "OpenAI", anthropic: "Anthropic", azureai: "Azure AI", bedrock: "Bedrock", googleai: "Google AI",
  mistral: "Mistral", ollama: "Ollama", openrouter: "OpenRouter", groq: "Groq", xai: "xAI", deepseek: "DeepSeek",
  lmstudio: "LM Studio", cohere: "Cohere", together: "Together", fireworks: "Fireworks",
});

export function providerName(key: string): string {
  return providerNames[key.toLowerCase()] ?? key;
}

/** Labels a run by the models it called, in first-use order. */
export function runModelsLabel(run: ThreadExecutionDto): string {
  const models = run.models
    .map(model => [model.providerKey, model.modelId].filter(Boolean).join(" / "))
    .filter(Boolean);
  return models.length === 0 ? "No model call" : models.join(", ");
}

export function sourceLabel(definition: AgentDefinitionDto): string {
  return definition.source === "Stored" ? "Stored" : "Code";
}

/** A description the application wrote into the definition's metadata; never the instructions. */
export function definitionDescription(definition: AgentDefinitionDto): string {
  const metadata = definition.metadata;
  if (metadata && typeof metadata === "object" && !Array.isArray(metadata)) {
    const description = (metadata as Record<string, unknown>).description;
    if (typeof description === "string") return description;
  }
  return "";
}

export function processLocalDetails(part: ProcessLocalPartDto): readonly (readonly [string, string])[] {
  return Object.entries(part.details).sort(([left], [right]) => left < right ? -1 : left > right ? 1 : 0);
}

const updatable: readonly (keyof AgentConfig & keyof AgentConfigUpdate)[] = Object.freeze([
  "name", "systemInstructions", "maxAgenticIterations", "maxSubAgentDepth", "whenBusy",
  "shutdown", "operationRetention", "clients", "providerProfiles", "providerDefaults", "validation",
  "errorHandling", "resilience", "privacy", "compaction", "goals", "planMode", "permissions",
  "enableParentCommunication", "allowUserQuestions", "agenticLoop", "messages", "toolSelection", "collapsing",
  "skills", "toolOutputs", "toolHarnesses", "mcp", "middlewares", "observability", "audio",
  "imageHandling", "includeReasoningInModelHistory", "coalesceDeltas",
]);

const clearable: readonly string[] = Object.freeze([
  "validation", "errorHandling", "resilience", "privacy", "compaction", "goals", "planMode", "permissions",
  "enableParentCommunication", "agenticLoop", "toolSelection", "mcp", "observability", "audio",
  "imageHandling",
]);

const lists: readonly string[] = Object.freeze(["toolHarnesses", "middlewares", "providerProfiles", "providerDefaults"]);

/**
 * The update that replaces a stored agent's portable settings with `edited`: every field it sets, every list it
 * holds (an empty list replaces the previous one), and a clear for each optional section it removed.
 */
export function replacementUpdate(original: AgentConfig, edited: AgentConfig): AgentConfigUpdate {
  const update: Record<string, unknown> = {};
  const clear: string[] = [];
  const source = edited as Record<string, unknown>;
  const before = original as Record<string, unknown>;
  for (const key of updatable) {
    const value = source[key];
    if (value !== undefined && value !== null) update[key] = value;
    else if (lists.includes(key)) update[key] = [];
    else if (clearable.includes(key) && before[key] !== undefined && before[key] !== null) clear.push(key);
  }
  if (clear.length > 0) update.clear = clear;
  return update as AgentConfigUpdate;
}

/** A refusal of a definition, with each error placed on the definition path it names. */
export interface DefinitionErrors {
  readonly title: string;
  readonly items: readonly DefinitionError[];
}

export interface DefinitionError {
  readonly code: string;
  /** The definition path the message names, in camelCase (`clients.chat.provider.key`), or `""` for the definition. */
  readonly path: string;
  readonly message: string;
}

/**
 * Reads a refused create or update. A 400 carries errors keyed by code, each message naming its path
 * (`'toolHarnesses[0].name'`); errors without a code are under `config`. A 409 is a code agent's id or a taken id.
 */
export function definitionErrors(error: unknown): DefinitionErrors {
  if (!(error instanceof HpdApiError)) {
    return { title: "The request failed", items: [{ code: "", path: "", message: error instanceof Error ? error.message : String(error) }] };
  }
  if (error.status === 409) {
    const path = error.code === "agent_definition_exists" || error.code === "agent_definition_read_only" ? "id" : "";
    return { title: conflictTitle(error.code), items: [{ code: error.code, path, message: problemDetail(error) }] };
  }
  const problem = error.problem && typeof error.problem === "object" ? error.problem as Record<string, unknown> : {};
  const errors = problem.errors && typeof problem.errors === "object" ? problem.errors as Record<string, unknown> : {};
  const items: DefinitionError[] = [];
  for (const [code, messages] of Object.entries(errors)) {
    for (const message of Array.isArray(messages) ? messages : [messages]) {
      if (typeof message !== "string") continue;
      items.push({ code: code === "config" ? "" : code, path: messagePath(message), message: stripCode(message, code) });
    }
  }
  if (items.length === 0) items.push({ code: error.code, path: "", message: problemDetail(error) });
  return { title: error.status === 400 ? "The definition was refused" : "The request failed", items };
}

/** The errors on `path` or below it. */
export function errorsAt(errors: DefinitionErrors | null, path: string): readonly DefinitionError[] {
  if (!errors) return [];
  return errors.items.filter(item => item.path === path || item.path.startsWith(`${path}.`) || item.path.startsWith(`${path}[`));
}

function messagePath(message: string): string {
  const quoted = /'([A-Za-z][A-Za-z0-9]*(?:\[\d+\])*(?:\.[A-Za-z][A-Za-z0-9]*(?:\[\d+\])*)*)'/u.exec(message);
  if (quoted && (quoted[1]!.includes(".") || quoted[1]!.includes("["))) return camelPath(quoted[1]!);
  // Shape errors name their section first ("ToolOutputs is required.", "mcp.servers: ...").
  const leading = /^([A-Za-z][A-Za-z0-9]*(?:\[\d+\])*(?:\.[A-Za-z][A-Za-z0-9]*(?:\[\d+\])*)*)(?=[\s:])/u.exec(message);
  return leading && /^[a-z]/u.test(camelPath(leading[1]!)) && knownRoot(camelPath(leading[1]!)) ? camelPath(leading[1]!) : "";
}

function knownRoot(path: string): boolean {
  const root = path.split(/[.[]/u)[0]!;
  return (updatable as readonly string[]).includes(root);
}

function camelPath(path: string): string {
  return path.split(".").map(segment => segment.charAt(0).toLowerCase() + segment.slice(1)).join(".");
}

function stripCode(message: string, code: string): string {
  return message.startsWith(`${code}: `) ? message.slice(code.length + 2) : message;
}

function problemDetail(error: HpdApiError): string {
  const problem = error.problem && typeof error.problem === "object" ? error.problem as Record<string, unknown> : {};
  return typeof problem.detail === "string" && problem.detail ? problem.detail : error.message;
}

function conflictTitle(code: string): string {
  if (code === "agent_definition_read_only") return "That id belongs to a code agent";
  if (code === "agent_definition_exists") return "That id is taken";
  if (code === "agent_definition_changed") return "The agent changed while you edited it";
  return "The request conflicted with the current state";
}
